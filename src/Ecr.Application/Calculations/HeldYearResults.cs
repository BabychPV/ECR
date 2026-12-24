// src/Ecr.Application/Calculations/HeldYearResults.cs
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations;

/// <summary>
/// fx-year-result-approved-month: results of one methodology in one table that belong to the whole year and are shown in an approved
/// month. A run writes the number it had before again, whatever it worked out, so every later reader of the run gets the number shown.
/// </summary>
/// <param name="TableInstanceId">Table instance of the first month of the year.</param>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="Outputs">Codes of the outputs that are bound to columns of the whole year; the comparer ignores case.</param>
/// <param name="FreeRows">Rows that no approved month shows: they get the new number.</param>
/// <param name="Kept">The present numbers; a cell without one stays empty.</param>
public sealed record HeldYearResults(
    long TableInstanceId,
    int MethodologyId,
    IReadOnlySet<string> Outputs,
    IReadOnlySet<string> FreeRows,
    IReadOnlyList<KeptYearResult> Kept)
{
    /// <summary>Replaces the new numbers of the held cells by the present ones.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="outputs">What the methodology worked out for the table.</param>
    /// <returns>What to write, and the held cells whose new number would be another one.</returns>
    /// <remarks>The step of a held output goes too: it would explain a number that nobody sees.</remarks>
    public (IReadOnlyList<CalculationOutput> Outputs, IReadOnlyList<HeldYearResult> Differing) Apply(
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
            .Select(k => new HeldYearResult(TableInstanceId, MethodologyId, k.Output, k.Row))
            .Distinct()
            .ToList();
        return (written, differing);
    }

    private bool Holds(string output, string? rowKey)
        => Outputs.Contains(output) && !FreeRows.Contains(rowKey ?? string.Empty);

    private static (string Output, string Row, long? Substance) Key(string output, string? rowKey, long? substance)
        => (output.ToUpperInvariant(), rowKey ?? string.Empty, substance);
}

/// <summary>A number of the year as it is shown now, with the version that worked it out.</summary>
/// <param name="RowKey">Row; <c>null</c> - of the table.</param>
/// <param name="Value">Number.</param>
public sealed record KeptYearResult(string? RowKey, CalculationOutputValue Value);

/// <summary>A held cell whose number would be another one if it were written today.</summary>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="Output">Output code in upper case.</param>
/// <param name="RowKey">Row.</param>
public sealed record HeldYearResult(long TableInstanceId, int MethodologyId, string Output, string RowKey);
