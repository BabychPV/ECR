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
/// <param name="Removed">They no longer wait.</param>
public sealed record WaitingValuePlan(
    IReadOnlyList<WaitingCellValue> Added, IReadOnlyList<WaitingCellValue> Changed, IReadOnlyList<WaitingCellValue> Removed)
{
    /// <summary>Compares what is stored with what the run found.</summary>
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
        var waiting = new HashSet<(string, int)>();
        foreach (var cell in write.Waiting)
        {
            var key = Key(cell.Cell.RowKey, cell.Cell.ColumnDefId);
            if (!waiting.Add(key))
            {
                throw new ArgumentException($"The cell {cell.Cell.RowKey}:{cell.Cell.ColumnDefId} waits twice in one run.", nameof(write));
            }

            if (cell.Blockers.Count == 0)
            {
                throw new ArgumentException($"The cell {cell.Cell.RowKey}:{cell.Cell.ColumnDefId} waits for nothing.", nameof(write));
            }

            var blockers = WaitingBlockers.Json(cell.Blockers);
            if (byCell.TryGetValue(key, out var known) && known.SourceEntityId == cell.SourceEntityId && known.MapId == cell.MapId)
            {
                if (known.Observe(cell.Value, blockers, utcNow))
                {
                    changed.Add(known);
                }

                continue;
            }

            var value = new WaitingCellValue(
                write.PeriodKey, write.TableInstanceId, cell.Cell.RowKey, cell.Cell.ColumnDefId, write.Origin, write.DocumentId, write.TableDefId,
                cell.SourceEntityId, cell.MapId);
            _ = value.Observe(cell.Value, blockers, utcNow);
            added.Add(value);
        }

        var checkedCells = write.Checked.Select(c => Key(c.RowKey, c.ColumnDefId)).ToHashSet();
        var replaced = added.Select(a => Key(a.RowKey, a.ColumnDefId)).ToHashSet();
        return new WaitingValuePlan(
            added, changed,
            [.. byCell.Where(s => replaced.Contains(s.Key) || (checkedCells.Contains(s.Key) && !waiting.Contains(s.Key))).Select(s => s.Value)]);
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
    /// <summary>How long the source may take after the month is returned.</summary>
    public static readonly TimeSpan WriteWithin = TimeSpan.FromDays(1);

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
