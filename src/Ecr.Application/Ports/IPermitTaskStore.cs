// src/Ecr.Application/Ports/IPermitTaskStore.cs
namespace Ecr.Application.Ports;

/// <summary>F295: the permits that documents still need and nothing follows, for "My tasks".</summary>
public interface IPermitTaskStore
{
    /// <summary>
    /// Active permits of <paramref name="registryDefIds"/> that have ended or end by <paramref name="lastEnd"/>, are used by documents of
    /// <paramref name="projectIds"/> and have no replacement; the earliest end first. One command for any number of permits.
    /// </summary>
    /// <remarks>
    /// Used: the last permit of a header field or of a live row in a document whose project is not archived and has an open period that the
    /// end of the permit concerns. Replacement: an active permit of the same type and number that lasts longer (what "Renew" makes, once
    /// activated), or another permit that follows this one in the same place of the document.
    /// </remarks>
    /// <param name="registryDefIds">Header registries of the permit types.</param>
    /// <param name="projectIds">Projects whose documents the reader sees.</param>
    /// <param name="today">The day the end is compared with.</param>
    /// <param name="lastEnd">The latest end that is asked for.</param>
    /// <param name="take">How many rows at most.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<PermitTaskRow>> ListAsync(
        IReadOnlyCollection<int> registryDefIds, IReadOnlyCollection<int> projectIds, DateOnly today, DateOnly lastEnd, int take, CancellationToken ct);
}

/// <summary>A permit to replace.</summary>
/// <param name="Id">The record of the permit.</param>
/// <param name="RegistryDefId">The header registry of its type.</param>
/// <param name="Number">Permit number.</param>
/// <param name="EndsOn">The first day it is not in force.</param>
public sealed record PermitTaskRow(long Id, int RegistryDefId, string Number, DateOnly EndsOn);
