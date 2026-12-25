// src/Ecr.Application/Ports/IChangedInputStore.cs
namespace Ecr.Application.Ports;

/// <summary>The last change of the inputs of one sheet.</summary>
/// <param name="SheetDefId">Sheet the value lies in.</param>
/// <param name="PeriodKey">Month the value is kept under; <c>null</c> - a value of another month whose edit was not found.</param>
/// <param name="ChangedAt">When, UTC.</param>
/// <param name="ByUserId">Who; <c>null</c> - the system.</param>
/// <param name="ByName">The name of that person; <c>null</c> - the system, or a person who is no longer there.</param>
/// <param name="Cause">Origin of the entry of the journal.</param>
public sealed record ChangedInput(int SheetDefId, int? PeriodKey, DateTime ChangedAt, int? ByUserId, string? ByName, string Cause);

/// <summary>Which sheets were changed after a calculation, by the journal.</summary>
public interface IChangedInputStore
{
    /// <summary>The last change per sheet, newest first: values, rows and marks "out of date", without what a calculation writes itself.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month of the numbers.</param>
    /// <param name="since">Start of the calculation the numbers come from.</param>
    /// <param name="tableDefIds">Tables the numbers depend on; <c>null</c> - all of the document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ChangedInput>> LastBySheetAsync(
        long documentId, int periodKey, DateTime since, IReadOnlyCollection<int>? tableDefIds, CancellationToken ct);
}
