// src/Ecr.Application/Documents/Waiting/WaitingValueIssue.cs
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.Waiting;

/// <summary>State of a sheet in a period, as far as waiting values need it.</summary>
/// <param name="Status">State.</param>
/// <param name="ApprovedAt">When it was approved.</param>
/// <param name="ReopenedAt">When it was last reopened.</param>
public sealed record WaitingSheetState(DocumentStatus Status, DateTime? ApprovedAt, DateTime? ReopenedAt);

/// <summary>What one reader may see of a document.</summary>
/// <param name="CanSeeCell">Table and column in a period.</param>
/// <param name="CanSeeSheet">Sheet in a period.</param>
/// <param name="IsShared">Whether a value belongs to every period of its year; otherwise to the period of its instance.</param>
/// <param name="PeriodsOfYear">Periods of the project in the year of a period, whatever their kind.</param>
public sealed record WaitingValueSight(
    Func<int, int, int, bool> CanSeeCell,
    Func<int, int, bool> CanSeeSheet,
    Func<WaitingCellValue, bool> IsShared,
    Func<int, IReadOnlyCollection<int>> PeriodsOfYear);

/// <summary>Waiting values as issues of a document, for one reader.</summary>
/// <param name="BlockingSheetDefId">Sheet to reopen; <c>null</c> — a sheet or period the reader may not see, or nothing blocks any more.</param>
/// <param name="BlockingCopyId">Its copy.</param>
/// <param name="BlockingPeriod">Period to reopen; <c>null</c> — as above.</param>
/// <param name="State">What is happening to the values.</param>
/// <param name="Left">A person has decided to leave the approved values: not an issue, only to be found again.</param>
/// <param name="Values">The values of cells the reader may see, by period, table, row and column.</param>
public sealed record WaitingValueIssue(
    int? BlockingSheetDefId, long? BlockingCopyId, int? BlockingPeriod, WaitingValueState State, bool Left,
    IReadOnlyList<WaitingCellValue> Values)
{
    private const char PartEnd = (char)31;
    private const char ValueEnd = (char)30;

    /// <summary>
    /// What the person has seen: the cells and their values. The decision to leave the approved values is sent with it, so a value that
    /// came meanwhile is never hidden unseen.
    /// </summary>
    public string StampOf()
    {
        var text = new StringBuilder();
        foreach (var v in Values)
        {
            text.Append(CultureInfo.InvariantCulture, $"{v.PeriodKey}{PartEnd}{v.TableInstanceId}{PartEnd}{v.RowKey.ToUpperInvariant()}{PartEnd}")
                .Append(CultureInfo.InvariantCulture, $"{v.ColumnDefId}{PartEnd}{(byte)v.Origin}{PartEnd}")
                .Append(v.Value is null ? '0' : '1').Append(v.Value).Append(ValueEnd);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>Groups the values by what the person has to reopen.</summary>
    /// <param name="values">Stored values of the document.</param>
    /// <param name="stateOf">Present state of a sheet in a period.</param>
    /// <param name="sight">What the reader sees.</param>
    /// <param name="utcNow">Now.</param>
    /// <remarks>
    /// A value blocked by two periods is in both groups: both have to be reopened. A blocker the reader may not see gives a group without a
    /// name (another sheet), never a missing one: the value waits all the same.
    /// </remarks>
    public static IReadOnlyList<WaitingValueIssue> Of(
        IEnumerable<WaitingCellValue> values,
        Func<int, long?, int, WaitingSheetState?> stateOf,
        WaitingValueSight sight,
        DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(stateOf);
        ArgumentNullException.ThrowIfNull(sight);

        var groups = new Dictionary<(int? Sheet, long? Copy, int? Period, WaitingValueState State, bool Left), List<WaitingCellValue>>();
        foreach (var value in values)
        {
            // A value without a month belongs to every period of the year, so whoever sees one of them sees it, not only the period where
            // the cell is stored; a value of a period belongs to that period alone.
            IReadOnlyCollection<int> periods = sight.IsShared(value) ? sight.PeriodsOfYear(value.PeriodKey) : [value.PeriodKey];
            if (!periods.Any(p => sight.CanSeeCell(value.TableDefId, value.ColumnDefId, p)))
            {
                continue;
            }

            var all = WaitingBlockers.Parse(value.BlockersJson);
            var still = WaitingBlockers.StillBlocking(all, (sheet, copy, period) => stateOf(sheet, copy, period)?.Status);
            var reopenedAt = all
                .SelectMany(b => b.Periods.Select(p => stateOf(b.SheetDefId, b.CopyId, p)?.ReopenedAt))
                .Max();
            var state = WaitingBlockers.StateOf(still, value.LastSeenAt, reopenedAt, utcNow);

            // The decision holds while every period that blocks the value was approved before it: a period reopened and approved again was
            // approved with the new value in sight, and the question is open once more.
            var left = state == WaitingValueState.Waiting && value.LeftAt is { } at && !(LatestApproval(still, stateOf) > at);

            var keys = new HashSet<(int?, long?, int?)>();
            foreach (var blocker in still)
            {
                foreach (var period in blocker.Periods)
                {
                    keys.Add(sight.CanSeeSheet(blocker.SheetDefId, period) ? (blocker.SheetDefId, blocker.CopyId, period) : (null, null, null));
                }
            }

            if (keys.Count == 0)
            {
                keys.Add((null, null, null));
            }

            foreach (var (sheet, copy, period) in keys)
            {
                var key = (sheet, copy, period, state, left);
                if (!groups.TryGetValue(key, out var list))
                {
                    groups[key] = list = [];
                }

                list.Add(value);
            }
        }

        return
        [
            .. groups
                .OrderBy(g => g.Key.Left).ThenBy(g => g.Key.State).ThenBy(g => g.Key.Period ?? int.MaxValue)
                .ThenBy(g => g.Key.Sheet ?? int.MaxValue).ThenBy(g => g.Key.Copy ?? 0)
                .Select(g => new WaitingValueIssue(
                    g.Key.Sheet, g.Key.Copy, g.Key.Period, g.Key.State, g.Key.Left,
                    [
                        .. g.Value.OrderBy(v => v.PeriodKey).ThenBy(v => v.TableDefId).ThenBy(v => v.TableInstanceId)
                            .ThenBy(v => v.RowKey, StringComparer.Ordinal).ThenBy(v => v.ColumnDefId).ThenBy(v => v.Origin),
                    ])),
        ];
    }

    /// <summary>When the last of the periods that hold the values back was approved.</summary>
    /// <param name="stateOf">Present state of a sheet in a period.</param>
    public DateTime? LatestApproval(Func<int, long?, int, WaitingSheetState?> stateOf)
        => Values
            .Select(v => LatestApproval(
                WaitingBlockers.StillBlocking(WaitingBlockers.Parse(v.BlockersJson), (s, c, p) => stateOf(s, c, p)?.Status), stateOf))
            .Max();

    private static DateTime? LatestApproval(IReadOnlyList<WaitingBlocker> still, Func<int, long?, int, WaitingSheetState?> stateOf)
        => still.SelectMany(b => b.Periods.Select(p => stateOf(b.SheetDefId, b.CopyId, p)?.ApprovedAt)).Max();
}
