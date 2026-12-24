// src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.Waiting.cs
using Ecr.Application.Documents.Waiting;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Integration;

/// <summary>
/// fx-held-back-values: the record of values that an approved month holds back (<see cref="WaitingValueRecorder"/>). Everything about it
/// is here; the write itself calls <see cref="HoldAsync"/> after the plan and <see cref="ReleaseAsync"/> at the end.
/// </summary>
/// <remarks>Only cells whose writer says what brings them (<see cref="IntegrationCellValue.Waiting"/>) take part.</remarks>
public sealed partial class IntegrationCellPatcher
{
    /// <summary>Saves the cells the plan leaves out, before the rest is written; a month returned meanwhile — plan again.</summary>
    private async Task HoldAsync(List<Target> targets, int attempt, CancellationToken ct)
    {
        if (waiting is null)
        {
            return;
        }

        var holding = new List<(Target Target, List<WaitingCellOutcome> Outcomes)>();
        foreach (var target in targets.Where(t => t.Pending))
        {
            var outcomes = LeftOut(target);
            if (outcomes.Count > 0)
            {
                holding.Add((target, outcomes));
            }
        }

        foreach (var (target, result) in await SaveAsync(holding, ct).ConfigureAwait(false))
        {
            if (result.Refusal is { } refusal)
            {
                target.Failure = refusal;
            }
            else if (!result.StillBlocked && attempt < MaxAttempts)
            {
                target.PlanAgain = true;
            }
            else if (!result.StillBlocked)
            {
                target.Unsettled.UnionWith(target.Plan!.SkippedApproved.Select(s => s.Cell));
            }
        }
    }

    /// <summary>
    /// The sheet of the instance is approved: the handler refuses the whole batch, and the refusal stays the result of the call, but
    /// each value waits. <c>true</c> — the month was returned meanwhile, or another month was approved after the plan: plan again.
    /// </summary>
    private async Task<bool> OwnMonthReturnedAsync(Target target, EcrException refusal, CancellationToken ct)
    {
        if (waiting is null || !WaitingRefusal.NeedsNewPlan(refusal))
        {
            return false;
        }

        if (!WaitingRefusal.IsOwnMonth(refusal))
        {
            return true;
        }

        var refused = target.Plan!.Rows
            .SelectMany(r => r.Cells.Select(c => $"{r.RowKey}:{c.ColumnCode}"))
            .ToHashSet(StringComparer.Ordinal);
        List<WaitingBlocker> month = [OwnMonth(target.PeriodKey.Value)];
        var outcomes = Recorded(target)
            .Where(c => refused.Contains(c.Address))
            .Select(c => Outcome(c.Cell, WaitingCellResult.Held, WaitingValueReason.ApprovedMonth, month))
            .ToList();
        var results = outcomes.Count == 0 ? [] : await SaveAsync([(target, outcomes)], ct).ConfigureAwait(false);
        return results.Exists(r => r.Result is { StillBlocked: false });
    }

    /// <inheritdoc />
    public async Task HoldRowsAsync(
        long documentId, long tableInstanceId, PeriodKey periodKey, IReadOnlyList<IntegrationRowUpsert> rows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var cells = rows
            .SelectMany(r => r.Cells.Select(c => new PlannedCell(r.RowKey, c.ColumnDefId, c.Value.Raw, c.Value.Kind) { Waiting = r.Waiting }))
            .ToList();
        if (waiting is null || cells.Count == 0)
        {
            return;
        }

        var target = new Target(tableInstanceId, periodKey, cells, new RowsOf(documentId));
        await ResolveTargetsAsync([target], ct).ConfigureAwait(false);
        if (target.Pending)
        {
            using (access?.ReuseSliceContexts())
            {
                await PlanAsync([target], ct).ConfigureAwait(false);
            }
        }

        if (target.Failure is { } failure)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }

