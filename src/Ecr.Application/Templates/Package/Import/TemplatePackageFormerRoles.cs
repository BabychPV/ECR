// src/Ecr.Application/Templates/Package/Import/TemplatePackageFormerRoles.cs
using Ecr.Application.Permits;
using Ecr.Application.Permits.AirLimits;
using Ecr.Application.Registries;
using Ecr.Application.Registries.Nae;
using Ecr.Domain.Enums;

namespace Ecr.Application.Templates.Package.Import;

/// <summary>
/// A package exported before the field roles existed holds no role at all, while its registries, permit types and header were used by
/// the codes of their fields. Those codes are read here once more, with the same rules as the one-time fill of an existing database
/// (migration <c>FR01FieldRoles</c>). The roles of a permit header are given back by <see cref="PermitHeaderFields.WithMissingRoles"/>.
/// </summary>
/// <remarks>
/// A package with a single role was made by a build that knows them: it is taken as it is. What the rules can't decide gets no role
/// and is named in <see cref="TemplatePackageRoles.Undecided"/>, for the import plan.
/// </remarks>
public static class TemplatePackageFormerRoles
{
    private const string SubstanceCodeField = "SUBSTANCE_CODE";
    private const string FacilityField = "Facility";

    private static readonly HashSet<string> SubstanceColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        AirLimitsSchema.Source, AirLimitsSchema.Substance, AirLimitsSchema.GramsPerSecond, AirLimitsSchema.MgPerNm3, AirLimitsSchema.TonsPerYear,
    };

    private static readonly Dictionary<string, string> ColumnRoles = new(AirLimitsSchema.ColumnRoles, StringComparer.OrdinalIgnoreCase);

    /// <summary>Gives the roles back to a package from before them.</summary>
    /// <param name="package">Package as it came.</param>
    public static TemplatePackageRoles Fill(TemplatePackageDto package)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (HasRoles(package))
        {
            return new TemplatePackageRoles(package, []);
        }

        var undecided = new List<string>();
        var types = package.Dependencies.PermitTypes.Select(t => t with { Tables = [.. t.Tables.Select(x => Table(t, x, undecided))] }).ToList();
        var tableRoles = types.SelectMany(t => t.Tables).Where(t => t.SystemRole is not null)
            .GroupBy(t => t.Registry, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().SystemRole!, StringComparer.OrdinalIgnoreCase);
        var registries = package.Dependencies.Registries
            .Select(r => r with { Fields = [.. r.Fields.Select(f => Field(r.Code, f, tableRoles.GetValueOrDefault(r.Code), undecided))] })
            .ToList();
        var header = package.TemplateVersion.HeaderFields
            .Select(f => f with { SystemRole = Role("header", f.Code, f.DataType, FacilityField, DocumentHeaderRoles.Facility, DocumentHeaderRoles.Allowed, undecided) })
            .ToList();

        return new TemplatePackageRoles(
            package with
            {
                Dependencies = package.Dependencies with { Registries = registries, PermitTypes = types },
                TemplateVersion = package.TemplateVersion with { HeaderFields = header },
            },
            undecided);
    }

    private static bool HasRoles(TemplatePackageDto package)
        => package.TemplateVersion.HeaderFields.Any(f => f.SystemRole is not null)
           || package.Dependencies.Registries.SelectMany(r => r.Fields).Any(f => f.SystemRole is not null)
           || package.Dependencies.PermitTypes.SelectMany(t => t.Tables).Any(t => t.SystemRole is not null);

    /// <summary>
    /// Only the type the system itself created: in any other type tables with these codes were never read by the import, but the report
    /// views took their rows. Which of the two is meant can't be seen from a file.
    /// </summary>
    private static TemplatePackagePermitTableDto Table(TemplatePackagePermitTypeDto type, TemplatePackagePermitTableDto table, List<string> undecided)
    {
        var role = Same(table.Code, AirLimitsSchema.SourcesTable) ? AirLimitsSchema.SourcesRole
            : Same(table.Code, AirLimitsSchema.SubstancesTable) ? AirLimitsSchema.SubstancesRole
            : null;
        if (role is null)
        {
            return table;
        }

        if (Same(type.Code, AirLimitsSchema.TypeCode))
        {
            return table with { SystemRole = role };
        }

        undecided.Add($"{type.Code}.{table.Code}");
        return table;
    }

    private static TemplatePackageRegistryFieldDto Field(
        string registry, TemplatePackageRegistryFieldDto field, string? tableRole, List<string> undecided)
    {
        if (tableRole is not null && ColumnRoles.TryGetValue(field.Code, out var column)
            && SubstanceColumns.Contains(field.Code) == (tableRole == AirLimitsSchema.SubstancesRole))
        {
            return field with { SystemRole = column };
        }

        var role = Role(registry, field.Code, field.DataType, SubstanceCodeField, RegistryFieldRoles.SubstanceCode, RegistryFieldRoles.Allowed, undecided)
                   ?? Role(registry, field.Code, field.DataType, NaeTreeSchema.NaeCodeField, RegistryFieldRoles.NaeCode, RegistryFieldRoles.Allowed, undecided);
        return role is null ? field : field with { SystemRole = role };
    }

    /// <summary>The role of a field with the former code; a data type the role can't sit on leaves it without one.</summary>
    private static string? Role(
        string owner, string code, CellDataType type, string formerCode, string role,
        IReadOnlyDictionary<string, IReadOnlyList<CellDataType>> allowed, List<string> undecided)
    {
        if (!Same(code, formerCode))
        {
            return null;
        }

        if (allowed[role].Contains(type))
        {
            return role;
        }

        undecided.Add($"{owner}.{code}");
        return null;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The package with its roles and what stayed without one.</summary>
/// <param name="Package">The package; the same instance when it has roles of its own.</param>
/// <param name="Undecided">Fields and tables that have a former code but get no role.</param>
public sealed record TemplatePackageRoles(TemplatePackageDto Package, IReadOnlyList<string> Undecided);
