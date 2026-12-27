// src/Ecr.Application/Calculations/HeldYearResults.cs
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations;

/// <summary>
/// fx-year-result-approved-month: results of one methodology in one table that belong to the whole year and are shown in an approved
/// month. A run writes the number it had before again, whatever it worked out, so every later reader of the run gets the number shown.
/// </summary>
/// <param name="TableInstanceId">Table instance of the first month of the year.</param>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="Columns">Outputs that are bound to columns of the whole year, with these columns; the comparer of the outputs ignores case.</param>
/// <param name="FreeRows">Rows that no approved month shows: they get the new number.</param>
/// <param name="Kept">The present numbers; a cell without one stays empty.</param>
/// <param name="Months">Numbers (1..12) of the approved months that hold the results.</param>
/// <param name="ChangedColumns">
/// Columns that are not bound any more as they were when the month was approved: the number that stays comes from the methodology of that
/// time, the one of the present binding waits.
/// </param>
/// <param name="Waiting">Outputs whose number an approved month does not let into these columns: the binding is newer than the approval.</param>
/// <param name="Unused">
/// Of the outputs above those that no other column of the table shows. They are written only where they are held: a row added after the
/// approval has no number in a changed column until the last approved month is returned, and that calculation is seen as the change.
/// </param>
/// <param name="Told">Whether the run tells about differing numbers; not for a sheet it leaves alone, whose entries stay as they are.</param>
public sealed record HeldYearResults(
    long TableInstanceId,
    int MethodologyId,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Columns,
    IReadOnlySet<string> FreeRows,
    IReadOnlyList<KeptYearResult> Kept,
    IReadOnlyList<int> Months,
    IReadOnlySet<string>? ChangedColumns = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? Waiting = null,
    IReadOnlySet<string>? Unused = null,
    bool Told = true)
{
    /// <summary>Replaces the new numbers of the held cells by the present ones.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="outputs">What the methodology worked out for the table.</param>
    /// <returns>What to write, and the held columns where a new number would be another one.</returns>
    /// <remarks>
    /// The step of a held output goes too: it would explain a number that nobody sees. The step of the number that stays is taken over from
    /// the present run when the new one replaces it.
    /// </remarks>
    public (IReadOnlyList<CalculationOutput> Outputs, IReadOnlyList<HeldYearColumn> Differing) Apply(
        long documentId, IReadOnlyList<CalculationOutput> outputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);

        var kept = Kept.Where(r => Holds(r.Value.OutputCode, r.RowKey)).ToList();
        var worked = new Dictionary<(string Output, string Row, long? Substance), (decimal Value, int UnitId)>();
        var written = new List<CalculationOutput>(outputs.Count + kept.Count);
        foreach (var output in outputs)
        {
            foreach (var value in output.Values.Where(v => Waits(v.OutputCode) || Holds(v.OutputCode, output.SourceRowKey)))
            {
                worked[Key(value.OutputCode, output.SourceRowKey, value.SubstanceEntryId)] = (value.Value, value.UnitId);
            }

            written.Add(output with
            {
                Values = [.. output.Values.Where(v => Writes(v.OutputCode, output.SourceRowKey))],
                Trace = [.. output.Trace.Where(s => Writes(s.StepCode, output.SourceRowKey))],
            });
        }

        written.AddRange(kept
            .GroupBy(r => r.RowKey, StringComparer.Ordinal)
            .Select(row => new CalculationOutput(
                documentId, row.Key, [.. row.Select(r => r.Value)], [], Inputs: null, TableInstanceId)));

        var before = new Dictionary<(string Output, string Row, long? Substance), (decimal Value, int UnitId)>();
        foreach (var row in kept)
        {
            before[Key(row.Value.OutputCode, row.RowKey, row.Value.SubstanceEntryId)] = (row.Value.Value, row.Value.UnitId);
        }

        if (!Told)
        {
            return (written, []);
        }

        // Behind a changed binding another number waits even when today's happens to be the same.
        var held = worked.Keys.Union(before.Keys)
            .Where(k => Holds(k.Output, k.Row))
            .SelectMany(k => Columns[k.Output].Select(column => (Column: column, k.Row, Same: worked.TryGetValue(k, out var now)
                                                                                         && before.TryGetValue(k, out var old) && AreSame(now, old))))
            .Where(c => !c.Same || IsChanged(c.Column))
            .Select(c => (c.Column, c.Row, Gave: true));
        var waiting = worked.Keys
            .Where(k => Waits(k.Output))
            .SelectMany(k => Waiting![k.Output].Select(column => (Column: column, k.Row, Gave: false)));
        var differing = held.Concat(waiting)
            .Distinct()
            .GroupBy(c => (Column: c.Column.ToUpperInvariant(), c.Gave))
            .Select(c => new HeldYearColumn(
                TableInstanceId, MethodologyId, c.First().Column, c.Select(x => x.Row).Min(StringComparer.Ordinal)!, c.Count(), Months,
                IsChanged(c.Key.Column), c.Key.Gave))
            .ToList();
        return (written, differing);
    }

    /// <summary>A number in another unit is another one on the page, which shows the unit of the column; a zero is the same in all.</summary>
    private static bool AreSame((decimal Value, int UnitId) now, (decimal Value, int UnitId) old)
        => now == old || (now.Value == 0m && old.Value == 0m);

    private bool IsChanged(string column) => ChangedColumns?.Contains(column) == true;

    private bool Waits(string output) => Waiting?.ContainsKey(output) == true;

    private bool Writes(string output, string? rowKey) => !Holds(output, rowKey) && Unused?.Contains(output) != true;

    private bool Holds(string output, string? rowKey)
        => Columns.ContainsKey(output) && !FreeRows.Contains(rowKey ?? string.Empty);

    private static (string Output, string Row, long? Substance) Key(string output, string? rowKey, long? substance)
        => (output.ToUpperInvariant(), rowKey ?? string.Empty, substance);
}

