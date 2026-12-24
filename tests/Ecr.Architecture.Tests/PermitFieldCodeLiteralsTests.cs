using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// integ-permit-field-roles (human 21.12, no hard-coding): the application finds a field of a permit by its role. A literal field
/// code is allowed only where the system CREATES the header of a new type (<c>PermitHeaderFields</c>).
/// </summary>
/// <remarks>
/// Migrations are not scanned: they fill the roles in once. Mutation proof: write <c>"Permit_Number"</c> into any other file - red, with the file and the line.
/// </remarks>
public sealed class PermitFieldCodeLiteralsTests
{
    private const string CreationDefaults = "src/Ecr.Application/Permits/PermitHeaderFields.cs";

    private static readonly string[] Codes =
        ["Permit_Number", "Issue_Date", "Actual_End_Date", "Form_300", "Form_301", "Form_302", "TOx"];

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Permit_field_codes_are_written_only_where_the_header_is_created()
    {
        var found = Find(SourceTree.Production().Where(f => f.Path != CreationDefaults));
        Assert.True(found.Count == 0, "Find the field by its role (PermitHeaderRoles), not by its code:\n" + string.Join('\n', found));
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void The_scan_sees_the_codes_in_the_creation_file()
        => Assert.Equal(Codes.Length, Find(SourceTree.Production().Where(f => f.Path == CreationDefaults)).Count);

    /// <summary>
    /// integ-registry-field-roles: the substance code, the NAE code and the facility of a document are found by role too. The NAE
    /// tree is created by the system, so its own schema may name the field.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Registry_and_document_header_field_codes_are_not_written_in_the_application()
    {
        // A template package from before the roles has nothing but codes: its reader is the counterpart of the one-time migration fill.
        var found = Find(SourceTree.Production().Where(f => !f.Path.EndsWith("/Nae/NaeTreeSchema.cs", StringComparison.Ordinal)
                                                            && !f.Path.EndsWith("/Import/TemplatePackageFormerRoles.cs", StringComparison.Ordinal)),
            ["SUBSTANCE_CODE", "NaeCode", "Facility"]);
        Assert.True(found.Count == 0, "Find the field by its role (RegistryFieldRoles, DocumentHeaderRoles), not by its code:\n" + string.Join('\n', found));
    }

    /// <summary>The code of the permit type the system creates is a creation default like the codes of its fields.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Code_of_the_emission_permit_type_is_written_only_in_its_schema()
    {
        var found = Find(
            SourceTree.Production().Where(f => !f.Path.EndsWith("/AirLimits/AirLimitsSchema.cs", StringComparison.Ordinal)), ["AIR", "AIR_SOURCES"]);
        Assert.True(found.Count == 0, "Find the type by the role of its tables (AirLimitsData.TypesAsync):\n" + string.Join('\n', found));
    }

    /// <summary>The report scripts compare a field, a table or a type of permits with a role, never with a code.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Report_scripts_hold_no_codes_of_permit_and_registry_fields()
    {
        string[] codes = [.. Codes, "PERMIT", "NAE", "REGION", "SITE_LABEL", "TONS_PER_YEAR", "NaeCode", "SUBSTANCE_CODE", "AIR"];
        var sql = Path.Combine(SourceTree.Root, "src", "Ecr.Infrastructure", "Persistence", "Sql");
        var found = Directory.EnumerateFiles(sql, "*rpt*.sql")
            .SelectMany(file => File.ReadLines(file).Select((text, index) => (file, text, number: index + 1)))
            .Where(l => !l.text.TrimStart().StartsWith("--", StringComparison.Ordinal)
                        && codes.Any(c => l.text.Contains($".Code = N'{c}'", StringComparison.Ordinal)))
            .Select(l => $"{Path.GetFileName(l.file)}:{l.number}")
            .ToList();
        Assert.True(found.Count == 0, "Compare SystemRole, not Code:\n" + string.Join('\n', found));
    }

    private static List<string> Find(IEnumerable<SourceFile> files, IReadOnlyList<string>? codes = null)
        => [.. from file in files
               from line in file.Text.Split('\n').Select((text, index) => (text, number: index + 1))
               where !line.text.TrimStart().StartsWith("//", StringComparison.Ordinal)
                     && (codes ?? Codes).Any(c => line.text.Contains($"\"{c}\"", StringComparison.Ordinal))
               select $"{file.Path}:{line.number}"];
}