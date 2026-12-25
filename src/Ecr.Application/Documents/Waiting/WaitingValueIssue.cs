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
/// <param name="ApprovedOf">What stands in the cell now, as stored text (<see cref="WaitingValueText"/>).</param>
/// <param name="CanSeePeriod">The document in a period.</param>
public sealed record WaitingValueSight(
    Func<int, int, int, bool> CanSeeCell,
    Func<int, int, bool> CanSeeSheet,
    Func<WaitingCellValue, bool> IsShared,
    Func<int, IReadOnlyCollection<int>> PeriodsOfYear,
    Func<WaitingCellValue, string?> ApprovedOf,
    Func<int, bool> CanSeePeriod);

/// <summary>A sheet, or its copy, approved for a period.</summary>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="CopyId">Its copy; <c>null</c> — the original.</param>
/// <param name="PeriodKey">Period.</param>
public readonly record struct WaitingBlockingPeriod(int SheetDefId, long? CopyId, int PeriodKey);

/// <summary>Waiting values as issues of a document, for one reader: one issue for the values that the same approved periods hold back.</summary>
/// <param name="Blocking">
/// All periods that hold the values back and that the reader may see: the values are written when all of them are reopened. Empty — none,
/// or only ones the reader may not see.
/// </param>
/// <param name="Held">The same with those the reader may not see; never shown.</param>
/// <param name="State">What is happening to the values.</param>
/// <param name="Left">A person has decided to leave the approved values: not an issue, only to be found again.</param>
/// <param name="Values">The values of cells the reader may see, by period, table, row and column.</param>
/// <param name="Stamp">
/// What the person sees: <c>source.approved</c>, the cells with the values of the source, and the cells with what is approved and when. The
/// decision is sent with it, so nothing that came meanwhile is hidden unseen.
/// </param>
/// <param name="Hidden">How many values of the same kind stand in tables and columns the reader may not see, in periods the reader sees.</param>
public sealed record WaitingValueIssue(
    IReadOnlyList<WaitingBlockingPeriod> Blocking, IReadOnlyCollection<WaitingBlockingPeriod> Held, WaitingValueState State, bool Left,
    IReadOnlyList<WaitingCellValue> Values, string Stamp, int Hidden)
{
    private const char PartEnd = (char)31;
    private const char ValueEnd = (char)30;

    /// <summary>Something the reader may not see holds the values back too.</summary>
    public bool OtherSheet => Held.Count > Blocking.Count;

    /// <summary>Groups the values by what the person has to reopen.</summary>
    /// <param name="values">Stored values of the document.</param>
    /// <param name="stateOf">Present state of a sheet in a period.</param>
    /// <param name="sight">What the reader sees.</param>
    /// <param name="utcNow">Now.</param>
    public static IReadOnlyList<WaitingValueIssue> Of(
        IEnumerable<WaitingCellValue> values,
        Func<int, long?, int, WaitingSheetState?> stateOf,
        WaitingValueSight sight,
        DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(stateOf);
        ArgumentNullException.ThrowIfNull(sight);

        var known = new Dictionary<string, Blockers>(StringComparer.Ordinal);
        var hidden = new Dictionary<(string Blocking, WaitingValueState State, bool Left), int>();
        var groups = new Dictionary<(string Blocking, WaitingValueState State, bool Left), (Blockers Of, HashSet<WaitingBlockingPeriod> Held, List<WaitingCellValue> Values)>();
        foreach (var value in values)
        {
            // A value without a month belongs to every period of the year, so whoever sees one of them sees it, not only the period where
            // the cell is stored; a value of a period belongs to that period alone.
            IReadOnlyCollection<int> periods = sight.IsShared(value) ? sight.PeriodsOfYear(value.PeriodKey) : [value.PeriodKey];
            var seen = periods.Any(p => sight.CanSeeCell(value.TableDefId, value.ColumnDefId, p));
            if (!seen && !periods.Any(sight.CanSeePeriod))
            {
                continue;
            }

            // Many values have the same blockers, written as the same text: it is read once.
            if (!known.TryGetValue(value.BlockersJson, out var blockers))
            {
                known[value.BlockersJson] = blockers = Blockers.Read(value.BlockersJson, stateOf, sight);
            }

            var state = WaitingBlockers.StateOf(blockers.Still, value.LastSeenAt, blockers.ReopenedAt, utcNow);

            // The answer holds for this value of the source (another one clears it, see the store) and for the approved value it was given
            // about. A period approved later with the same two values asks nothing new.
            var left = state == WaitingValueState.Waiting && value.LeftAt is not null
                       && string.Equals(value.LeftApproved, sight.ApprovedOf(value), StringComparison.Ordinal);
            var key = (blockers.Key, state, left);
            if (!seen)
            {
                hidden[key] = hidden.GetValueOrDefault(key) + 1;
                continue;
            }

            if (!groups.TryGetValue(key, out var group))
            {
                groups[key] = group = (blockers, [], []);
            }

            group.Held.UnionWith(blockers.Held);
            group.Values.Add(value);
        }

        return
        [
            .. groups
                .OrderBy(g => g.Key.Left).ThenBy(g => g.Key.State).ThenBy(g => g.Value.Of.First).ThenBy(g => g.Key.Blocking, StringComparer.Ordinal)
                .Select(g =>
                {
                    List<WaitingCellValue> sorted =
                    [
                        .. g.Value.Values.OrderBy(v => v.PeriodKey).ThenBy(v => v.TableDefId).ThenBy(v => v.TableInstanceId)
                            .ThenBy(v => v.RowKey, StringComparer.Ordinal).ThenBy(v => v.ColumnDefId).ThenBy(v => v.Origin),
                    ];
                    var approvedAt = g.Value.Held.Max(h => stateOf(h.SheetDefId, h.CopyId, h.PeriodKey)?.ApprovedAt);
                    var stamp = string.Create(
                        CultureInfo.InvariantCulture,
                        $"{Hash(sorted, v => v.Value, null)}.{Hash(sorted, sight.ApprovedOf, approvedAt)}");
                    return new WaitingValueIssue(g.Value.Of.Visible, g.Value.Held, g.Key.State, g.Key.Left, sorted, stamp, hidden.GetValueOrDefault(g.Key));
                }),
        ];
    }

    private static string Hash(IEnumerable<WaitingCellValue> values, Func<WaitingCellValue, string?> textOf, DateTime? at)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{at?.Ticks}{ValueEnd}");
        foreach (var v in values)
        {
            var shown = textOf(v);
            text.Append(CultureInfo.InvariantCulture, $"{v.PeriodKey}{PartEnd}{v.TableInstanceId}{PartEnd}{v.RowKey.ToUpperInvariant()}{PartEnd}")
                .Append(CultureInfo.InvariantCulture, $"{v.ColumnDefId}{PartEnd}{(byte)v.Origin}{PartEnd}")
                .Append(shown is null ? '0' : '1').Append(shown).Append(ValueEnd);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }

    /// <summary>One stored text of blockers, read for one reader.</summary>
    private sealed record Blockers(
        IReadOnlyList<WaitingBlocker> Still, IReadOnlyList<WaitingBlockingPeriod> Held, IReadOnlyList<WaitingBlockingPeriod> Visible,
        DateTime? ReopenedAt, string Key)
    {
        public int First => Visible.Count == 0 ? int.MaxValue : Visible.Min(v => v.PeriodKey);

        public static Blockers Read(string json, Func<int, long?, int, WaitingSheetState?> stateOf, WaitingValueSight sight)
        {
            var all = WaitingBlockers.Parse(json);
            var still = WaitingBlockers.StillBlocking(all, (sheet, copy, period) => stateOf(sheet, copy, period)?.Status);
            List<WaitingBlockingPeriod> held =
            [
                .. still.SelectMany(b => b.Periods.Select(p => new WaitingBlockingPeriod(b.SheetDefId, b.CopyId, p))).Distinct()
                    .OrderBy(h => h.PeriodKey).ThenBy(h => h.SheetDefId).ThenBy(h => h.CopyId ?? 0),
            ];
            List<WaitingBlockingPeriod> visible = [.. held.Where(h => sight.CanSeeSheet(h.SheetDefId, h.PeriodKey))];
            var reopenedAt = all.SelectMany(b => b.Periods.Select(p => stateOf(b.SheetDefId, b.CopyId, p)?.ReopenedAt)).Max();
            var key = string.Join(
                ';', visible.Select(v => string.Create(CultureInfo.InvariantCulture, $"{v.SheetDefId}/{v.CopyId}/{v.PeriodKey}")))
                + (held.Count > visible.Count ? "+" : string.Empty);
            return new Blockers(still, held, visible, reopenedAt, key);
        }
    }
}
