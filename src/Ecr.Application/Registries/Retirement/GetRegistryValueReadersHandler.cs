using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;

namespace Ecr.Application.Registries.Retirement;

/// <summary>Which formulas and scripts read the values a person is about to change.</summary>
/// <param name="Total">All of them.</param>
/// <param name="MayRead">How many of them may read these values: it cannot be told from their text.</param>
/// <param name="NamesShown">The names are given; only to a person who may see where the registry is used.</param>
/// <param name="Items">The first ones, the certain before the others; empty without the names.</param>
public sealed record RegistryValueReadersDto(int Total, int MayRead, bool NamesShown, IReadOnlyList<UsageItemDto> Items);

/// <summary>
/// Asked before a changed value of a record is saved. A formula that finds a record by its old name or key finds nothing afterwards, and one
/// that compares the old text with a constant takes another branch without an error; nothing links the text in the formula to the record.
/// </summary>
/// <remarks>
/// Only texts and the values of the primary key: a changed number is read as a number, which is what it is changed for. The code and the
/// name of a record itself are not read by formulas: the code never changes, the name is only shown.
/// </remarks>
public sealed class GetRegistryValueReadersHandler(
    IRegistryStore registries,
    IRegistryKeyStore keys,
    RegistryFieldReaders readers,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    private static readonly RegistryValueReadersDto Nobody = new(0, 0, NamesShown: true, []);

    /// <summary>Readers of the values. Right <c>Registry.EditData</c> or the grant <c>Write</c> on the registry.</summary>
    /// <param name="code">Registry code.</param>
    /// <param name="fieldCodes">Fields with a changed value; an unknown one is ignored, the save refuses it.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<RegistryValueReadersDto> HandleAsync(string code, IReadOnlyCollection<string> fieldCodes, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentNullException.ThrowIfNull(fieldCodes);

        var profile = await RegistryAccess
            .RequireAsync(
                access, currentUser, UpsertRegistryEntryHandler.Permission, GrantLevel.Write, new RegistryLookup(registries, code), ct)
            .ConfigureAwait(false);
        var definition = await registries.FindDefinitionAsync(code, ct).ConfigureAwait(false) ?? throw RegistryAccess.NotFound(code);

        var changed = definition.Fields.Where(f => fieldCodes.Contains(f.Code, StringComparer.OrdinalIgnoreCase)).ToList();
        if (changed.Count == 0)
        {
            return Nobody;
        }

        var active = await keys.ListActiveKeysAsync(definition.Id, ct).ConfigureAwait(false);
        var keyFields = active.Where(k => k.IsPrimary).SelectMany(k => k.Fields).Select(f => f.RegistryFieldDefId).ToHashSet();
        var fields = changed.Where(f => f.DataType == CellDataType.String || keyFields.Contains(f.Id)).ToList();
        if (fields.Count == 0)
        {
            return Nobody;
        }

        var definitions = (await registries.ListDefinitionsAsync(ct).ConfigureAwait(false)).ToDictionary(d => d.Id);
        var found = await readers.FindOfValuesAsync(definition, fields, active, definitions, ct).ConfigureAwait(false);
        var named = PermissionCheck.IsGranted(profile, GetRegistryUsageHandler.Permission);
        return new RegistryValueReadersDto(
            found.Count, found.Count(r => r.CannotTell), named,
            named ? [.. found.Take(UsageResponse.PageSize).Select(r => r.Use)] : []);
    }
}
