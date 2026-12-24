// src/Ecr.Application/Registries/FieldRoles.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Registries;

/// <summary>
/// Roles a person gives to a field of a registry (<c>cfg.RegistryFieldDef.SystemRole</c>): what the field means for the application,
/// whatever its code is (integ-registry-field-roles, human 22.12). The roles of permit headers are set by the system
/// (<c>PermitFieldRoles</c>).
/// </summary>
public static class RegistryFieldRoles
{
    /// <summary>Code of a substance as the outputs of a methodology and the permits write it.</summary>
    public const string SubstanceCode = "substance.code";

    /// <summary>Code of an emission source in the NAE tree.</summary>
    public const string NaeCode = "nae.code";

    /// <summary>Roles and the data types they can sit on.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<CellDataType>> Allowed { get; } =
        new Dictionary<string, IReadOnlyList<CellDataType>>(StringComparer.Ordinal)
        {
            [SubstanceCode] = [CellDataType.String, CellDataType.Int, CellDataType.Decimal],
            [NaeCode] = [CellDataType.String],
        };

    /// <summary>The field of a role; <c>null</c> - the registry has none.</summary>
    /// <param name="definition">Registry with its fields.</param>
    /// <param name="role">Role.</param>
    public static RegistryFieldDef? Find(RegistryDef definition, string role)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition.Fields.FirstOrDefault(f => string.Equals(f.SystemRole, role, StringComparison.Ordinal));
    }
}

/// <summary>Roles a person gives to a field of the document header (<c>cfg.HeaderFieldDef.SystemRole</c>).</summary>
public static class DocumentHeaderRoles
{
    /// <summary>Facility of the document: a permit is chosen by it.</summary>
    public const string Facility = "document.facility";

    /// <summary>Roles and the data types they can sit on.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<CellDataType>> Allowed { get; } =
        new Dictionary<string, IReadOnlyList<CellDataType>>(StringComparer.Ordinal)
        {
            [Facility] = [CellDataType.String, CellDataType.Lookup],
        };
}
