using Ecr.Application.Permits;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Registries;

/// <summary>
/// F432: a record ends on one day for everybody who reads it. A calculation, a list of a cell and a report look at <c>ValidTo</c> only, so an actual
/// end (the field with the role <see cref="PermitFieldRoles.ActualEnd"/>) earlier than it is written into <c>ValidTo</c> as well.
/// </summary>
/// <remarks>Both dates are the first day on which the record is no longer valid. Without the role in the registry nothing changes.</remarks>
internal static class ActualEndRule
{
    /// <summary>The field of the actual end, if the registry has one.</summary>
    internal static RegistryFieldDef? FieldOf(RegistryDef definition)
        => definition.Fields.FirstOrDefault(f => string.Equals(f.SystemRole, PermitFieldRoles.ActualEnd, StringComparison.Ordinal));

    /// <summary>The window, ended no later than the actual end.</summary>
    internal static ValidityWindow Limit(ValidityWindow window, DateOnly? actualEnd)
        => actualEnd is { } end && (window.ToExclusive is not { } to || end < to) ? new ValidityWindow(window.FromInclusive, end) : window;

    /// <summary>The actual end among the values of a record.</summary>
    internal static DateOnly? Of(RegistryFieldDef? field, IEnumerable<RegistryValue> values)
        => field is not null && values.FirstOrDefault(v => v.RegistryFieldDefId == field.Id)?.ValueDate is { } end ? DateOnly.FromDateTime(end) : null;
}
