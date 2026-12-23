// src/Ecr.Application/Documents/Waiting/WaitingValuePlan.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.Waiting;

/// <summary>What changes in the stored waiting values after one run in one instance.</summary>
/// <param name="Added">New.</param>
/// <param name="Changed">Stored, to be saved again.</param>
/// <param name="Removed">They no longer wait, or are replaced by one of <paramref name="Added"/>.</param>
public sealed record WaitingValuePlan(
    IReadOnlyList<WaitingCellValue> Added, IReadOnlyList<WaitingCellValue> Changed, IReadOnlyList<WaitingCellValue> Removed)
{
    /// <summary>
    /// Compares what is stored with what the run found. Only a settled cell stops waiting: a conflict, a closed month, a confirmation or
    /// a refused value would otherwise take away a value that nobody has written.
    /// </summary>
    /// <param name="stored">Stored values of the instance and origin.</param>
    /// <param name="write">What the run found.</param>
    /// <param name="utcNow">Time of the run.</param>
    public static WaitingValuePlan Of(IReadOnlyCollection<WaitingCellValue> stored, WaitingValueWrite write, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(write);

        // Row keys compare as in the database: without case.
        var byCell = stored
            .Where(s => s.TableInstanceId == write.TableInstanceId && s.PeriodKey == write.PeriodKey && s.Origin == write.Origin)
            .ToDictionary(s => Key(s.RowKey, s.ColumnDefId));
        var added = new List<WaitingCellValue>();
        var changed = new List<WaitingCellValue>();
        var removed = new List<WaitingCellValue>();
        var seen = new HashSet<(string, int)>();
        foreach (var outcome in write.Outcomes)
        {
            var key = Key(outcome.Cell.RowKey, outcome.Cell.ColumnDefId);
            if (!seen.Add(key))
            {
                throw new ArgumentException($"The cell {outcome.Cell.RowKey}:{outcome.Cell.ColumnDefId} has two outcomes in one run.", nameof(write));
            }

            var known = byCell.GetValueOrDefault(key);
            if (outcome.Result == WaitingCellResult.Settled)
            {
                if (known is not null)
                {
                    removed.Add(known);
                }

                continue;
            }

            var held = outcome.Result == WaitingCellResult.Held;
            if (outcome.Reason is not { } reason
                || held != (reason == WaitingValueReason.ApprovedMonth)
                || (held && outcome.Blockers is not { Count: > 0 }))
            {
                throw new ArgumentException(
                    $"The cell {outcome.Cell.RowKey}:{outcome.Cell.ColumnDefId} was not written, and why does not fit: {outcome.Reason}.", nameof(write));
            }

            var blockers = outcome.Blockers is null ? null : WaitingBlockers.Json(outcome.Blockers);
            if (known is not null && (!held || (known.SourceEntityId == outcome.SourceEntityId && known.MapId == outcome.MapId)))
            {
                if (known.Observe(outcome.Value, reason, blockers, utcNow))
                {
                    changed.Add(known);
                }

                continue;
            }

            if (!held)
            {
                continue;
            }

            if (known is not null)
            {
                removed.Add(known);
            }

            var value = new WaitingCellValue(
                write.PeriodKey, write.TableInstanceId, outcome.Cell.RowKey, outcome.Cell.ColumnDefId, write.Origin, write.DocumentId,
                write.TableDefId, outcome.SourceEntityId, outcome.MapId);
            _ = value.Observe(outcome.Value, reason, blockers, utcNow);
            added.Add(value);
        }

        return new WaitingValuePlan(added, changed, removed);
    }

    private static (string, int) Key(string rowKey, int columnDefId) => (rowKey.ToUpperInvariant(), columnDefId);
}

/// <summary>What a waiting value is doing now: the stored blockers are compared with the present states of the sheets.</summary>
public enum WaitingValueState
{
    /// <summary>An approved month still shows the cell: a person has to return it.</summary>
    Waiting,

