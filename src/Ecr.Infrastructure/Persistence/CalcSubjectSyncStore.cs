using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ integ-calc-pi-1 (DESIGN calc-universal-pi §3): сховище синку потоку й збережених рядків.
/// </summary>
/// <remarks>
/// ⛔ <see cref="CommitSyncAsync"/> — одна транзакція під стратегією повторів EF: рядки (upsert/видалення), проблеми B69 і стан
/// синку з водяним знаком, брудними й відкладеними періодами. Невдалий запис — водяний знак попередній, наступний синк перечитає
/// ту саму дельту. Погоджені періоди читаються в тій самій транзакції (review LOW-2).
/// </remarks>
public sealed class CalcSubjectSyncStore(EcrDbContext db, ICalcSubjectStore subjects) : ICalcSubjectSyncStore, ICalcSubjectRowSource
{
    private const int Chunk = 1000;


    /// <inheritdoc />
    public async Task<CalcSubjectStreamConfig?> FindStreamAsync(int subjectId, CancellationToken ct)
    {
        var info = await subjects.FindAsync(subjectId, ct).ConfigureAwait(false);
        if (info?.SourceEntityId is null)
        {
            return null;
        }

        var entity = await db.CalcSubjects.AsNoTracking().FirstAsync(s => s.Id == subjectId, ct).ConfigureAwait(false);
        var stream = entity.Stream()!;
        var view = await db.SourceEntities.AsNoTracking()
            .Where(e => e.Id == stream.SourceEntityId)
            .Select(e => e.Code)
            .FirstAsync(ct)
            .ConfigureAwait(false);
        var slots = await db.CalcSubjectSlots.AsNoTracking()
            .Where(s => s.CalcSubjectId == subjectId)
            .OrderBy(s => s.Ordinal)
            .Select(s => new CalcSubjectSlotInfo(s.Ordinal, s.Name, s.DataType))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return new CalcSubjectStreamConfig(info, view, stream, slots, await ProjectsAsync(subjectId, ct).ConfigureAwait(false));
    }