/// <summary>A number of the year as it is shown now, with the version that worked it out.</summary>
/// <param name="RowKey">Row; <c>null</c> - of the table.</param>
/// <param name="Value">Number.</param>
public sealed record KeptYearResult(string? RowKey, CalculationOutputValue Value);

/// <summary>A held column where a number would be another one if it were written today.</summary>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="ColumnCode">Column.</param>
/// <param name="FirstRowKey">The first such row; empty - the number belongs to no row.</param>
/// <param name="Rows">How many rows would get another number.</param>
/// <param name="Months">Numbers (1..12) of the approved months that hold it.</param>
/// <param name="BindingChanged">The column is bound differently now: the number that stays comes from an earlier methodology.</param>
/// <param name="GaveNumber">This methodology gave the number that stays.</param>
public sealed record HeldYearColumn(
    long TableInstanceId, int MethodologyId, string ColumnCode, string FirstRowKey, int Rows, IReadOnlyList<int> Months,
    bool BindingChanged = false, bool GaveNumber = true)
{
    /// <summary>How many digits of <see cref="MonthDigits"/> are months; what follows is no month.</summary>
    public const int MonthCount = 12;

    /// <summary>Follows the months when the number comes from an earlier methodology (<see cref="BindingChanged"/>).</summary>
    public const char BindingChangedMark = 'M';

    /// <summary>The months as twelve digits, January first: <c>1</c> - this month is approved; then the mark of a changed binding.</summary>
    public string MonthDigits
        => string.Concat(Enumerable.Range(1, MonthCount).Select(m => Months.Contains(m) ? '1' : '0'))
           + (BindingChanged ? BindingChangedMark.ToString() : string.Empty);

    /// <summary>
    /// One entry per column: after a change of the binding both methodologies have something to say about it, the one whose number stays
    /// and the one whose number waits.
    /// </summary>
    /// <param name="columns">Columns of all methodologies of the run.</param>
    public static IEnumerable<HeldYearColumn> PerColumn(IEnumerable<HeldYearColumn> columns)
        => columns
            .GroupBy(c => (c.TableInstanceId, Code: c.ColumnCode.ToUpperInvariant()))
            .Select(g => g.OrderByDescending(c => c.GaveNumber).ThenBy(c => c.MethodologyId).First() with
            {
                FirstRowKey = g.Select(c => c.FirstRowKey).Min(StringComparer.Ordinal)!,
                Rows = g.Max(c => c.Rows),
                BindingChanged = g.Any(c => c.BindingChanged),
            });
}