    /// <summary>Nothing blocks it any more: the source is about to write it.</summary>
    BeingWritten,

    /// <summary>Nothing blocks it, and yet it was not written in time.</summary>
    Stuck,
}

/// <summary>Blockers of a waiting value.</summary>
public static class WaitingBlockers
{
    /// <summary>How long the write may take after nothing blocks it: the job of the return, or the one the nightly check queues.</summary>
    public static readonly TimeSpan WriteWithin = TimeSpan.FromDays(2);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>As stored: in one order, so that the same blockers give the same text.</summary>
    /// <param name="blockers">Blockers.</param>
    public static string Json(IEnumerable<WaitingBlocker> blockers)
        => JsonSerializer.Serialize(
            blockers
                .GroupBy(b => (b.SheetDefId, b.CopyId, b.Shared))
                .OrderBy(g => g.Key.SheetDefId).ThenBy(g => g.Key.CopyId ?? 0).ThenBy(g => g.Key.Shared)
                .Select(g => new WaitingBlocker(
                    g.Key.SheetDefId, g.Key.CopyId, [.. g.SelectMany(b => b.Periods).Distinct().Order()], g.Key.Shared)),
            Options);

    /// <summary>From the stored text.</summary>
    /// <param name="json">Text.</param>
    public static IReadOnlyList<WaitingBlocker> Parse(string json)
        => JsonSerializer.Deserialize<List<WaitingBlocker>>(json, Options) ?? [];

    /// <summary>
    /// The stored text after a document has moved to another template version. A sheet that has no counterpart does not block any more; a
    /// value left without blockers is then queued, not forgotten (<see cref="WaitingSweep"/>).
    /// </summary>
    /// <param name="json">Stored text.</param>
    /// <param name="sheetOf">Sheet of the old version to that of the new one; the same id is a sheet that did not change.</param>
    public static string Translate(string json, IReadOnlyDictionary<int, int> sheetOf)
    {
        ArgumentNullException.ThrowIfNull(sheetOf);
        return Json(Parse(json).Where(b => sheetOf.ContainsKey(b.SheetDefId)).Select(b => b with { SheetDefId = sheetOf[b.SheetDefId] }));
    }

    /// <summary>Those that still block, by the rules the writes themselves use.</summary>
    /// <param name="blockers">Stored blockers.</param>
    /// <param name="statusOf">Present state of a sheet in a month; <c>null</c> — it has none.</param>
    public static IReadOnlyList<WaitingBlocker> StillBlocking(
        IEnumerable<WaitingBlocker> blockers, Func<int, long?, int, DocumentStatus?> statusOf)
    {
        ArgumentNullException.ThrowIfNull(blockers);
        ArgumentNullException.ThrowIfNull(statusOf);
        return
        [
            .. blockers
                .Select(b => b with
                {
                    Periods =
                    [
                        .. b.Periods.Where(p => statusOf(b.SheetDefId, b.CopyId, p) is { } status
                                                && (b.Shared ? DependentMonthsRule.Blocks(status) : SourceMonthRule.Keeps(status))),
                    ],
                })
                .Where(b => b.Periods.Count > 0),
        ];
    }

    /// <summary>What to tell the person.</summary>
    /// <param name="stillBlocking">Result of <see cref="StillBlocking"/>.</param>
    /// <param name="lastSeenAt">When a run last found the value waiting.</param>
    /// <param name="returnedAt">When the last of the months was returned; <c>null</c> — not known.</param>
    /// <param name="utcNow">Now.</param>
    public static WaitingValueState StateOf(
        IReadOnlyCollection<WaitingBlocker> stillBlocking, DateTime lastSeenAt, DateTime? returnedAt, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(stillBlocking);
        return stillBlocking.Count > 0
            ? WaitingValueState.Waiting
            : utcNow - (returnedAt ?? lastSeenAt) <= WriteWithin ? WaitingValueState.BeingWritten : WaitingValueState.Stuck;
    }
}
