// src/Ecr.Application/Documents/Waiting/WaitingValueRecorder.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.Waiting;

/// <summary>Cells of one instance that a run did not write.</summary>
/// <param name="SheetDefId">Sheet of the cells.</param>
/// <param name="CopyId">Its copy; <c>null</c> — the original.</param>
/// <param name="Write">
/// Outcomes. The blockers of a held cell name sheets and months; which copies of a sheet are approved is found out here.
/// </param>
public sealed record WaitingHold(int SheetDefId, long? CopyId, WaitingValueWrite Write);

/// <summary>What became of a <see cref="WaitingHold"/>.</summary>
/// <param name="StillBlocked">
/// <c>false</c> — a month was returned meanwhile: nothing of the last transaction is saved, and the write has to be planned again.
/// </param>
/// <param name="Refusal">The locks were refused (busy, the project moves to another version, the document is gone).</param>
public sealed record WaitingHoldResult(bool StillBlocked, EcrException? Refusal = null);

/// <summary>
/// Keeps the record of values that wait because of an approved month. The one place for every writer of source values: first
/// <see cref="HoldAsync"/> for the cells that are not written, then the write itself, then <see cref="ReleaseAsync"/>.
/// </summary>
/// <remarks>
/// The order matters: a value that waits is saved before the rest is written, so a failure in between loses nothing — the job runs
/// again as a whole. The release comes after the commit of the write. It removes a line only if no run has found the value waiting since
/// this run began to read its source (<see cref="IWaitingValueStore.MarkAsync"/>): a run that did has the newer number, and only its line
/// tells that the number waits. Every sighting counts, also one that changes nothing. A failure before the release leaves a line too
/// many until the next run, never one too few.
/// </remarks>
public sealed class WaitingValueRecorder(IWaitingValueStore store, ISheetEditGate gate, IUnitOfWork uow, IClock clock)
{
    /// <summary>To be called BEFORE the run reads its source; the result goes into <see cref="WaitingValueSource.Mark"/>.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<long> BeginAsync(CancellationToken ct) => store.MarkAsync(ct);

    /// <summary>The same, or <c>null</c> when the source has nothing waiting.</summary>
    /// <param name="sourceEntityId">Source.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<long?> BeginIfWaitingAsync(int sourceEntityId, CancellationToken ct) => store.MarkIfWaitingAsync(sourceEntityId, ct);

    /// <summary>Saves the cells that were not written, each instance in short transactions of its own.</summary>
    /// <param name="holds">Instances with such cells.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Result of each, in the order of <paramref name="holds"/>.</returns>
    public async Task<IReadOnlyList<WaitingHoldResult>> HoldAsync(IReadOnlyList<WaitingHold> holds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(holds);
        if (holds.Count == 0)
        {
            return [];
        }

        var approved = await ApprovedAsync(holds, ct).ConfigureAwait(false);
        var real = holds.Select(h => h with { Write = WithCopies(h, approved) }).ToList();

        // The same values wait as in the last run, day after day: one read and one narrow update for all, no transaction and no lock.
        var stored = (await store.ReadAsync([.. real.Select(h => h.Write)], ct).ConfigureAwait(false))
            .ToLookup(v => (v.TableInstanceId, v.PeriodKey));

        var results = new WaitingHoldResult?[real.Count];
        var same = new List<int>();
        var lines = 0;
        for (var i = 0; i < real.Count; i++)
        {
            var hold = real[i];

            // A cell that nothing blocks any more: the write is planned again.
            if (hold.Write.Outcomes.Any(o => o is { Result: WaitingCellResult.Held, Blockers: null or { Count: 0 } }))
            {
                results[i] = new WaitingHoldResult(StillBlocked: false);
                continue;
            }

            var known = stored[(hold.Write.TableInstanceId, hold.Write.PeriodKey)].ToList();
            var plan = WaitingValuePlan.Of(known, hold.Write, clock.UtcNow);
            if (plan.Added.Count + plan.Changed.Count + plan.Removed.Count == 0)
            {
                same.Add(i);
                lines += known.Count;
                continue;
            }

            results[i] = await SaveAsync(hold with { Write = hold.Write with { HasStored = known.Count > 0 } }, ct).ConfigureAwait(false);
        }

        // Also a line whose value was not written for another reason: this run has read the source later than one that began before it.
        var complete = lines == 0
                       || await store.TouchAsync([.. same.Select(i => real[i].Write)], clock.UtcNow, ct).ConfigureAwait(false) >= lines;
        foreach (var i in same)
        {
            // A line went away between the read and the update: an older run has removed it. It is saved anew, under the locks.
            results[i] = complete
                ? new WaitingHoldResult(StillBlocked: true)
                : await SaveAsync(real[i] with { Write = real[i].Write with { HasStored = true } }, ct).ConfigureAwait(false);
        }

        return [.. results.Select(r => r!)];
    }