    /// <summary>Звʼязки потоку з проєктами: періоди й пояси — з проєктів (живі), фільтри — за порядком.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<CalcSubjectProjectLink>> ProjectsAsync(int subjectId, CancellationToken ct)
    {
        var links = await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where l.CalcSubjectId == subjectId
                join p in db.Projects.AsNoTracking() on l.ProjectId equals p.Id
                orderby l.ProjectId
                select new { l.ProjectId, p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.YearGraceOffsetDays, l.OffsetBeforeDays, l.OffsetAfterDays })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var filters = await db.CalcSubjectProjectFilters.AsNoTracking()
            .Where(f => f.CalcSubjectId == subjectId)
            .OrderBy(f => f.ProjectId).ThenBy(f => f.Ordinal)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. links.Select(l => new CalcSubjectProjectLink(
            l.ProjectId, l.Code, l.PeriodStart, l.PeriodEnd, l.TimeZoneId, l.YearGraceOffsetDays, l.OffsetBeforeDays, l.OffsetAfterDays,
            [.. filters.Where(f => f.ProjectId == l.ProjectId).Select(f => new CalcSubjectRuleInfo(f.Ordinal, f.Column, f.Op, f.Value))]))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(int SubjectId, string Cron)>> ListScheduledAsync(CancellationToken ct)
    {
        var rows = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.IsActive && s.SourceEntityId != null && s.ScheduleCron != null)
            .OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.ScheduleCron })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(r => (r.Id, r.ScheduleCron!))];
    }

    /// <inheritdoc />
    public async Task<CalcSubjectSyncStateInfo?> FindSyncStateAsync(int subjectId, CancellationToken ct)
        => await db.CalcSubjectSyncStates.AsNoTracking()
            .Where(s => s.CalcSubjectId == subjectId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false) is { } state
            ? new CalcSubjectSyncStateInfo(
                state.RangeSignature, state.WatermarkModified, state.LastReconcileAt, state.LastSyncAt, state.LastStatus, state.SourceRows,
                state.DeletedRows, state.SkippedDeletes, state.DroppedSlots, state.ApprovedConflicts, state.Message)
            {
                DirtyPeriods = state.Dirty(),
                DeferredPeriods = state.Deferred(),
            }
            : null;

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectRowHead>> ListRowHeadsAsync(int subjectId, CancellationToken ct)
        => await db.CalcSubjectSourceRows.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId)
            .Select(r => new CalcSubjectRowHead(r.RowKey, r.EventId, r.SourceTime, r.PeriodKey, r.ValuesHash))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlySet<int>> ApprovedPeriodsAsync(int subjectId, CancellationToken ct)
        => (await db.CalcSubjectPeriods.AsNoTracking()
            .Where(p => p.CalcSubjectId == subjectId && p.Status == CalcSubjectPeriodStatus.Approved)
            .Select(p => p.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();

    /// <inheritdoc />
    public Task<CalcSubjectSyncCommit> CommitSyncAsync(CalcSubjectSyncWrite write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            // ⛔ review LOW-2: погоджені — у ЦІЙ транзакції (план зроблено раніше; період міг стати погодженим між ними).
            var approved = (await db.CalcSubjectPeriods
                .Where(p => p.CalcSubjectId == write.SubjectId && p.Status == CalcSubjectPeriodStatus.Approved)
                .Select(p => p.PeriodKey)
                .ToListAsync(ct)
                .ConfigureAwait(false)).ToHashSet();
            var conflicts = write.Conflicts.ToList();

            var deleted = 0;
            foreach (var keys in write.DeleteKeys.Chunk(Chunk))
            {
                var periods = await db.CalcSubjectSourceRows.AsNoTracking()
                    .Where(r => r.CalcSubjectId == write.SubjectId && keys.Contains(r.RowKey))
                    .Select(r => new { r.RowKey, r.PeriodKey })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                conflicts.AddRange(periods.Where(r => approved.Contains(r.PeriodKey))
                    .Select(r => new CalcSubjectSyncConflict(r.RowKey, r.PeriodKey, SyncPlan.MissingAfterApprovalReason)));
                var open = periods.Where(r => !approved.Contains(r.PeriodKey)).Select(r => r.RowKey).ToList();
                deleted += await db.CalcSubjectSourceRows
                    .Where(r => r.CalcSubjectId == write.SubjectId && open.Contains(r.RowKey))
                    .ExecuteDeleteAsync(ct)
                    .ConfigureAwait(false);
            }

            foreach (var batch in write.Upserts.Chunk(Chunk))
            {
                var keys = batch.Select(b => b.RowKey).ToList();
                var existing = await db.CalcSubjectSourceRows
                    .Where(r => r.CalcSubjectId == write.SubjectId && keys.Contains(r.RowKey))
                    .ToDictionaryAsync(r => r.RowKey, StringComparer.Ordinal, ct)
                    .ConfigureAwait(false);
                foreach (var row in batch)
                {
                    existing.TryGetValue(row.RowKey, out var entity);
                    if (approved.Contains(row.PeriodKey) || (entity is not null && approved.Contains(entity.PeriodKey)))
                    {
                        conflicts.Add(new CalcSubjectSyncConflict(row.RowKey, entity?.PeriodKey ?? row.PeriodKey, SyncPlan.ChangedAfterApprovalReason));
                        continue;
                    }

                    if (entity is null)
                    {
                        entity = new CalcSubjectSourceRow(write.SubjectId, row.RowKey);
                        db.CalcSubjectSourceRows.Add(entity);
                        existing[row.RowKey] = entity;
                    }

                    entity.Set(row.EventId, row.SourceTime, row.PeriodKey, row.RowDate, row.ModifiedAt, row.ValuesJson, row.ValuesHash, write.UtcNow, row.LocalDate);
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                db.ChangeTracker.Clear();
            }

            conflicts = [.. conflicts.GroupBy(c => c.RowKey, StringComparer.Ordinal).Select(g => g.First())];
            var withoutRun = await AddConflictsAsync(write, conflicts, ct).ConfigureAwait(false);

            var state = await db.CalcSubjectSyncStates.FirstOrDefaultAsync(s => s.CalcSubjectId == write.SubjectId, ct).ConfigureAwait(false);
            if (state is null)
            {
                state = new CalcSubjectSyncState(write.SubjectId);
                db.CalcSubjectSyncStates.Add(state);
            }

            // review MED-1: брудні — у тій самій транзакції; знімаються лише після постановки прогону.
            var dirty = state.Dirty().Concat(write.ChangedPeriods ?? []).Where(p => !approved.Contains(p)).Distinct().Order().ToList();

            // review MED-4: відкладені — погоджені періоди зі змінами джерела; знімаються, лише коли синк перечитав їх відкритими.
            var resolved = (write.ResolvedDeferred ?? []).ToHashSet();
            var deferred = state.Deferred().Where(p => !resolved.Contains(p))
                .Concat(conflicts.Select(c => c.PeriodKey))
                .Distinct()
                .Order()
                .ToList();
            state.SetPeriods(dirty, deferred);

            state.Succeeded(
                write.RangeSignature, write.Watermark, write.Reconciled, write.SourceRows, deleted, write.SkippedDeletes,
                write.DroppedSlots, conflicts.Count, Message(write.Message, deferred, withoutRun), write.UtcNow);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new CalcSubjectSyncCommit(dirty, conflicts.Count, deferred);
        });
    }

    /// <inheritdoc />
    public Task ClearDirtyPeriodsAsync(int subjectId, IReadOnlyList<int> enqueued, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(enqueued);
        if (enqueued.Count == 0)
        {
            return Task.CompletedTask;
        }

        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            var state = await db.CalcSubjectSyncStates.FirstOrDefaultAsync(s => s.CalcSubjectId == subjectId, ct).ConfigureAwait(false);
            if (state is not null)
            {
                state.ClearDirty(enqueued);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
        });
    }

    private static string? Message(string? message, List<int> deferred, int withoutRun)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(message))
        {
            parts.Add(message);
        }

        // ⛔ review MED-4: не мовчки — відкладені зміни й проблеми без прогону називаються в стані синку.
        if (deferred.Count > 0)
        {
            parts.Add(string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"source changes deferred in approved periods {string.Join(',', deferred)}: applied after reopen"));
        }

        if (withoutRun > 0)
        {
            parts.Add(string.Create(
                System.Globalization.CultureInfo.InvariantCulture, $"{withoutRun} approved-period changes without a run to attach an issue"));
        }

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    /// <summary>
    /// B69: зміна в погодженому періоді — проблема <see cref="CalculationIssue.SourceChangedAfterApprovalKind"/> до чинного
    /// прогону періоду; той самий рядок × прогін не дублюється на кожному синку.
    /// </summary>
    /// <returns>Скільки змін не мають прогону, до якого прив'язати проблему (період відкладено, у стані синку названо).</returns>
    private async Task<int> AddConflictsAsync(CalcSubjectSyncWrite write, List<CalcSubjectSyncConflict> conflicts, CancellationToken ct)
    {
        if (conflicts.Count == 0)
        {
            return 0;
        }

        var periods = conflicts.Select(c => c.PeriodKey).Distinct().ToList();
        var runs = await db.CalcSubjectPeriods.AsNoTracking()
            .Where(p => p.CalcSubjectId == write.SubjectId && periods.Contains(p.PeriodKey) && p.LastRunId != null)
            .ToDictionaryAsync(p => p.PeriodKey, p => p.LastRunId!.Value, ct)
            .ConfigureAwait(false);
        var runIds = runs.Values.ToList();
        var known = (await db.CalculationIssues.AsNoTracking()
            .Where(i => i.CalcSubjectId == write.SubjectId && runIds.Contains(i.CalculationRunId)
                        && i.Kind == CalculationIssue.SourceChangedAfterApprovalKind)
            .Select(i => new { i.CalculationRunId, i.RowKey })
            .ToListAsync(ct)
            .ConfigureAwait(false)).Select(i => (i.CalculationRunId, i.RowKey)).ToHashSet();
        var methodologyId = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.Id == write.SubjectId).Select(s => s.MethodologyId).FirstAsync(ct).ConfigureAwait(false);

        var withoutRun = 0;
        foreach (var conflict in conflicts.Take(ICalcSubjectStore.MaxIssues))
        {
            if (!runs.TryGetValue(conflict.PeriodKey, out var runId))
            {
                withoutRun++;
                continue;
            }

            var issue = CalculationIssue.ForSubject(
                write.SubjectId, conflict.PeriodKey, conflict.RowKey, 0, methodologyId, runId, write.UtcNow,
                CalculationIssue.SourceChangedAfterApprovalKind, conflict.Reason);
            if (known.Add((runId, issue.RowKey!)))
            {
                db.CalculationIssues.Add(issue);
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return withoutRun;
    }

    /// <inheritdoc />
    public Task RecordSyncFailureAsync(int subjectId, string message, DateTime utcNow, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            var state = await db.CalcSubjectSyncStates.FirstOrDefaultAsync(s => s.CalcSubjectId == subjectId, ct).ConfigureAwait(false);
            if (state is null)
            {
                state = new CalcSubjectSyncState(subjectId);
                db.CalcSubjectSyncStates.Add(state);
            }

            state.Failed(message, utcNow);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        });

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredCalcSubjectRow>> ReadRowsAsync(int subjectId, int periodKey, CancellationToken ct)
        => await db.CalcSubjectSourceRows.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId && r.PeriodKey == periodKey)
            .OrderBy(r => r.RowKey)
            .Select(r => new StoredCalcSubjectRow(r.RowKey, r.SourceTime, r.RowDate, r.ValuesJson))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectRuleInfo>> ReadMethodologyRulesAsync(int subjectId, CancellationToken ct)
        => await db.CalcSubjectMethodologyRules.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId)
            .OrderBy(r => r.Ordinal)
            .Select(r => new CalcSubjectRuleInfo(r.Ordinal, r.Column, r.Op, r.Value, r.MethodologyId, null))
            .ToListAsync(ct)
            .ConfigureAwait(false);
}
