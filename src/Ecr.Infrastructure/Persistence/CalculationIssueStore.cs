// src/Ecr.Infrastructure/Persistence/CalculationIssueStore.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="ICalculationIssueStore"/> over <see cref="EcrDbContext"/> (AN-69).</summary>
/// <remarks>
/// ⛔ Replacement is "delete the previous sweep rows, add the current ones": the table keeps only the latest state (human decision
/// 28.10). The delete runs immediately (in the caller's transaction), the new rows are only added to the context - the
/// caller saves them with the same <c>SaveChanges</c> as the switch of the run's currency.
/// </remarks>
public sealed class CalculationIssueStore(EcrDbContext db, IClock clock, IRowExclusion? exclusion = null) : ICalculationIssueStore
{
    /// <inheritdoc />
    public async Task<int> ReplaceAsync(
        long calculationRunId,
        IReadOnlyCollection<long> evaluatedTableInstanceIds,
        IReadOnlyCollection<CalculationIssueInput> issues,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evaluatedTableInstanceIds);
        ArgumentNullException.ThrowIfNull(issues);

        // The period is the sweep key; a run without a period (a year without instances) recalculated nothing.
        var run = await db.CalculationRuns
            .AsNoTracking()
            .Where(r => r.Id == calculationRunId)
            .Select(r => new { Period = r.PeriodKey ?? 0, r.DocumentId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var period = run?.Period ?? 0;
        if (period == 0)
        {
            return 0;
        }

        // AN-160: self-healing - issues of tables with no active methodology binding (bindings were removed, and the sweep no longer visits this
        // table) are removed on every sweep of the same document and period.
        _ = await DeleteForUnboundTablesAsync(run!.DocumentId, period, null, ct).ConfigureAwait(false);

        if (evaluatedTableInstanceIds.Count == 0)
        {
            return 0;
        }

        var ids = evaluatedTableInstanceIds.Distinct().ToList();
        var instances = await db.TableInstances
            .AsNoTracking()
            .Where(t => t.PeriodKeyValue == period && ids.Contains(t.Id))
            .Select(t => new { t.Id, t.DocumentId, t.TableDefId, t.SheetCopyId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // 1. Previous issues of these (document × table × copy) - away, even if there are no current ones.
        foreach (var scope in instances.GroupBy(i => (i.DocumentId, i.SheetCopyId)))
        {
            var documentId = scope.Key.DocumentId;
            var copyId = scope.Key.SheetCopyId;
            var tableDefIds = scope.Select(i => i.TableDefId).Distinct().ToList();

            await (copyId is { } copy
                    ? db.CalculationIssues.Where(x => x.DocumentId == documentId && x.PeriodKey == period
                        && x.SheetCopyId == copy && x.TableDefId != null && tableDefIds.Contains(x.TableDefId.Value))
                    : db.CalculationIssues.Where(x => x.DocumentId == documentId && x.PeriodKey == period
                        && x.SheetCopyId == null && x.TableDefId != null && tableDefIds.Contains(x.TableDefId.Value)))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        }

        // 2. Current ones - up to the per-table ceiling, by row number.
        var byInstance = instances.ToDictionary(i => i.Id);
        var now = clock.UtcNow;
        var dropped = 0;
        foreach (var table in issues.Where(i => byInstance.ContainsKey(i.TableInstanceId)).GroupBy(i => i.TableInstanceId))
        {
            var instance = byInstance[table.Key];
            // B66: the summaries (RowInactive - one per table, YearResultHeld - one per column, CompositionSum - a bounded number) are outside the ceiling: cutting them off
            // with rows of smaller numbers would mean
            // again staying silent about the reason for the zero.
            var summaries = table.Where(i => IsSummary(i.Kind)).ToList();
            var ordered = table.Where(i => !IsSummary(i.Kind)).OrderBy(i => i.RowNumber).ToList();
            dropped += Math.Max(0, ordered.Count - ICalculationIssueStore.MaxPerTable);

            foreach (var issue in summaries.Concat(ordered.Take(ICalculationIssueStore.MaxPerTable)))
            {
                db.CalculationIssues.Add(new CalculationIssue(
                    instance.DocumentId, period, instance.TableDefId, instance.SheetCopyId,
                    issue.RowKey, issue.RowNumber, issue.MethodologyId, calculationRunId, now, issue.Kind,
                    issue.StepCode, issue.ErrorCode, issue.AffectedCount));
            }
        }

        return dropped;
    }

    /// <inheritdoc />
    public async Task<int> DeleteForUnboundTablesAsync(
        long? documentId, int? periodKey, IReadOnlyCollection<int>? tableDefIds, CancellationToken ct)
    {
        if (tableDefIds is { Count: 0 })
        {
            return 0;
        }

        // The set is one ExecuteDelete with NOT EXISTS over the active bindings; there is no history or audit here (only current rows).
        var query = db.CalculationIssues
            .Where(i => !db.CalculationBindings.Any(b => b.TableDefId == i.TableDefId && b.IsActive))

            // R4: a month approved with bindings of this table keeps its issues, as it keeps its results.
            .Where(i => !db.ApprovalStates.Any(a =>
                a.DocumentId == i.DocumentId && a.PeriodKey == i.PeriodKey && a.SheetCopyId == i.SheetCopyId
                && a.Status == Domain.Enums.DocumentStatus.Approved
                && db.ApprovedBindingSetItems.Any(f => f.SetId == a.ApprovedBindingSetId && f.TableDefId == i.TableDefId)))

            // An entry about a held number of the year belongs to the first month, and any approved month of the year holds the number.
            .Where(i => i.Kind != ICalculationIssueStore.YearResultHeld || !db.ApprovalStates.Any(a =>
                a.DocumentId == i.DocumentId && a.PeriodKey / 100 == i.PeriodKey / 100 && a.SheetCopyId == null
                && a.Status == Domain.Enums.DocumentStatus.Approved
                && db.ApprovedBindingSetItems.Any(f => f.SetId == a.ApprovedBindingSetId && f.TableDefId == i.TableDefId)));
        if (documentId is { } doc)
        {
            query = query.Where(i => i.DocumentId == doc);
        }

        if (periodKey is { } period)
        {
            query = query.Where(i => i.PeriodKey == period);
        }

        if (tableDefIds is not null)
        {
            var ids = tableDefIds.Distinct().ToList();
            query = query.Where(i => i.TableDefId != null && ids.Contains(i.TableDefId.Value));
        }

        return await query.ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    /// <summary>How many keys in one <c>IN</c> (the SQL Server parameter ceiling is 2100).</summary>
    private const int CarryOverChunkSize = 1_000;

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Issue keys first (reads without locks under RCSI, seek <c>IX_CalculationIssue_Run</c>), then UPDATE only by
    /// keys: the UPDATE target under RCSI is read with locks, and a run predicate with <c>EXISTS</c> over instances could pass through
    /// foreign rows under the lock of another document's switch (the same 1205 class as in <c>SwitchCurrentRunAsync</c>).
    /// </remarks>
    public async Task<int> CarryOverAsync(
        long calculationRunId, IReadOnlyCollection<long> supersededRunIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(supersededRunIds);
        var runIds = supersededRunIds.Where(id => id != calculationRunId).Distinct().ToList();
        if (runIds.Count == 0)
        {
            return 0;
        }

        var carried = new List<long>();
        foreach (var chunk in runIds.Chunk(CarryOverChunkSize))
        {
            carried.AddRange(await db.CalculationIssues
                .AsNoTracking()
                .Where(i => chunk.Contains(i.CalculationRunId)
                            && db.TableInstances.Any(t => t.DocumentId == i.DocumentId
                                                          && t.TableDefId == i.TableDefId
                                                          && t.PeriodKeyValue == i.PeriodKey
                                                          && (t.SheetCopyId == i.SheetCopyId
                                                              || (t.SheetCopyId == null && i.SheetCopyId == null))))
                .Select(i => i.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        var total = 0;
        foreach (var chunk in carried.Chunk(CarryOverChunkSize))
        {
            total += await db.CalculationIssues
                .Where(i => chunk.Contains(i.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.CalculationRunId, calculationRunId), ct)
                .ConfigureAwait(false);
        }

        return total;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ b29 required-inputs-server (P-1202-REQUIRED-SUBMITTED-NO-MARKS): "missing inputs" (<c>MissingInputs</c>, Warn) of a sheet
    /// SUBMITTED or APPROVED for this period is not returned - exactly by the <c>wf.ApprovalState</c> of the same sheet and copy.
    /// The row stays in the database: a return to draft (or a rejection) brings it back. One read filter for any
    /// layout (monthly template and yearly one - where each month is read separately by its own period).
    /// </remarks>
    public async Task<IReadOnlyList<CalculationIssueRow>> ListAsync(
        long documentId, int periodKey, long? sheetCopyId, CancellationToken ct)
    {
        var hiddenGivesReason = HiddenGivesReason();
        var stored = await WithHeldColumnsAsync(documentId, periodKey, await (
                from i in db.CalculationIssues.AsNoTracking()
                where i.DocumentId == documentId && i.PeriodKey == periodKey && i.SheetCopyId == sheetCopyId
                join t in db.TableDefs.AsNoTracking() on i.TableDefId equals (int?)t.Id
                where i.Kind != ICalculationIssueStore.RegistryNote || hiddenGivesReason.Any()
                where i.Kind != ICalculationIssueStore.MissingInputs
                      || !db.ApprovalStates.Any(a => a.DocumentId == documentId && a.PeriodKey == periodKey
                                                     && a.SheetDefId == t.SheetDefId && a.SheetCopyId == sheetCopyId
                                                     && (a.Status == DocumentStatus.Submitted || a.Status == DocumentStatus.Approved))
                join m in db.Methodologies.AsNoTracking() on i.MethodologyId equals (int?)m.Id into methods
                from m in methods.DefaultIfEmpty()
                orderby t.Id, i.RowNumber
                select new CalculationIssueRow(
                    t.Id, t.Code, i.SheetCopyId, i.RowNumber, i.RowKey, i.Kind,
                    m == null ? null : m.Code, i.DetectedAt, i.MethodologyId, i.StepCode, i.ErrorCode, i.AffectedCount,
                    i.CalculationRunId))
            .ToListAsync(ct)
            .ConfigureAwait(false), ct).ConfigureAwait(false);

        // A copy of a sheet has rows and results of its own month.
        return sheetCopyId is null
            ? [.. stored, .. await OfApprovedFirstMonthAsync((await LateRowYearResults.ListAsync(db, exclusion, documentId, [periodKey], ct).ConfigureAwait(false))[periodKey]).ConfigureAwait(false)]
            : stored;

        // No command more unless there is such an entry.
        Task<IReadOnlyList<CalculationIssueRow>> OfApprovedFirstMonthAsync(IEnumerable<CalculationIssueRow> entries)
            => WithHeldColumnsAsync(documentId, periodKey, [.. entries], ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚡ b31 issues-sql: the same query and filter "a submitted/approved sheet does not return MissingInputs" (by the period of EACH
    /// row), but for all periods together; the order within a period is the same (table, row number).
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<CalculationIssueRow>>> ListForPeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, long? sheetCopyId, CancellationToken ct)
    {
        var keys = periodKeys.Distinct().ToList();
        var result = keys.ToDictionary(k => k, _ => (IReadOnlyList<CalculationIssueRow>)[]);
        if (keys.Count == 0)
        {
            return result;
        }

        var hiddenGivesReason = HiddenGivesReason();
        var rows = await (
                from i in db.CalculationIssues.AsNoTracking()
                where i.DocumentId == documentId && keys.Contains(i.PeriodKey) && i.SheetCopyId == sheetCopyId
                join t in db.TableDefs.AsNoTracking() on i.TableDefId equals (int?)t.Id
                where i.Kind != ICalculationIssueStore.RegistryNote || hiddenGivesReason.Any()
                where i.Kind != ICalculationIssueStore.MissingInputs
                      || !db.ApprovalStates.Any(a => a.DocumentId == documentId && a.PeriodKey == i.PeriodKey
                                                     && a.SheetDefId == t.SheetDefId && a.SheetCopyId == sheetCopyId
                                                     && (a.Status == DocumentStatus.Submitted || a.Status == DocumentStatus.Approved))
                join m in db.Methodologies.AsNoTracking() on i.MethodologyId equals (int?)m.Id into methods
                from m in methods.DefaultIfEmpty()
                orderby i.PeriodKey, t.Id, i.RowNumber
                select new
                {
                    i.PeriodKey,
                    Row = new CalculationIssueRow(
                        t.Id, t.Code, i.SheetCopyId, i.RowNumber, i.RowKey, i.Kind,
                        m == null ? null : m.Code, i.DetectedAt, i.MethodologyId, i.StepCode, i.ErrorCode, i.AffectedCount,
                        i.CalculationRunId),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var group in rows.GroupBy(r => r.PeriodKey))
        {
            result[group.Key] = [.. group.Select(r => r.Row)];
        }

        // Only the first month of a year has them, so these are two commands for all periods.
        foreach (var (period, ofPeriod) in result.Where(r => r.Value.Any(i => i.Kind == ICalculationIssueStore.YearResultHeld)).ToList())
        {
            result[period] = await WithHeldColumnsAsync(documentId, period, ofPeriod, ct).ConfigureAwait(false);
        }

        if (sheetCopyId is null)
        {
            foreach (var late in await LateRowYearResults.ListAsync(db, exclusion, documentId, keys, ct).ConfigureAwait(false))
            {
                result[late.Key] = [.. result[late.Key], .. await WithHeldColumnsAsync(documentId, late.Key, [.. late], ct).ConfigureAwait(false)];
            }
        }

        return result;
    }

    /// <summary>
    /// F400: a row while the switch of hidden owners is on. Notes stored while it was on are not shown once it is off: then nothing is as with the switch.
    /// A part of the command that asks, no command of its own.
    /// </summary>
    private IQueryable<string> HiddenGivesReason()
        => db.Database.SqlQuery<string>($"""
            SELECT s.Value AS [Value] FROM sys_ecr.SystemSetting AS s
             WHERE s.[Key] = {Application.Calculations.HiddenOwnerRules.SettingKey} AND LOWER(LTRIM(RTRIM(s.Value))) = N'true'
            """);

    private static bool IsApprovedValue(string? kind) => kind is ICalculationIssueStore.YearResultHeld or ICalculationIssueStore.YearResultOutdated;

    private static bool IsSummary(string? kind)
        => kind is ICalculationIssueStore.RowInactive or ICalculationIssueStore.YearResultHeld or ICalculationIssueStore.CompositionSum
            or ICalculationIssueStore.RegistryNote;

    /// <summary>
    /// Names the columns of the held results of the year and leaves only the months that are still approved; no command when there are none.
    /// </summary>
    private async Task<IReadOnlyList<CalculationIssueRow>> WithHeldColumnsAsync(
        long documentId, int periodKey, IReadOnlyList<CalculationIssueRow> rows, CancellationToken ct)
    {
        var tables = rows.Where(r => IsApprovedValue(r.Kind)).Select(r => r.TableDefId).Distinct().ToList();
        if (tables.Count == 0)
        {
            return rows;
        }

        var columns = (await db.ColumnDefs
                .AsNoTracking()
                .Where(c => tables.Contains(c.TableDefId) && !c.IsDeleted)
                .Join(db.TableDefs, c => c.TableDefId, t => t.Id, (c, t) => new { c.TableDefId, t.SheetDefId, c.Id, c.Code, c.HeaderL10n })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(
                c => (c.TableDefId, c.Code.ToUpperInvariant()),
                c => (c.SheetDefId, Column: new CalculationIssueColumn(c.Id, c.Code, c.HeaderL10n)));
        var year = periodKey / 100 * 100;
        var approved = (await SheetMonthApprovals
                .OfOriginalsAsync(
                    db, documentId, [.. columns.Values.Select(c => c.SheetDefId).Distinct()], [.. Enumerable.Range(1, 12).Select(m => year + m)], ct)
                .ConfigureAwait(false))
            .Select(a => (a.SheetDefId, a.PeriodKey % 100))
            .ToHashSet();
        return
        [
            .. rows.Select(r => IsApprovedValue(r.Kind)
                                && columns.TryGetValue((r.TableDefId, r.StepCode?.ToUpperInvariant() ?? string.Empty), out var of)
                ? r with { HeldColumn = of.Column, ErrorCode = StillApproved(r.ErrorCode, of.SheetDefId) }
                : r),
        ];

        // A month returned since the run holds nothing any more, even when the first month is closed and no run follows.
        string StillApproved(string? months, int sheetDefId)
            => string.Concat((months ?? string.Empty).Select(
                (digit, index) => index >= HeldYearColumn.MonthCount || approved.Contains((sheetDefId, index + 1)) ? digit : '0'));
    }
}
