// src/Ecr.Application/Calculations/Subjects/CalcSubjectCompositions.cs
using System.Text.Json;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations.Subjects;

/// <summary>
/// The finding "calculated with a wrong gas composition" of a calculation without a document: how it is stored in the summary of its run and
/// how the list of months shows it.
/// </summary>
public static class CalcSubjectCompositions
{
    /// <summary>What a run stores: the first ones by their entry, and one entry for the number of the others.</summary>
    /// <param name="found">Every wrong composition of the run, each once.</param>
    /// <returns><c>null</c> - none.</returns>
    public static IReadOnlyList<CalcSubjectComposition>? ToStore(IReadOnlyList<CalcSubjectComposition> found)
    {
        ArgumentNullException.ThrowIfNull(found);
        if (found.Count == 0)
        {
            return null;
        }

        var stored = found.OrderBy(c => c.CaseEntryId).Take(CompositionRead.MaxNamedPerTable).ToList();
        if (found.Count > stored.Count)
        {
            stored.Add(new CalcSubjectComposition(CaseEntryId: null, Sum: null, found.Count - stored.Count));
        }

        return stored;
    }

    /// <summary>Reads what <see cref="ToStore"/> gave.</summary>
    /// <param name="json">The stored list; <c>null</c> - the run has none.</param>
    /// <returns>Empty also for a text that is not such a list.</returns>
    public static IReadOnlyList<CalcSubjectComposition> Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<CalcSubjectComposition>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The entries of all months, without names.</summary>
    /// <param name="runs">The runs that speak for the months.</param>
    /// <returns><c>null</c> - none.</returns>
    public static IReadOnlyList<CompositionIssueDto>? OfMonths(IEnumerable<CalcSubjectAttemptInfo> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);

        CompositionIssueDto[] found =
        [
            .. runs.SelectMany(r => r.Compositions.Select(c => new CompositionIssueDto(r.PeriodKey, c.CaseEntryId, c.Sum, c.Count))),
        ];
        return found.Length == 0 ? null : found;
    }
}
