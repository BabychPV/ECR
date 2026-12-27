// src/Ecr.Application/Calculations/CompositionIssues.cs
using System.Globalization;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.GasComposition;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Calculations;

/// <summary>The finding "calculated with a wrong gas composition": how it is stored with a run and how a document shows it.</summary>
public static class CompositionIssues
{
    /// <summary>The entry a run stores.</summary>
    /// <param name="read">What a table was calculated with.</param>
    public static CalculationIssueInput ToStore(CompositionRead read)
    {
        ArgumentNullException.ThrowIfNull(read);

        return new CalculationIssueInput(
            read.Row.TableInstanceId, read.Row.RowNumber,
            read.Row.RowKey.Length == 0 ? CalculationIssue.OtherCompositions : read.Row.RowKey, read.Row.MethodologyId,
            ICalculationIssueStore.CompositionSum,
            read.CaseEntryId?.ToString(CultureInfo.InvariantCulture) ?? CalculationIssue.OtherCompositions,
            read.CaseEntryId is null ? null : SumText(read.Sum), read.Count);
    }

    /// <summary>One entry for each composition of a month, however many tables read it, and one for those that are only counted.</summary>
    /// <param name="rows">Stored entries of the tables the reader sees.</param>
    /// <param name="periodKey">The month.</param>
    /// <returns><c>null</c> - none.</returns>
    public static IReadOnlyList<CompositionIssueDto>? OfMonth(IEnumerable<CalculationIssueRow> rows, int periodKey)
    {
        CompositionIssueDto[] found =
        [
            .. rows
                .GroupBy(r => EntryOf(r.StepCode))
                .OrderBy(g => g.Key is null).ThenBy(g => g.Key)
                .Select(g => g.Key is { } entry
                    // A table that was not calculated again keeps the older sum: the newest one counts.
                    ? new CompositionIssueDto(
                        periodKey, entry,
                        SumOf(g.OrderByDescending(r => r.DetectedAt).ThenBy(r => r.TableDefId).First().ErrorCode), 1)
                    // Other tables may count the same ones, so this is the least there are.
                    : new CompositionIssueDto(periodKey, CaseEntryId: null, Sum: null, g.Max(r => r.AffectedCount ?? 1))),
        ];
        return found.Length == 0 ? null : found;
    }

    /// <summary>The same with names, for a reader who may see the compositions; one command for all months, none when there is nothing to name.</summary>
    /// <param name="store">Compositions; <c>null</c> - no names.</param>
    /// <param name="profile">The reader.</param>
    /// <param name="found">Entries of all months.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<CompositionIssueDto>?> NamedAsync(
        IGasCompositionStore? store, AccessProfile profile, IReadOnlyList<CompositionIssueDto>? found, CancellationToken ct)
    {
        if (store is null || found is null || !PermissionCheck.IsGranted(profile, GasCompositionPermissions.View))
        {
            return found;
        }

        long[] entries = [.. found.Select(f => f.CaseEntryId).OfType<long>().Distinct()];
        if (entries.Length == 0)
        {
            return found;
        }

        var names = (await store.ListCaseNamesAsync(entries, ct).ConfigureAwait(false)).ToDictionary(n => n.CaseEntryId);
        return
        [
            .. found.Select(f => f.CaseEntryId is { } entry && names.TryGetValue(entry, out var name)
                ? f with { StreamName = name.Stream, CaseName = name.Case, ValidFrom = name.ValidFrom }
                : f),
        ];
    }

    private static long? EntryOf(string? stepCode)
        => long.TryParse(stepCode, NumberStyles.None, CultureInfo.InvariantCulture, out var entry) ? entry : null;

    private static decimal? SumOf(string? text)
        => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var sum) ? sum : null;

    /// <summary>The sum in the sixteen characters of its column: a sum that is nowhere near 100 needs no exact digits.</summary>
    private static string SumText(decimal sum)
        => sum.ToString(Math.Abs(sum) < 1_000_000m ? "0.######" : "G8", CultureInfo.InvariantCulture);
}
