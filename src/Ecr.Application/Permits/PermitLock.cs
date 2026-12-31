using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Permits;

/// <summary>
/// The locks of a change of a permit: the definition of the registry, then the record, then the number - the order of a save, an import and a
/// synchronisation (F404). Two changes that took them the other way round would wait for each other.
/// </summary>
internal static class PermitLock
{
    /// <summary>Takes the definition and the record to the end of the transaction.</summary>
    /// <param name="registries">Registries.</param>
    /// <param name="rows">Records.</param>
    /// <param name="header">Registry of the permits.</param>
    /// <param name="permitId">Permit.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="Errors.ConcurrencyConflictException">The registry was changed after it was read, as at a save of a record.</exception>
    public static async Task TakeAsync(IRegistryStore registries, IRegistryRowsQuery rows, RegistryDef header, long permitId, CancellationToken ct)
    {
        await DefinitionAsync(registries, header, ct).ConfigureAwait(false);
        await rows.LockEntriesAsync([permitId], ct).ConfigureAwait(false);
    }

    /// <summary>Takes the definition alone: a new permit has no record yet.</summary>
    /// <param name="registries">Registries.</param>
    /// <param name="header">Registry of the permits.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="Errors.ConcurrencyConflictException">The registry was changed after it was read, as at a save of a record.</exception>
    public static async Task DefinitionAsync(IRegistryStore registries, RegistryDef header, CancellationToken ct)
    {
        if (await registries.LockDefinitionIsStaleAsync(header.Id, header.DefinitionVersion, ct).ConfigureAwait(false))
        {
            throw SaveRegistryDefinitionHandler.DefinitionChanged(header);
        }
    }
}