    /// <summary>Removes the settled cells; no command when nothing waited in these instances.</summary>
    /// <param name="writes">Outcomes of the run.</param>
    /// <param name="mark"><see cref="BeginAsync"/> of the run; <c>null</c> — nothing was waiting when it began: it removes nothing.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task ReleaseAsync(IReadOnlyCollection<WaitingValueWrite> writes, long? mark, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writes);
        if (mark is not { } since)
        {
            return;
        }

        var settled = writes.Where(w => w.HasStored && w.Outcomes.Any(o => o.Result == WaitingCellResult.Settled)).ToList();
        if (settled.Count > 0)
        {
            await store.ReleaseAsync(settled, since, ct).ConfigureAwait(false);
        }
    }

    private async Task<WaitingHoldResult> SaveAsync(WaitingHold hold, CancellationToken ct)
    {
        foreach (var step in WaitingHoldStep.Of(hold.SheetDefId, hold.CopyId, hold.Write))
        {
            var holds = true;
            try
            {
                await uow.ExecuteInTransactionAsync(
                    async innerCt =>
                    {
                        // The one order of all writers: the structure of the document, then sheet, copy, month.
                        _ = await gate
                            .EnterStructureForPeriodAsync(hold.Write.DocumentId, exclusive: false, hold.Write.PeriodKey, innerCt)
                            .ConfigureAwait(false);
                        var states = await gate
                            .EnterSheetsAsync(
                                hold.Write.DocumentId, [.. step.Locks.Select(s => new SheetPeriod(s.SheetDefId, s.CopyId, s.Period))], innerCt)
                            .ConfigureAwait(false);
                        var statusOf = step.Locks.Zip(states).ToDictionary(s => (s.First.SheetDefId, s.First.CopyId, s.First.Period), s => s.Second);

                        holds = step.StillHolds((sheet, copy, period) => statusOf.TryGetValue((sheet, copy, period), out var s) ? s : null);
                        if (!holds)
                        {
                            return;
                        }

                        var write = hold.Write with { Outcomes = step.Cells };
                        var stored = await store.ReadAsync([write], innerCt).ConfigureAwait(false);
                        await store.SaveAsync(WaitingValuePlan.Of(stored, write, clock.UtcNow), innerCt).ConfigureAwait(false);
                        if (stored.Count > 0)
                        {
                            _ = await store.TouchAsync([write], clock.UtcNow, innerCt).ConfigureAwait(false);
                        }
                    },
                    ct).ConfigureAwait(false);
            }
            catch (EcrException refusal)
            {
                return new WaitingHoldResult(StillBlocked: true, refusal);
            }

            if (!holds)
            {
                return new WaitingHoldResult(StillBlocked: false);
            }
        }

        return new WaitingHoldResult(StillBlocked: true);
    }

    private async Task<ILookup<(long Document, int Sheet, int Period), long?>> ApprovedAsync(IReadOnlyList<WaitingHold> holds, CancellationToken ct)
    {
        var blockers = holds.SelectMany(h => h.Write.Outcomes).SelectMany(o => o.Blockers ?? []).ToList();
        IReadOnlyList<ApprovedBlockerMonth> approved = blockers.Count == 0
            ? []
            : await store
                .ApprovedAsync(
                    [.. holds.Select(h => h.Write.DocumentId).Distinct()],
                    [.. blockers.Select(b => b.SheetDefId).Distinct()],
                    [.. blockers.SelectMany(b => b.Periods).Distinct()],
                    ct)
                .ConfigureAwait(false);
        return approved.ToLookup(a => (a.DocumentId, a.SheetDefId, a.PeriodKey), a => a.CopyId);
    }

    /// <summary>
    /// A decision names the sheet and the month, while a sheet may be approved on a copy only: each blocker becomes the originals and
    /// copies that are approved. The month of the cell itself is a matter of its own sheet or copy only.
    /// </summary>
    private static WaitingValueWrite WithCopies(WaitingHold hold, ILookup<(long Document, int Sheet, int Period), long?> approved)
        => hold.Write with
        {
            Outcomes =
            [
                .. hold.Write.Outcomes.Select(o => o.Result != WaitingCellResult.Held
                    ? o
                    : o with
                    {
                        Blockers =
                        [
                            .. (o.Blockers ?? []).SelectMany(b => b.Shared
                                ? b.Periods
                                    .SelectMany(p => approved[(hold.Write.DocumentId, b.SheetDefId, p)].Select(copy => (Copy: copy, Period: p)))
                                    .Where(x => b.SheetDefId != hold.SheetDefId || x.Copy == hold.CopyId) // another copy has cells of its own
                                    .GroupBy(x => x.Copy, x => x.Period)
                                    .Select(g => b with { CopyId = g.Key, Periods = [.. g] })
                                : [b]),
                        ],
                    }),
            ],
        };
}
