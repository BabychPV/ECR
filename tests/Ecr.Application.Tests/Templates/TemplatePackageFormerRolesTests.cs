// tests/Ecr.Application.Tests/Templates/TemplatePackageFormerRolesTests.cs
using Ecr.Application.Templates.Package;
using Ecr.Application.Templates.Package.Import;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Templates;

/// <summary>
/// Review of 24.12 (M1): a package exported before the field roles gets them back by the codes of that time - registry fields, the
/// emission tables of the type the system created and their columns, the document header. What can't be decided is in the plan.
/// </summary>
/// <remarks>Mutation: return the package unchanged from <c>TemplatePackageFormerRoles.Fill</c> - the first two tests are red.</remarks>
public sealed class TemplatePackageFormerRolesTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Old_package_gets_the_roles_of_both_kinds_of_type_as_the_upgrade_gives_them()
    {
        var filled = TemplatePackageFormerRoles.Fill(OldPackage());

        // The type of the system: both tables and their columns; a column code of the other table means nothing here.
        Assert.Equal(["AIR_SOURCES=air.sources", "AIR_SOURCE_SUBSTANCES=air.sourceSubstances"], Tables(filled.Package, "AIR"));
        Assert.Equal(["PERMIT=", "NAE=air.nae", "SOURCE_NAME=air.sourceName", "SUBSTANCE="], Fields(filled.Package, "PRM_AIR_AIR_SOURCES"));
        Assert.Equal(["PERMIT=", "SOURCE=air.source", "TONS_PER_YEAR=air.tonsPerYear"], Fields(filled.Package, "PRM_AIR_AIR_SOURCE_SUBSTANCES"));

        // Another type with a table of the same code: no guess, but the plan names it.
        Assert.Equal(["AIR_SOURCES="], Tables(filled.Package, "OTHER"));
        Assert.Equal(["PERMIT=", "NAE="], Fields(filled.Package, "PRM_OTHER_AIR_SOURCES"));

        Assert.Equal(["Substance_Code=substance.code", "Name="], Fields(filled.Package, "SUBSTANCES"));
        Assert.Equal(["NaeCode=nae.code"], Fields(filled.Package, "NAE_TREE"));
        Assert.Equal(["SUBSTANCE_CODE="], Fields(filled.Package, "DATED"));
        Assert.Equal("document.facility", filled.Package.TemplateVersion.HeaderFields.Single(f => f.Code == "Facility").SystemRole);
        Assert.Equal(["OTHER.AIR_SOURCES", "DATED.SUBSTANCE_CODE"], filled.Undecided);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Plan_names_what_stays_without_a_role_and_keeps_the_hash_of_the_file()
    {
        var package = OldPackage();

        var report = TemplateImportPlanner.Plan(package, TemplateImportPlannerTests.SameState(package), accept: null, new RealFormulaEngine());

        var warning = Assert.Single(report.Warnings, w => w.Kind == "formerRolesUndecided");
        Assert.Equal(TemplateImportMessages.IssuePrefix + "formerRolesUndecided", warning.MessageKey);
        Assert.Equal("OTHER.AIR_SOURCES, DATED.SUBSTANCE_CODE", warning.Params!["fields"]);
        Assert.Equal(TemplateImportPlanner.PackageSha256(package), report.PackageSha256);
    }

    /// <summary>One role anywhere means a build that knows them: a field without a role is then the choice of a person.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public void Package_with_a_role_of_its_own_is_taken_as_it_is()
    {
        var package = OldPackage();
        var registries = package.Dependencies.Registries
            .Select(r => r.Code == "NAE_TREE" ? r with { Fields = [.. r.Fields.Select(f => f with { SystemRole = "nae.code" })] } : r).ToList();
        package = package with { Dependencies = package.Dependencies with { Registries = registries } };

        var filled = TemplatePackageFormerRoles.Fill(package);

        Assert.Same(package, filled.Package);
        Assert.Empty(filled.Undecided);
    }

    private static string[] Tables(TemplatePackageDto package, string type)
        => [.. package.Dependencies.PermitTypes.Single(t => t.Code == type).Tables.Select(t => $"{t.Code}={t.SystemRole}")];

    private static string[] Fields(TemplatePackageDto package, string registry)
        => [.. package.Dependencies.Registries.Single(r => r.Code == registry).Fields.Select(f => $"{f.Code}={f.SystemRole}")];

    private static TemplatePackageDto OldPackage()
    {
        var package = TemplateImportPlannerTests.Package();
        return package with
        {
            Dependencies = package.Dependencies with
            {
                Registries =
                [
                    .. package.Dependencies.Registries.Select(r => r with { Fields = [.. r.Fields.Select(f => f with { SystemRole = null })] }),
                    Registry("SUBSTANCES", ("Substance_Code", CellDataType.String), ("Name", CellDataType.String)),
                    Registry("NAE_TREE", ("NaeCode", CellDataType.String)),
                    Registry("DATED", ("SUBSTANCE_CODE", CellDataType.Date)),
                    Registry("PRM_AIR", ("Permit_Number", CellDataType.String)),
                    Registry("PRM_AIR_AIR_SOURCES", ("PERMIT", CellDataType.Lookup), ("NAE", CellDataType.Lookup),
                        ("SOURCE_NAME", CellDataType.String), ("SUBSTANCE", CellDataType.String)),
                    Registry("PRM_AIR_AIR_SOURCE_SUBSTANCES", ("PERMIT", CellDataType.Lookup), ("SOURCE", CellDataType.Lookup),
                        ("TONS_PER_YEAR", CellDataType.Decimal)),
                    Registry("PRM_OTHER", ("Permit_Number", CellDataType.String)),
                    Registry("PRM_OTHER_AIR_SOURCES", ("PERMIT", CellDataType.Lookup), ("NAE", CellDataType.String)),
                ],
                PermitTypes =
                [
                    .. package.Dependencies.PermitTypes.Select(t => t with { Tables = [.. t.Tables.Select(x => x with { SystemRole = null })] }),
                    Type("AIR", "AIR_SOURCES", "AIR_SOURCE_SUBSTANCES"),
                    Type("OTHER", "AIR_SOURCES"),
                ],
            },
            TemplateVersion = package.TemplateVersion with
            {
                HeaderFields =
                [
                    .. package.TemplateVersion.HeaderFields.Where(f => f.Code != "Facility").Select(f => f with { SystemRole = null }),
                    new("Facility", Text("Facility"), 99, CellDataType.String, false, null),
                ],
            },
        };
    }

    private static TemplatePackagePermitTypeDto Type(string code, params string[] tables)
        => new(code, Text(code), PermitCategory.Air, "PRM_" + code, 1, PermitTypeStatus.Published,
            [.. tables.Select((t, i) => new TemplatePackagePermitTableDto(t, Text(t), i + 1, $"PRM_{code}_{t}"))], []);

    private static TemplatePackageRegistryDto Registry(string code, params (string Code, CellDataType Type)[] fields)
        => new(code, Text(code), false, RegistrySourceKind.Local, false, RegistryCodeMode.Manual, true,
            [.. fields.Select((f, i) => new TemplatePackageRegistryFieldDto(
                f.Code, Text(f.Code), f.Type, i + 1, i == 0, i == 0, null, null, RegistryRelationKind.Reference, ParentDeletePolicy.Restrict, null))],
            [], [], [], null, []);

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
