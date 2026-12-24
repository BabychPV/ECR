using Ecr.Application.Recalculation;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-registry-use-complete: every registry a calculation really reads must be recorded as a use of the methodology version
/// (<c>cfg.RegistryUse</c>), otherwise a change of that registry leaves the results silently wrong.
/// </summary>
/// <remarks>
/// The version is published through the product writers and calculated by the product modules on SQL Server; a layer over the registry
/// snapshot notes what was read. Nothing here knows HOW a use is found: a new way to read a registry fails when a case for it is added,
/// and <see cref="Every_registry_read_of_a_calculation_belongs_to_a_known_reader"/> fails for a reader past the snapshot.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-registry-use-complete")]
public sealed partial class MethodologyRegistryReadsTests(SqlServerFixture sql)
{
    private static readonly DateOnly From = new(2026, 1, 1);

    /// <summary>Script text; <c>FUEL</c> is a lookup column of the bound table.</summary>
    [Theory]
    [InlineData("entry named by a literal", "REGFIELD(REGFIND(\"{FUEL}\", \"F1\"), \"FACTOR\")", "FUEL")]
    [InlineData("entry from a lookup column", "REGFIELD(key(row.FUEL), \"FACTOR\")", "FUEL")]
    [InlineData("entry through a variable", "REGFIELD(f, \"FACTOR\")", "FUEL")]
    [InlineData("entry through a function", "REGFIELD(same(key(row.FUEL)), \"FACTOR\")", "FUEL")]
    [InlineData("entry from a conditional", "REGFIELD(1 == 1 ? key(row.FUEL) : null, \"FACTOR\")", "FUEL")]
    [InlineData("path into another registry", "REGFIELD(REGFIND(\"{FUEL}\", \"F1\"), \"GROUP.WEIGHT\")", "FUEL,GROUP")]
    [InlineData("row path in an aggregate", "REGSUM(\"{FUEL}\", ROW.FACTOR > 0, ROW.GROUP.WEIGHT)", "FUEL,GROUP")]
    [InlineData("visibility of the composition parent", "REGCOUNT(\"{PART}\", true)", "PART,FUEL")]
    public async Task Script_records_what_it_reads(string name, string expression, string expected)
    {
        var w = await ArrangeAsync(MethodologyEngine.Script);
        var text = $"rows from {w.TableCode};\nfunction same(x) = x;\nvar f = key(row.FUEL);\n"
                   + $"output OUT : kg = {expression.Replace("{FUEL}", w.Code("FUEL"), StringComparison.Ordinal).Replace("{PART}", w.Code("PART"), StringComparison.Ordinal)};";
        await using var provider = Provider(w);
        var versionId = await PublishScriptAsync(provider, w, text);

        await CalculateAsync(provider, w, versionId);
        await AssertRecordedAsync(w, versionId, name, expected);
    }

    /// <summary>Formula methodology with a formula library: <c>!LIBF</c> belongs to an imported methodology.</summary>
    [Theory]
    [InlineData("entry from a lookup column", "REGFIELD(@FUEL, 'FACTOR')", null, "FUEL")]
    [InlineData("path into another registry", "REGFIELD(@FUEL, 'GROUP.WEIGHT')", null, "FUEL,GROUP")]
    [InlineData("library names a registry", "!LIBF * 1", "REGFIELD(REGFIND('{FUEL}', 'F1'), 'FACTOR')", "FUEL")]
    [InlineData("library reads a column of the caller", "!LIBF * 1", "REGFIELD(@FUEL, 'GROUP.WEIGHT')", "FUEL,GROUP")]
    public async Task Formulas_record_what_they_read(string name, string expression, string? library, string expected)
    {
        var w = await ArrangeAsync(MethodologyEngine.Formulas, expression, library);
        await using var provider = Provider(w);
        await PublishFormulasAsync(provider, w.VersionId);

        await CalculateAsync(provider, w, w.VersionId);
        await AssertRecordedAsync(w, w.VersionId, name, expected);
    }

    /// <summary>
    /// The default of a lookup column is an entry CODE: a renamed entry changes the input although no formula names the registry.
    /// </summary>
    [Fact]
    public async Task Default_of_a_lookup_column_is_recorded()
    {
        var w = await ArrangeAsync(MethodologyEngine.Script, columnDefault: "F1");
        await using var provider = Provider(w);
        var versionId = await PublishScriptAsync(provider, w, $"rows from {w.TableCode};\noutput OUT : kg = 1;");

        await using (var scope = provider.CreateAsyncScope())
        {
            await using var db = w.Builder.CreateContext();
            var set = await scope.ServiceProvider.GetRequiredService<ColumnDefaultValues>().ForVersionAsync(w.TemplateVersionId, default);
            Assert.False(ReferenceEquals(ColumnDefaultSet.Empty, set));
        }

        await AssertRecordedAsync(w, versionId, "default of a lookup column", "FUEL");
    }

    /// <summary>
    /// New readers: every command of a calculation that touches registry entries or values carries the name of a known reader. A query
    /// added past the snapshot fails here with its text; its author decides how the use is recorded and adds the name.
    /// </summary>
    [Fact]
    public async Task Every_registry_read_of_a_calculation_belongs_to_a_known_reader()
    {
        var w = await ArrangeAsync(MethodologyEngine.Script, columnDefault: "F1");
        await using var provider = Provider(w);
        var text = $"rows from {w.TableCode} where row.FUEL == entry(\"{w.Code("FUEL")}\", \"F1\");\n"
                   + "output OUT : kg = REGFIELD(key(row.FUEL), \"GROUP.WEIGHT\");";
        var versionId = await PublishScriptAsync(provider, w, text);

        w.Log.Commands.Clear();
        await CalculateAsync(provider, w, versionId);
        await using (var scope = provider.CreateAsyncScope())
        {
            _ = await scope.ServiceProvider.GetRequiredService<ColumnDefaultValues>().ForVersionAsync(w.TemplateVersionId, default);
        }

        var reads = w.Log.Commands
            .Where(c => c.Contains("[dic].[RegistryEntry]", StringComparison.Ordinal) || c.Contains("[dic].[RegistryValue]", StringComparison.Ordinal)
                        || c.Contains("dic.RegistryEntry", StringComparison.Ordinal) || c.Contains("dic.RegistryValue", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(reads);
        var unknown = reads.Where(c => !KnownReaders.Any(r => c.Contains("-- registry-read: " + r, StringComparison.Ordinal))).ToList();
        Assert.True(unknown.Count == 0, "Registry reads without a known reader:\n" + string.Join("\n----\n", unknown));
    }

    /// <summary>Readers of registry data during a calculation, and what records their use.</summary>
    private static readonly string[] KnownReaders =
    [
        "snapshot",         // RegistrySnapshotLoader: RegistryReadResolver
        "entry-codes",      // entry() and column defaults: the script names the registry; "(column default)"
        "substance-codes",  // MethodologyStore: "(substances)"
        "row-filter",       // RowActivityFilterSource: "(row filter)"
    ];
}
