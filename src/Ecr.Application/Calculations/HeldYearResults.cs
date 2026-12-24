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
public sealed record HeldYearResults(
    long TableInstanceId,
    int MethodologyId,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Columns,
    IReadOnlySet<string> FreeRows,
    IReadOnlyList<KeptYearResult> Kept,
    IReadOnlyList<int> Months)
{
    /// <summary>Replaces the new numbers of the held cells by the present ones.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="outputs">What the methodology worked out for the table.</param>
    /// <returns>What to write, and the held columns where a new number would be another one.</returns>
    /// <remarks>The step of a held output goes too: it would explain a number that nobody sees.</remarks>
    public (IReadOnlyList<CalculationOutput> Outputs, IReadOnlyList<HeldYearColumn> Differing) Apply(
        long documentId, IReadOnlyList<CalculationOutput> outputs)
    {
        ArgumentNullException.ThrowIfNull(outputs);

        var kept = Kept.Where(r => Holds(r.Value.OutputCode, r.RowKey)).ToList();
        var worked = new Dictionary<(string Output, string Row, long? Substance), (decimal Value, int UnitId)>();
        var written = new List<CalculationOutput>(outputs.Count + kept.Count);
        foreach (var output in outputs)
        {
            foreach (var value in output.Values.Where(v => Holds(v.OutputCode, output.SourceRowKey)))
            {
                worked[Key(value.OutputCode, output.SourceRowKey, value.SubstanceEntryId)] = (value.Value, value.UnitId);
            }

            written.Add(output with
            {
                Values = [.. output.Values.Where(v => !Holds(v.OutputCode, output.SourceRowKey))],
                Trace = [.. output.Trace.Where(s => !Holds(s.StepCode, output.SourceRowKey))],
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

        var differing = worked.Keys.Union(before.Keys)
            .Where(k => !(worked.TryGetValue(k, out var now) && before.TryGetValue(k, out var old) && now == old))
            .SelectMany(k => Columns[k.Output].Select(column => (Column: column, k.Row)))
            .Distinct()
            .GroupBy(c => c.Column, StringComparer.OrdinalIgnoreCase)
            .Select(c => new HeldYearColumn(
                TableInstanceId, MethodologyId, c.Key, c.Select(x => x.Row).Min(StringComparer.Ordinal)!, c.Count(), Months))
            .ToList();
        return (written, differing);
    }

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
public sealed record HeldYearColumn(
    long TableInstanceId, int MethodologyId, string ColumnCode, string FirstRowKey, int Rows, IReadOnlyList<int> Months)
{
    /// <summary>The months as twelve digits, January first: <c>1</c> - this month is approved.</summary>
    public string MonthDigits => string.Concat(Enumerable.Range(1, 12).Select(m => Months.Contains(m) ? '1' : '0'));
}
