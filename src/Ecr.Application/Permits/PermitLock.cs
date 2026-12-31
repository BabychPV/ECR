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

    /// <summary>
    /// The same with the tables of the permit, for a change that writes into them too (F418). All definitions in the order of their numbers, whoever
    /// takes several of them: a renewal, a deletion, an import of the limits and a publication of the type then wait in one line.
    /// </summary>
    /// <param name="registries">Registries.</param>
    /// <param name="rows">Records.</param>
    /// <param name="view">Type with its tables.</param>
    /// <param name="permitId">Permit.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="Errors.ConcurrencyConflictException">A registry was changed after it was read.</exception>
    public static async Task TakeWithTablesAsync(IRegistryStore registries, IRegistryRowsQuery rows, PermitTypeView view, long permitId, CancellationToken ct)
    {
        await DefinitionsAsync(registries, [view.Header, .. view.Tables.Select(t => t.Def)], ct).ConfigureAwait(false);
        await rows.LockEntriesAsync([permitId], ct).ConfigureAwait(false);
    }

    /// <summary>Takes several definitions in the order of their numbers.</summary>
    /// <param name="registries">Registries.</param>
    /// <param name="definitions">Definitions.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="Errors.ConcurrencyConflictException">A registry was changed after it was read.</exception>
    public static async Task DefinitionsAsync(IRegistryStore registries, IEnumerable<RegistryDef> definitions, CancellationToken ct)
    {
        foreach (var definition in definitions.DistinctBy(d => d.Id).OrderBy(d => d.Id))
        {
            await DefinitionAsync(registries, definition, ct).ConfigureAwait(false);
        }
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
