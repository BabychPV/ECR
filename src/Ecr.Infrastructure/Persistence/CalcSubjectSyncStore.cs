using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ integ-calc-pi-1 (DESIGN calc-universal-pi §3): store of the stream sync and of the stored rows.
/// </summary>
/// <remarks>
/// ⛔ <see cref="CommitSyncAsync"/> - ✎ PERF-4: short transactions under the EF retry strategy (intent "dirty" → row batches →
/// final with B69 issues, state and watermark). A failed write leaves the previous watermark, the next sync re-reads the same
/// delta and converges to the same state. Approved periods are read in every transaction (review LOW-2).
/// </remarks>
/// <param name="db">Context.</param>
/// <param name="subjects">Stream store.</param>
/// <param name="windowDefaults">✎ project-window: system default window offset; <c>null</c> (tests) - 45.</param>
public sealed class CalcSubjectSyncStore(EcrDbContext db, ICalcSubjectStore subjects, IProjectWindowDefaults? windowDefaults = null)
    : ICalcSubjectSyncStore, ICalcSubjectRowSource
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
            .Select(e => new { e.Code, e.IsActive })
            .FirstAsync(ct)
            .ConfigureAwait(false);
        var slots = await db.CalcSubjectSlots.AsNoTracking()
            .Where(s => s.CalcSubjectId == subjectId)
            .OrderBy(s => s.Ordinal)
            .Select(s => new CalcSubjectSlotInfo(s.Ordinal, s.Name, s.DataType))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return new CalcSubjectStreamConfig(info, view.Code, stream, slots, await ProjectsAsync(subjectId, ct).ConfigureAwait(false))
        {
            SourceEntityActive = view.IsActive,
        };
    }

    /// <summary>Links of a stream to projects: periods and time zones come from the projects (live), filters - by order.</summary>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CalcSubjectProjectLink>> ProjectsAsync(int subjectId, CancellationToken ct)
        => ProjectsAsync(db, windowDefaults, subjectId, ct);

    /// <summary>The same read for <see cref="CalcSubjectStore"/> (it cannot depend on this store, which depends on it).</summary>
    /// <param name="db">Context, with the caller's transaction.</param>
    /// <param name="windowDefaults">System window offset; <c>null</c> - the product default.</param>
    /// <param name="subjectId">Stream.</param>
    /// <param name="ct">Cancellation.</param>
    internal static async Task<IReadOnlyList<CalcSubjectProjectLink>> ProjectsAsync(
        EcrDbContext db, IProjectWindowDefaults? windowDefaults, int subjectId, CancellationToken ct)
    {
        // ✎ project-window: effective window offset - COALESCE(own, system default), the default read once per call.
        var systemDefault = await Application.Projects.ProjectWindowResolution
            .SystemOffsetDaysAsync(windowDefaults, ct).ConfigureAwait(false);
        var links = await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where l.CalcSubjectId == subjectId
                join p in db.Projects.AsNoTracking() on l.ProjectId equals p.Id
                orderby l.ProjectId
                select new
                {
                    l.ProjectId,
                    p.Code,
                    p.PeriodStart,
                    p.PeriodEnd,
                    p.TimeZoneId,
                    YearGraceOffsetDays = p.WindowOffsetDays ?? systemDefault,
                    l.OffsetBeforeDays,
                    l.OffsetAfterDays,
                    p.StreamEnforcement,
                    p.Status,
                    p.IsArchiving,
                    p.WindowOffsetDays,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var filters = await db.CalcSubjectProjectFilters.AsNoTracking()
            .Where(f => f.CalcSubjectId == subjectId)
            .OrderBy(f => f.ProjectId).ThenBy(f => f.Ordinal)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. links.Select(l => new CalcSubjectProjectLink(
            l.ProjectId, l.Code, l.PeriodStart, l.PeriodEnd, l.TimeZoneId, l.YearGraceOffsetDays, l.OffsetBeforeDays, l.OffsetAfterDays,
            [.. filters.Where(f => f.ProjectId == l.ProjectId).Select(f => new CalcSubjectRuleInfo(f.Ordinal, f.Column, f.Op, f.Value))])
        {
            Enforced = l.StreamEnforcement == Domain.Enums.StreamEnforcement.Enforced,

            // ✎ project-window (stage 4c): archive and window end of a project - from the same resolver as the rest of the product. The window
            // end is computed only under the new rules: under the old ones nobody reads it (and the time zone of an old record is not checked).
            Archived = l.Status == Domain.Enums.ProjectStatus.Archived || l.IsArchiving,

            // ✎ project-window (stage 4d, decision 23-A): a draft - its months are "without a project" until the project is activated.
            Draft = l.Status == Domain.Enums.ProjectStatus.Draft,
            WindowEndsAtUtc = l.StreamEnforcement == Domain.Enums.StreamEnforcement.Enforced
                ? Application.Projects.ProjectWindowResolver.Instance
                    .Resolve(new ProjectWindowFacts(l.PeriodStart, l.PeriodEnd, l.WindowOffsetDays, l.TimeZoneId), systemDefault)
                    .EndsAtUtc
                : null,
        })];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(int SubjectId, string Cron)>> ListScheduledAsync(CancellationToken ct)
    {
        var rows = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.IsActive && s.SourceEntityId != null && s.ScheduleCron != null)
            // fx-source-entity-active-toggle (review #1280): the stream of a disabled entity is not scheduled at startup - every tick would be
            // a refusal ECR-CALC-0409; enabling the entity will schedule it itself.
            .Where(s => db.SourceEntities.Any(e => e.Id == s.SourceEntityId && e.IsActive))
            .OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.ScheduleCron })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(r => (r.Id, r.ScheduleCron!))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(int SubjectId, string Cron)>> ListScheduledBySourceEntityAsync(int sourceEntityId, CancellationToken ct)
    {
        var rows = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.IsActive && s.SourceEntityId == sourceEntityId && s.ScheduleCron != null)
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
    /// <remarks>
    /// ✎ PERF-4 (calc-perf audit): the write is SEVERAL short transactions instead of one for the whole delta: (1) intent - changed periods
    /// become dirty BEFORE the rows; (2) delete and upsert batches of <see cref="Chunk"/> rows - each in its own transaction; (3) final -
    /// B69 issues, state, dirty/deferred and watermark. A single transaction held an X lock on all changed rows of the stream
    /// (up to 200 thousand) and the whole log until the end: runs, pages and reports of the same stream waited for the whole write, and a large log meant
    /// a rollback of minutes.
    /// <para>
    /// ⛔ Why an interrupted write is safe. The watermark and the range signature move only with the final: the next sync re-reads the same
    /// delta, already written rows have the same hash (<see cref="SyncPlan.Delta"/> - "unchanged"), deleted ones are no longer among the heads -
    /// the state converges to the same one. Dirty periods are written as an intent BEFORE the rows: otherwise a period whose rows managed to be written would look
    /// unchanged on the repeated sync, and nobody would schedule a run for it. An extra dirty period (a failure before the write) costs
    /// only an extra run. Deletes come only from a full ID reconciliation (<see cref="SyncPlan.ReconcileIntervals"/>) - a truncated or
    /// failed ID list produces no deletes here.
    /// </para>
    /// <para>
    /// ⚠ Between batches other readers see a partially written delta (a run started in the middle of a sync will compute a mixture) - the period is already
    /// dirty, and after the final its run is scheduled again (a newer run supersedes the older one, <c>CompleteRunAsync</c>). Approved
    /// periods are re-read in EVERY transaction (review LOW-2): a period approved in the middle of a sync afterwards receives only issues.
    /// </para>
    /// </remarks>
    public async Task<CalcSubjectSyncCommit> CommitSyncAsync(CalcSubjectSyncWrite write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);

        // 1. Intent: dirty - before the rows (see remarks).
        if (write.ChangedPeriods is { Count: > 0 } changed)
        {
            await InTransactionAsync(
                async () =>
                {
                    var approved = await ApprovedInTransactionAsync(write.SubjectId, ct).ConfigureAwait(false);
                    var state = await StateAsync(write.SubjectId, ct).ConfigureAwait(false);
                    state.SetPeriods(Dirty(state, changed, approved, Frozen(write, approved)), state.Deferred());
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    return 0;
                },
                ct).ConfigureAwait(false);
        }

        // 2. Batches - each in its own transaction; an EF strategy retry repeats only its own batch (a write by key is idempotent).
        var conflicts = write.Conflicts.ToList();
        var deleted = 0;
        foreach (var keys in write.DeleteKeys.Chunk(Chunk))
        {
            var (count, missing) = await InTransactionAsync(() => DeleteBatchAsync(write, keys, ct), ct).ConfigureAwait(false);
            deleted += count;
            conflicts.AddRange(missing);
        }

        foreach (var batch in write.Upserts.Chunk(Chunk))
        {
            conflicts.AddRange(await InTransactionAsync(() => UpsertBatchAsync(write, batch, ct), ct).ConfigureAwait(false));
        }

        // 3. Final: issues, state and watermark - together.
        conflicts = [.. conflicts.GroupBy(c => c.RowKey, StringComparer.Ordinal).Select(g => g.First())];
        return await InTransactionAsync(
            async () =>
            {
                var approved = await ApprovedInTransactionAsync(write.SubjectId, ct).ConfigureAwait(false);
                var withoutRun = await AddConflictsAsync(write, conflicts, ct).ConfigureAwait(false);
                await ResolveStreamIssuesAsync(write, ct).ConfigureAwait(false);
                var state = await StateAsync(write.SubjectId, ct).ConfigureAwait(false);

                // review MED-1: dirty - in the same transaction as the state; cleared only after the run is scheduled.
                var dirty = Dirty(state, write.ChangedPeriods ?? [], approved, Frozen(write, approved));

                // review MED-4: deferred - approved periods with source changes; cleared only when the sync re-read them as open.
                var resolved = (write.ResolvedDeferred ?? []).ToHashSet();
                var deferred = state.Deferred().Where(p => !resolved.Contains(p))
                    .Concat(conflicts.Select(c => c.PeriodKey))
                    .Distinct()
                    .Order()
                    .ToList();
                state.SetPeriods(dirty, deferred);

                state.Succeeded(
                    write.RangeSignature, write.Watermark, write.Reconciled, write.SourceRows, deleted, write.SkippedDeletes,
                    write.DroppedSlots, conflicts.Count,
                    Message(write.Message, deferred, withoutRun, write.Freeze is { } f && deferred.Any(f.ByProject)), write.UtcNow);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return new CalcSubjectSyncCommit(dirty, conflicts.Count, deferred);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>An action in ONE transaction under the EF retry strategy (a retry is the whole action anew, with a clean tracker).</summary>
    private Task<T> InTransactionAsync<T>(Func<Task<T>> action, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var result = await action().ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            return result;
        });

    /// <summary>⛔ review LOW-2: approved ones - in the current transaction (the plan was made earlier; a period could become approved in between).</summary>
    private async Task<HashSet<int>> ApprovedInTransactionAsync(int subjectId, CancellationToken ct)
        => (await db.CalcSubjectPeriods
            .Where(p => p.CalcSubjectId == subjectId && p.Status == CalcSubjectPeriodStatus.Approved)
            .Select(p => p.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();

    /// <summary>
    /// Months to be on the dirty list: those already there, plus the changed ones that are not frozen. integ-recalc-self-heal: a month
    /// frozen by its PROJECT stays on the list - its run was refused, and the change must be calculated once the window is open
    /// again. An approved month leaves the list as before.
    /// </summary>
    private static List<int> Dirty(
        CalcSubjectSyncState state, IReadOnlyCollection<int> changed, HashSet<int> approved, IReadOnlySet<int> frozen)
        => [.. state.Dirty().Where(p => !approved.Contains(p))
            .Concat(changed.Where(p => !frozen.Contains(p)))
            .Distinct()
            .Order()];

    /// <summary>
    /// Sync state of the stream (a new one - added to the tracker). Read under an update lock until the end of the transaction: the sync, a
    /// refused run and the sweep all rewrite the month list, and none may write over the change of another.
    /// </summary>
    private async Task<CalcSubjectSyncState> StateAsync(int subjectId, CancellationToken ct)
    {
        var state = await db.CalcSubjectSyncStates
            .FromSql($"SELECT * FROM calc.CalcSubjectSyncState WITH (UPDLOCK, ROWLOCK) WHERE CalcSubjectId = {subjectId}")
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (state is null)
        {
            state = new CalcSubjectSyncState(subjectId);
            db.CalcSubjectSyncStates.Add(state);
        }

        return state;
    }

    /// <summary>
    /// ✎ project-window (stage 4c, §7.4): "frozen" instead of "approved" in write checks - approved (read in this
    /// transaction) ∪ months frozen by the projects of the stream (<see cref="CalcSubjectSyncWrite.Freeze"/>). Without months frozen
    /// by a project - the same approved ones as before.
    /// </summary>
    private static IReadOnlySet<int> Frozen(CalcSubjectSyncWrite write, HashSet<int> approved)
        => write.Freeze is { } freeze ? freeze.With(approved) : approved;

    /// <summary>Discrepancy of a frozen month found by the write check (not by the plan): the reason depends on what froze it.</summary>
    private static CalcSubjectSyncConflict? Conflict(CalcSubjectSyncWrite write, string rowKey, int periodKey, bool missing, HashSet<int> approved)
        => (write.Freeze ?? StreamFreeze.None).Classify(rowKey, periodKey, missing, approved.Contains(periodKey));

    /// <summary>Delete batch: rows of frozen (approved) periods are not deleted - only an issue (B69).</summary>
    private async Task<(int Deleted, List<CalcSubjectSyncConflict> Conflicts)> DeleteBatchAsync(CalcSubjectSyncWrite write, string[] keys, CancellationToken ct)
    {
        var subjectId = write.SubjectId;
        var approvedOnly = await ApprovedInTransactionAsync(subjectId, ct).ConfigureAwait(false);
        var approved = Frozen(write, approvedOnly);
        var periods = await db.CalcSubjectSourceRows.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId && keys.Contains(r.RowKey))
            .Select(r => new { r.RowKey, r.PeriodKey })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var conflicts = periods.Where(r => approved.Contains(r.PeriodKey))
            .Select(r => Conflict(write, r.RowKey, r.PeriodKey, missing: true, approvedOnly))
            .OfType<CalcSubjectSyncConflict>()
            .ToList();
        var open = periods.Where(r => !approved.Contains(r.PeriodKey)).Select(r => r.RowKey).ToList();
        var deleted = open.Count == 0
            ? 0
            : await db.CalcSubjectSourceRows
                .Where(r => r.CalcSubjectId == subjectId && open.Contains(r.RowKey))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        return (deleted, conflicts);
    }

    /// <summary>Upsert batch: a row of an approved period (new or old period) is not changed - only an issue (B69).</summary>
    private async Task<List<CalcSubjectSyncConflict>> UpsertBatchAsync(CalcSubjectSyncWrite write, CalcSubjectRowWrite[] batch, CancellationToken ct)
    {
        var approvedOnly = await ApprovedInTransactionAsync(write.SubjectId, ct).ConfigureAwait(false);
        var approved = Frozen(write, approvedOnly);
        var conflicts = new List<CalcSubjectSyncConflict>();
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
                if (Conflict(write, row.RowKey, entity?.PeriodKey ?? row.PeriodKey, missing: false, approvedOnly) is { } conflict)
                {
                    conflicts.Add(conflict);
                }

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
        return conflicts;
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<int>?> PeriodsWithRunsAsync(int subjectId, CancellationToken ct)
        => (await db.CalculationRuns.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId && r.PeriodKey != null)
            .Select(r => r.PeriodKey!.Value)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();

    /// <inheritdoc />
    public Task<int> OpenStreamIssueCountAsync(int subjectId, CancellationToken ct)
        => db.CalcSubjectIssues.AsNoTracking().CountAsync(i => i.CalcSubjectId == subjectId && i.ResolvedAt == null, ct);

    /// <inheritdoc />
    public Task ClearDirtyPeriodsAsync(int subjectId, IReadOnlyList<int> enqueued, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(enqueued);
        if (enqueued.Count == 0)
        {
            return Task.CompletedTask;
        }

        return InTransactionAsync(
            async () =>
            {
                var state = await StateAsync(subjectId, ct).ConfigureAwait(false);
                state.ClearDirty(enqueued);
                return await db.SaveChangesAsync(ct).ConfigureAwait(false);
            },
            ct);
    }

    /// <inheritdoc />
    public Task MarkDirtyAsync(int subjectId, int periodKey, CancellationToken ct)
        => InTransactionAsync(
            async () =>
            {
                var state = await StateAsync(subjectId, ct).ConfigureAwait(false);
                state.MarkDirty(periodKey);
                return await db.SaveChangesAsync(ct).ConfigureAwait(false);
            },
            ct);

    /// <param name="message">Sync message.</param>
    /// <param name="deferred">Deferred months.</param>
    /// <param name="withoutRun">Changes without a run.</param>
    /// <param name="byWindow">
    /// ✎ project-window (stage 4d): among the deferred there are months frozen by the PROJECT (window closed) - the text is generalized:
    /// changes will apply after the month returns to work or the window is extended. Without such ones - the text as before.
    /// </param>
    private static string? Message(string? message, List<int> deferred, int withoutRun, bool byWindow)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(message))
        {
            parts.Add(message);
        }

        // ⛔ review MED-4: not silently - deferred changes and issues without a run are named in the sync state.
        if (deferred.Count > 0)
        {
            var periods = string.Join(',', deferred);
            parts.Add(byWindow
                ? $"source changes deferred in frozen periods {periods} (approved or project window closed): applied after reopen or window extension"
                : $"source changes deferred in approved periods {periods}: applied after reopen");
        }

        if (withoutRun > 0)
        {
            parts.Add(string.Create(
                System.Globalization.CultureInfo.InvariantCulture, $"{withoutRun} approved-period changes without a run to attach an issue"));
        }

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    /// <summary>
    /// B69: a change in an approved period is an issue <see cref="CalculationIssue.SourceChangedAfterApprovalKind"/> against the current
    /// run of the period; the same row × run is not duplicated on every sync.
    /// </summary>
    /// <returns>How many changes have no run to attach an issue to (the period is deferred, named in the sync state).</returns>
    private async Task<int> AddConflictsAsync(CalcSubjectSyncWrite write, List<CalcSubjectSyncConflict> conflicts, CancellationToken ct)
    {
        if (conflicts.Count == 0)
        {
            return 0;
        }

        // ✎ project-window (stage 4c, §7.4): a month frozen under the new project rules is a stream discrepancy record
        // (without a run). With a closed window - only that; an approved one - also a run issue, as before.
        await AddStreamIssuesAsync(write, conflicts, ct).ConfigureAwait(false);
        conflicts = [.. conflicts.Where(c => c.StreamIssueKind != CalcSubjectIssue.SourceChangedAfterWindowKind)];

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
        var recorded = 0;
        foreach (var conflict in conflicts)
        {
            if (!runs.TryGetValue(conflict.PeriodKey, out var runId))
            {
                // Under the new rules a change without a run is already recorded as a stream discrepancy - it is not "homeless".
                withoutRun += conflict.StreamIssueKind is null ? 1 : 0;
                continue;
            }

            var issue = CalculationIssue.ForSubject(
                write.SubjectId, conflict.PeriodKey, conflict.RowKey, 0, methodologyId, runId, write.UtcNow,
                CalculationIssue.SourceChangedAfterApprovalKind, conflict.Reason);
            // Those recorded before do not take the place of new ones: the next synchronisation goes on where this one stopped.
            if (recorded < ICalcSubjectStore.MaxIssues && known.Add((runId, issue.RowKey!)))
            {
                recorded++;
                db.CalculationIssues.Add(issue);
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return withoutRun;
    }

    /// <summary>
    /// ✎ project-window (stage 4c, §7.4): discrepancies of frozen months go into <c>calc.CalcSubjectIssue</c>; the same row ×
    /// month × kind is not duplicated on every sync while the record is not closed.
    /// </summary>
    private async Task AddStreamIssuesAsync(CalcSubjectSyncWrite write, List<CalcSubjectSyncConflict> conflicts, CancellationToken ct)
    {
        var mine = conflicts.Where(c => c.StreamIssueKind is not null).ToList();
        if (mine.Count == 0)
        {
            return;
        }

        var periods = mine.Select(c => c.PeriodKey).Distinct().ToList();
        var known = (await db.CalcSubjectIssues.AsNoTracking()
            .Where(i => i.CalcSubjectId == write.SubjectId && periods.Contains(i.PeriodKey) && i.ResolvedAt == null)
            .Select(i => new { i.PeriodKey, i.RowKey, i.Kind })
            .ToListAsync(ct)
            .ConfigureAwait(false)).Select(i => (i.PeriodKey, i.RowKey, i.Kind)).ToHashSet();
        var recorded = 0;
        foreach (var conflict in mine)
        {
            if (recorded < ICalcSubjectStore.MaxIssues
                && known.Add((conflict.PeriodKey, conflict.RowKey, conflict.StreamIssueKind!)))
            {
                recorded++;
                db.CalcSubjectIssues.Add(new CalcSubjectIssue(
                    write.SubjectId, conflict.PeriodKey, conflict.RowKey, conflict.StreamIssueKind!, write.UtcNow,
                    System.Text.Json.JsonSerializer.Serialize(new { reason = conflict.Reason })));
            }
        }
    }

    /// <summary>
    /// ✎ project-window (stage 4c): the month was unfrozen and re-read as open (<see cref="CalcSubjectSyncWrite.ResolvedDeferred"/>)
    /// - its open stream discrepancies are closed.
    /// </summary>
    private async Task ResolveStreamIssuesAsync(CalcSubjectSyncWrite write, CancellationToken ct)
    {
        if (write.ResolvedDeferred is not { Count: > 0 } resolved)
        {
            return;
        }

        var open = await db.CalcSubjectIssues
            .Where(i => i.CalcSubjectId == write.SubjectId && resolved.Contains(i.PeriodKey) && i.ResolvedAt == null)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var issue in open)
        {
            issue.Resolve(write.UtcNow);
        }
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
