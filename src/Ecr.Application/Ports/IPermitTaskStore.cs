// src/Ecr.Application/Ports/IPermitTaskStore.cs
namespace Ecr.Application.Ports;

/// <summary>F295: the permits that documents still need and nothing follows, for "My tasks".</summary>
public interface IPermitTaskStore
{
    /// <summary>
    /// The places of documents that need a permit of <paramref name="registryDefIds"/> which has ended or ends by <paramref name="lastEnd"/> and
    /// has no replacement; the earliest end first. One command for any number of permits.
    /// </summary>
    /// <remarks>
    /// Needed: the permit is the last word of a header field or of a live row in a document of <paramref name="projectIds"/>, whose project is not
    /// archived and has an open period that the end of the permit concerns. Replacement: an active permit of the same type and number that lasts
    /// longer than <paramref name="lastEnd"/> (what "Renew" makes, once activated), or another permit that follows this one in the same place.
    /// <para>What the reader may not see below the project is NOT left out here: the caller asks it by the places.</para>
    /// </remarks>
    /// <param name="registryDefIds">Header registries of the permit types.</param>
    /// <param name="projectIds">Projects whose documents the reader sees.</param>
    /// <param name="today">The day the end is compared with.</param>
    /// <param name="lastEnd">The latest end that is asked for.</param>
    /// <param name="eachDocument">
    /// Every document apart; <c>false</c> - one stands for all of the same project, template and owner, whose limits are the same.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<PermitTaskPlace>> ListAsync(
        IReadOnlyCollection<int> registryDefIds, IReadOnlyCollection<int> projectIds, DateOnly today, DateOnly lastEnd, bool eachDocument, CancellationToken ct);
}

/// <summary>A place that needs a permit replaced.</summary>
/// <param name="PermitId">The record of the permit.</param>
/// <param name="RegistryDefId">The header registry of its type.</param>
/// <param name="Number">Permit number.</param>
/// <param name="EndsOn">The first day it is not in force.</param>
/// <param name="ProjectId">Project of the document.</param>
/// <param name="DocumentId">Document, for all that have the same limits.</param>
/// <param name="PeriodKey">Period of the cell; <c>null</c> - a header field.</param>
/// <param name="TableCode">Table of the cell; <c>null</c> - a header field.</param>
/// <param name="ColumnCode">Column of the cell; <c>null</c> - a header field.</param>
public sealed record PermitTaskPlace(
    long PermitId, int RegistryDefId, string Number, DateOnly EndsOn, int ProjectId, long DocumentId, int? PeriodKey, string? TableCode, string? ColumnCode);
