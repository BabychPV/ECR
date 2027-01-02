// src/Ecr.Application/Registries/RegistryEntryVersionCheck.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;

namespace Ecr.Application.Registries;

/// <summary>
/// D01: a save of one record that other people may have saved since it was opened. Only what this person changed is written; it is
/// refused only when somebody else changed the same fields.
/// </summary>
public static class RegistryEntryVersionCheck
{
    /// <summary>
    /// Inside the transaction: the record is still the one that was compared before it. Like the batch of the grid: the definition is
    /// locked first, then the record, and the version is read after that, so a save of another person is either seen here or waits.
    /// </summary>
    /// <param name="rows">Reader of versions.</param>
    /// <param name="registries">Registries.</param>
    /// <param name="definition">Registry.</param>
    /// <param name="entry">Record.</param>
    /// <param name="seen">The version read before the record was loaded.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ConcurrencyConflictException">
    /// <c>ECR-CELL-0409</c>: saved by somebody else meanwhile. <see cref="RegistryWriteRetry"/> compares and saves once more.
    /// </exception>
    public static async Task EnsureStillAsync(
        IRegistryRowsQuery rows, IRegistryStore registries, RegistryDef definition, RegistryEntry entry, RegistryRowStamp seen, CancellationToken ct)
        => await EnsureStillAsync(
            rows, registries, definition, new Dictionary<long, RegistryRowStamp> { [entry.Id] = seen }, ct).ConfigureAwait(false);

    /// <summary>The same for several records (F404): one lock and one reading, whatever their number.</summary>
    /// <param name="rows">Reader of versions.</param>
    /// <param name="registries">Registries.</param>
    /// <param name="definition">Registry.</param>
    /// <param name="seen">Records and the versions read before they were loaded.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="ConcurrencyConflictException"><c>ECR-CELL-0409</c>: one of them was saved by somebody else meanwhile.</exception>
    public static async Task EnsureStillAsync(
        IRegistryRowsQuery rows,
        IRegistryStore registries,
        RegistryDef definition,
        IReadOnlyDictionary<long, RegistryRowStamp> seen,
        CancellationToken ct)
    {
        var changed = await ChangedAsync(rows, registries, definition, seen, ct).ConfigureAwait(false);
        if (changed.Count > 0)
        {
            throw new ConcurrencyConflictException(
                Domain.Errors.ErrorCodes.CellConflict,
                $"{changed.Count} entries of {definition.Code} were saved by somebody else at the same moment.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-CELL-0409.concurrentChange" });
        }
    }

    /// <summary>Inside the transaction: locks the definition, then the records, and says which of them are not the ones that were seen.</summary>
    /// <param name="rows">Reader of versions.</param>
    /// <param name="registries">Registries.</param>
    /// <param name="definition">Registry.</param>
    /// <param name="seen">Records and the versions read before they were loaded.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlySet<long>> ChangedAsync(
        IRegistryRowsQuery rows,
        IRegistryStore registries,
        RegistryDef definition,
        IReadOnlyDictionary<long, RegistryRowStamp> seen,
        CancellationToken ct)
    {
        if (await registries.LockDefinitionIsStaleAsync(definition.Id, definition.DefinitionVersion, ct).ConfigureAwait(false))
        {
            throw await ExternalRegistryGuard.ChangedMeanwhileAsync(registries, definition, ct).ConfigureAwait(false);
        }

        long[] ids = [.. seen.Keys];
        await rows.LockEntriesAsync(ids, ct).ConfigureAwait(false);
        var now = await rows.ReadVersionsAsync(ids, ct).ConfigureAwait(false);
        return ids.Where(id => now.GetValueOrDefault(id) != seen[id]).ToHashSet();
    }

    /// <summary>
    /// <c>409 ECR-REG-4093 entryChanged</c>: what was changed since cannot be told (the version is not one of this server, or its time
    /// is not in the history any more).
    /// </summary>
    /// <param name="entry">Record.</param>
    public static ConcurrencyConflictException Changed(RegistryEntry entry)
        => Refusal(entry, "err.ECR-REG-4093.entryChanged", fieldNames: null);

    /// <summary><c>409 ECR-REG-4093 entryFieldsChanged</c>: the same fields were changed by somebody else.</summary>
    /// <param name="entry">Record.</param>
    /// <param name="labels">Keys of the catalogue for what is not a field of the definition (name, parent, validity).</param>
    /// <param name="fields">Fields of the definition.</param>
    /// <param name="texts">Catalogue; <c>null</c> - only in tests that build the handler by hand.</param>
    /// <param name="currentUser">Who reads the refusal.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<ConcurrencyConflictException> SameFieldsAsync(
        RegistryEntry entry,
        IReadOnlyCollection<string> labels,
        IEnumerable<RegistryFieldDef> fields,
        IUiStringCatalog? texts,
        ICurrentUser currentUser,
        CancellationToken ct)
    {
        var names = new List<string>();
        if (labels.Count > 0)
        {
            var catalog = texts is null ? null : await texts.GetAsync(currentUser.Language, ct).ConfigureAwait(false);
            names.AddRange(labels.Select(key => catalog is null ? key : UiStringResolver.Resolve(catalog, key)));
        }

        names.AddRange(fields.OrderBy(f => f.Ordinal).Select(f => MessageNames.Text(f.NameL10n, currentUser.Language, f.Code)));
        return Refusal(entry, "err.ECR-REG-4093.entryFieldsChanged", MessageNames.Listed(names));
    }

    private static ConcurrencyConflictException Refusal(RegistryEntry entry, string messageKey, string? fieldNames)
    {
        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = messageKey,
            ["entryId"] = entry.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["entryCode"] = entry.Code,
        };
        if (fieldNames is not null)
        {
            details["fieldNames"] = fieldNames;
        }

        return new ConcurrencyConflictException(
            Domain.Errors.ErrorCodes.RegistryEntryChanged, $"Entry {entry.Code} was changed after it was opened.", details);
    }
}