        // What the plan would write waits for the month of the sheet; what it leaves out has its own reason.
        var planned = target.Plan!.Rows.SelectMany(r => r.Cells.Select(c => $"{r.RowKey}:{c.ColumnCode}")).ToHashSet(StringComparer.Ordinal);
        List<WaitingBlocker> month = [OwnMonth(periodKey.Value)];
        var held = LeftOut(target);
        held.AddRange(Recorded(target)
            .Where(c => planned.Contains(c.Address))
            .Select(c => Outcome(c.Cell, WaitingCellResult.Held, WaitingValueReason.ApprovedMonth, month)));
        if (held.Count > 0)
        {
            var results = await SaveAsync([(target, held)], ct).ConfigureAwait(false);
            if (results.Select(r => r.Result.Refusal).FirstOrDefault(r => r is not null) is { } refusal)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(refusal);
            }
        }

        if (target.HasWaiting)
        {
            await waiting
                .ReleaseAsync(
                    [.. await SettledAsync(target, planned, ct).ConfigureAwait(false)],
                    cells.Select(c => c.Waiting?.Mark).Where(m => m is not null).Min(), ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// After the write: what is written, unchanged or held by a person does not wait any more; what met a conflict or was refused by a
    /// rule goes on waiting, with the new value and reason.
    /// </summary>
    private async Task ReleaseAsync(List<Target> targets, CancellationToken ct)
    {
        foreach (var target in targets.Where(t => t.Unsettled.Count > 0 && t.Written is not null))
        {
            var others = (target.Written!.SkippedApprovedMonth ?? []).Where(s => !target.Unsettled.Contains(s.Cell)).ToList();
            target.Written = target.Written with
            {
                WriteConflicts = [.. (target.Written.WriteConflicts ?? []).Union(target.Unsettled, StringComparer.Ordinal)],
                SkippedApprovedMonth = others.Count == 0 ? null : others,
            };
        }

        var asked = waiting is null ? [] : targets.Where(t => t.HasWaiting && !t.Pending).ToList();
        if (asked.Count == 0)
        {
            return;
        }

        var left = new List<(Target Target, List<WaitingCellOutcome> Outcomes)>();
        var settled = new List<WaitingValueWrite>();
        foreach (var target in asked)
        {
            if (target.Failure is { } refused && WaitingRefusal.IsOwnMonth(refused))
            {
                // The rest of the batch: the source brings what the cells have already, so an older value does not wait there any more.
                var held = target.Plan!.Rows.SelectMany(r => r.Cells.Select(c => $"{r.RowKey}:{c.ColumnCode}")).ToHashSet(StringComparer.Ordinal);
                settled.AddRange(await SettledAsync(target, held, ct).ConfigureAwait(false));
                continue;
            }

            if (target.Written is not { } written)
            {
                // The refusal of one single cell is a verdict about it; that of a batch says nothing about each cell.
                if (target.Cells.Count == 1 && target.Failure is BusinessRuleException or DomainException)
                {
                    left.Add((target, [.. Recorded(target).Select(c => Outcome(c.Cell, WaitingCellResult.NotWritten, WaitingValueReason.Rejected))]));
                }

                continue;
            }

            var conflicts = (written.WriteConflicts ?? []).ToHashSet(StringComparer.Ordinal);
            if (conflicts.Count > 0)
            {
                left.Add((target,
                [
                    .. Recorded(target).Where(c => conflicts.Contains(c.Address))
                        .Select(c => Outcome(c.Cell, WaitingCellResult.NotWritten, WaitingValueReason.WriteConflict)),
                ]));
            }

            settled.AddRange(await SettledAsync(target, conflicts, ct).ConfigureAwait(false));
        }

        _ = await SaveAsync(left, ct).ConfigureAwait(false);

        // One call has one writer, so one mark; without a mark nothing was waiting when the writer began, and nothing is removed.
        var mark = asked.SelectMany(t => t.Cells).Select(c => c.Waiting?.Mark).Where(m => m is not null).Min();
        await waiting!.ReleaseAsync(settled, mark, ct).ConfigureAwait(false);
    }

    /// <summary>All cells of the call but those left out by the plan and <paramref name="unwritten"/>.</summary>
    private Task<IEnumerable<WaitingValueWrite>> SettledAsync(Target target, HashSet<string> unwritten, CancellationToken ct)
    {
        var waits = LeftOut(target).Select(o => o.Cell).ToHashSet();
        return WritesAsync(
            target,
            [
                .. Recorded(target)
                    .Where(c => !unwritten.Contains(c.Address) && !waits.Contains(new WaitingCellAddress(c.Cell.RowKey, c.Cell.ColumnDefId)))
                    .Select(c => Outcome(c.Cell, WaitingCellResult.Settled)),
            ],
            ct);
    }

    /// <summary>Cells the plan does not write, with the reason: held by an approved month, or not written for another reason.</summary>
    private static List<WaitingCellOutcome> LeftOut(Target target)
    {
        if (target.Plan is not { } plan)
        {
            return [];
        }

        var reasons = new Dictionary<string, WaitingValueReason>(StringComparer.Ordinal);
        foreach (var skip in plan.SkippedApproved)
        {
            reasons[skip.Cell] = WaitingValueReason.ApprovedMonth;
        }

        if (target.HasWaiting)
        {
            foreach (var cell in plan.AwaitingConfirmation)
            {
                reasons[cell] = WaitingValueReason.NeedsConfirmation;
            }

            foreach (var cell in plan.SkippedClosed)
            {
                reasons[cell[..cell.LastIndexOf('@')]] = WaitingValueReason.PeriodClosed;
            }

            foreach (var cell in plan.Rejected)
            {
                reasons[cell] = WaitingValueReason.Rejected;
            }
        }

        return reasons.Count == 0
            ? []
            : [.. Recorded(target)
                .Where(c => reasons.ContainsKey(c.Address))
                .Select(c => reasons[c.Address] == WaitingValueReason.ApprovedMonth
                    ? Outcome(c.Cell, WaitingCellResult.Held, WaitingValueReason.ApprovedMonth, target.Blockers.GetValueOrDefault(c.Address))
                    : Outcome(c.Cell, WaitingCellResult.NotWritten, reasons[c.Address]))];
    }

    /// <summary>Saves outcomes of several instances; the result of an instance is the worst of its parts.</summary>
    private async Task<List<(Target Target, WaitingHoldResult Result)>> SaveAsync(
        List<(Target Target, List<WaitingCellOutcome> Outcomes)> cells, CancellationToken ct)
    {
        if (cells.Count == 0)
        {
            return [];
        }

        await ResolveSheetsAsync([.. cells.Select(c => c.Target)], ct).ConfigureAwait(false);
        var holds = new List<(Target Target, WaitingHold Hold)>();
        foreach (var (target, outcomes) in cells)
        {
            // A blocker of the cell's own month is told by period only: its sheet is the sheet of the table.
            var named = outcomes
                .Select(o => o.Blockers is null
                    ? o
                    : o with { Blockers = [.. o.Blockers.Select(b => b.SheetDefId == 0 ? b with { SheetDefId = target.SheetDefId } : b)] })
                .ToList();
            holds.AddRange((await WritesAsync(target, named, ct).ConfigureAwait(false))
                .Select(w => (target, new WaitingHold(target.SheetDefId, null, w))));
        }

        var results = await waiting!.HoldAsync([.. holds.Select(h => h.Hold)], ct).ConfigureAwait(false);
        return
        [
            .. holds.Zip(results, (hold, result) => (hold.Target, Result: result))
                .GroupBy(r => r.Target)
                .Select(g => (g.Key, new WaitingHoldResult(
                    g.All(r => r.Result.StillBlocked), g.Select(r => r.Result.Refusal).FirstOrDefault(r => r is not null)))),
        ];
    }

    /// <summary>
    /// Outcomes by the instance that OWNS the cell: a value of the year or of another month lives in one instance, whatever month the
    /// writer came from.
    /// </summary>
    private async Task<IEnumerable<WaitingValueWrite>> WritesAsync(Target target, List<WaitingCellOutcome> outcomes, CancellationToken ct)
    {
        await ResolveOwnersAsync(target, [.. outcomes.Select(o => o.Cell.ColumnDefId).Distinct()], ct).ConfigureAwait(false);
        var origins = target.Cells.Where(c => c.Waiting is not null).Select(c => c.Waiting!.Origin).Distinct().ToList();
        return outcomes
            .GroupBy(o => target.OwnerOf.GetValueOrDefault(o.Cell.ColumnDefId, (target.TableInstanceId, target.PeriodKey.Value)))
            .SelectMany(g => origins.Select(origin => new WaitingValueWrite(
                target.DocumentId, target.TableDefId, g.Key.Item1, g.Key.Item2, origin, [.. g], target.HasWaiting)));
    }

    private async Task ResolveSheetsAsync(List<Target> targets, CancellationToken ct)
    {
        var tables = targets.Where(t => t.SheetDefId == 0).Select(t => t.TableDefId).Distinct().ToList();
        if (tables.Count == 0)
        {
            return;
        }

        var sheets = await db.TableDefs
            .AsNoTracking()
            .Where(t => tables.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.SheetDefId, ct)
            .ConfigureAwait(false);
        foreach (var target in targets)
        {
            target.SheetDefId = sheets.GetValueOrDefault(target.TableDefId, target.SheetDefId);
        }
    }

    private async Task ResolveOwnersAsync(Target target, List<int> columns, CancellationToken ct)
    {
        if (target.Routing is not { } routing)
        {
            return;
        }

        var periodOf = new Dictionary<int, int>();
        foreach (var id in columns.Where(c => !target.OwnerOf.ContainsKey(c) && target.ColumnById.ContainsKey(c)))
        {
            periodOf[id] = (await monthRouter!
                .OwnerPeriodAsync(routing.Document, routing.Table, target.ColumnById[id], target.PeriodKey, ct)
                .ConfigureAwait(false)).Value;
        }

        var foreign = periodOf.Values.Where(p => p != target.PeriodKey.Value).Distinct().ToList();
        var instances = foreign.Count == 0
            ? []
            : await db.TableInstances
                .AsNoTracking()
                .Where(i => i.DocumentId == target.DocumentId && i.TableDefId == target.TableDefId && i.SheetCopyId == null
                            && foreign.Contains(i.PeriodKeyValue))
                .ToDictionaryAsync(i => i.PeriodKeyValue, i => i.Id, ct)
                .ConfigureAwait(false);
        foreach (var (column, period) in periodOf)
        {
            target.OwnerOf[column] = instances.TryGetValue(period, out var instance)
                ? (instance, period)
                : (target.TableInstanceId, target.PeriodKey.Value);
        }
    }

    /// <summary>Cells that take part, each once, with the address the plan uses.</summary>
    private static IEnumerable<(PlannedCell Cell, string Address)> Recorded(Target target)
        => target.Cells
            .Where(c => c.Waiting is not null && target.ColumnById.ContainsKey(c.ColumnDefId))
            .DistinctBy(c => (c.RowKey.ToUpperInvariant(), c.ColumnDefId))
            .Select(c => (c, $"{c.RowKey}:{target.ColumnById[c.ColumnDefId].Code}"));

    private static WaitingCellOutcome Outcome(
        PlannedCell cell, WaitingCellResult result, WaitingValueReason? reason = null, IReadOnlyList<WaitingBlocker>? blockers = null)
        => new(
            new WaitingCellAddress(cell.RowKey, cell.ColumnDefId), result, reason,
            result == WaitingCellResult.Settled ? null : WaitingValueText.Of(cell.Value),
            blockers, cell.Waiting!.SourceEntityId, cell.Waiting.MapId);

    private static List<WaitingBlocker> BlockersOf(EditDecision decision)
        => decision.BlockingSheets is { Count: > 0 } sheets
            ? [.. sheets.Select(s => new WaitingBlocker(s.SheetDefId, null, s.Months, Shared: true))]
            : [new WaitingBlocker(0, null, decision.BlockingMonths ?? [], Shared: true)];

    /// <summary>The month the cell belongs to; <c>0</c> — the sheet of the table, which is read only when something is held.</summary>
    private static WaitingBlocker OwnMonth(int period) => new(0, null, [period], Shared: false);
}
