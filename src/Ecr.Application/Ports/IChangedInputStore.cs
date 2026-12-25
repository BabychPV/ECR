// src/Ecr.Application/Ports/IChangedInputStore.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>The last change of the inputs of one sheet.</summary>
/// <param name="SheetDefId">Sheet the value lies in.</param>
/// <param name="PeriodKey">Month the value is kept under; <c>null</c> - a value of another month whose edit was not found.</param>
/// <param name="ChangedAt">When, UTC.</param>
/// <param name="ByUserId">Who; <c>null</c> - the system.</param>
/// <param name="ByName">The name of that person; <c>null</c> - the system, or a person who is no longer there.</param>
/// <param name="Cause">Origin of the entry of the journal.</param>
public sealed record ChangedInput(int SheetDefId, int? PeriodKey, DateTime ChangedAt, int? ByUserId, string? ByName, string Cause);

/// <summary>A registry changed after a calculation that uses it.</summary>
/// <param name="Code">Code.</param>
/// <param name="Name">Name.</param>
/// <param name="ChangedAt">Last change, UTC.</param>
public sealed record ChangedRegistry(string Code, LocalizedText Name, DateTime ChangedAt);

/// <summary>Which sheets and registries were changed after a calculation.</summary>
public interface IChangedInputStore
{
    /// <summary>
    /// The last change per sheet and month, newest first: values, rows and marks "out of date", without what a calculation writes itself. A
    /// change of another month is named only when the methodologies read the column; when no such change is found, it has no month and no
    /// person.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month of the numbers.</param>
    /// <param name="since">Start of the calculation the numbers come from.</param>
    /// <param name="tableDefIds">Tables the numbers depend on; <c>null</c> - all of the document.</param>
    /// <param name="methodologyIds">Methodologies the numbers come from.</param>
    /// <param name="snapshot">Structure of the document in the month.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ChangedInput>> LastBySheetAsync(
        long documentId, int periodKey, DateTime since, IReadOnlyCollection<int>? tableDefIds, IReadOnlyCollection<int> methodologyIds,
        TemplateVersionSnapshot snapshot, CancellationToken ct);

    /// <summary>The registries changed after the calculation of the month that uses them, by code; as the panel of the results counts them.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month of the numbers.</param>
    /// <param name="methodologyIds">Methodologies the numbers come from.</param>
    /// <param name="resultTableDefIds">Tables they write these numbers to.</param>
    /// <param name="formulaTableDefIds">Tables whose formulas the numbers depend on.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ChangedRegistry>> RegistriesAsync(
        long documentId, int periodKey, IReadOnlyCollection<int> methodologyIds, IReadOnlyCollection<int> resultTableDefIds,
        IReadOnlyCollection<int> formulaTableDefIds, CancellationToken ct);

    /// <summary>Those of the named registries that the named template formulas read, by code; one command.</summary>
    /// <param name="codes">Registries known to have changed.</param>
    /// <param name="formulaDefIds">Formulas.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ChangedRegistry>> RegistriesOfFormulasAsync(
        IReadOnlyCollection<string> codes, IReadOnlyCollection<int> formulaDefIds, CancellationToken ct);
}
