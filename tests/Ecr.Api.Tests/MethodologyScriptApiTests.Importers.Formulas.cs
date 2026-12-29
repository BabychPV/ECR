using System.Net;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>D11: an importer calculated by formulas takes the formulas of a library by their names; the publication of an edition says who loses one.</summary>
/// <remarks>Only a script can be published now (FormulaEngineAuthoring.Off), and a script has no formulas: its first edition takes all of them away.</remarks>
public sealed partial class MethodologyScriptApiTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95b")]
    public async Task A_library_that_becomes_a_script_names_the_formula_methodology_that_reads_its_formula()
    {
        using var app = new EcrApiFactory(sql);
        var (publisher, _) = await SignInAsync(app, ["Calculation.View", "Calculation.Publish"]).ConfigureAwait(true);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var library = await SeedFormulasAsync("FL" + tag, MethodologyKind.Library, [("GONE", "2 + 2")]).ConfigureAwait(true);
        await SeedFormulasAsync("FR" + tag, MethodologyKind.DataDriven, [("OUT", "!GONE * 2")], library).ConfigureAwait(true);
        await SeedFormulasAsync("FK" + tag, MethodologyKind.DataDriven, [("OUT", "1 + 1")], library).ConfigureAwait(true);

        var warnings = await PublishScriptEditionAsync(publisher, library).ConfigureAwait(true);

        Assert.Contains("FR" + tag, warnings, StringComparison.Ordinal);
        Assert.Contains("!GONE", warnings, StringComparison.Ordinal);
        Assert.DoesNotContain("FK" + tag, warnings, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95b")]
    public async Task A_formula_methodology_that_loses_a_formula_through_another_library_is_named_with_that_library()
    {
        using var app = new EcrApiFactory(sql);
        var (publisher, _) = await SignInAsync(app, ["Calculation.View", "Calculation.Publish"]).ConfigureAwait(true);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var library = await SeedFormulasAsync("FL" + tag, MethodologyKind.Library, [("GONE", "2 + 2")]).ConfigureAwait(true);
        var middle = await SeedFormulasAsync("FM" + tag, MethodologyKind.Library, [("PASS", "!GONE + 1")], library).ConfigureAwait(true);
        await SeedFormulasAsync("FR" + tag, MethodologyKind.DataDriven, [("OUT", "!PASS * 2")], middle).ConfigureAwait(true);

        var warnings = await PublishScriptEditionAsync(publisher, library).ConfigureAwait(true);

        Assert.Contains($"FR{tag} 1.0 cannot be calculated because of library FM{tag}", warnings, StringComparison.Ordinal);
    }

    /// <summary>Publishes a second edition of the library, a script, and gives the warnings of the answer.</summary>
    private async Task<string> PublishScriptEditionAsync(HttpClient publisher, int libraryId)
    {
        var draft = await SeedEditionAsync(new Importer(string.Empty, libraryId, string.Empty, 0), "2.0", "P1", effectiveFrom: null)
            .ConfigureAwait(false);
        using var response = await PostAsync(
            publisher, $"/api/v1/methodologies/{libraryId}/versions/{draft}/publish",
            new { changeReason = "next edition", effectiveFrom = "2099-03-01" }).ConfigureAwait(false);
        using var answer = await JsonAsync(response, HttpStatusCode.OK).ConfigureAwait(false);
        return WarningsOf(answer);
    }

    /// <summary>A methodology whose first version, calculated by formulas, is published for 2099.</summary>
    private async Task<int> SeedFormulasAsync(
        string code, MethodologyKind kind, (string Code, string Expression)[] formulas, params int[] imports)
    {
        int methodologyId;
        await using (var db = Context())
        {
            var methodology = new Methodology(EcrCode.Create(code), Name(code));
            methodology.SetKind(kind);
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync().ConfigureAwait(false);
            methodologyId = methodology.Id;
        }

        await AddFormulaVersionAsync(methodologyId, "1.0", formulas, new DateOnly(2099, 1, 1), imports).ConfigureAwait(false);
        return methodologyId;
    }

    private async Task AddFormulaVersionAsync(
        int methodologyId, string number, (string Code, string Expression)[] formulas, DateOnly from, params int[] imports)
    {
        await using var db = Context();
        var version = new MethodologyVersion(methodologyId, number, CalculationLevel.Configuration, 1, Seeded, MethodologyEngine.Formulas);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.MethodologyFormulas.AddRange(formulas.Select(f => new MethodologyFormula(version.Id, EcrCode.Create(f.Code), f.Expression)));
        db.MethodologyImports.AddRange(imports.Select(id => new MethodologyImport(version.Id, id, methodologyId)));
        await db.SaveChangesAsync().ConfigureAwait(false);
        version.Publish(2, "test", from, testsPassed: true, Seeded);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
