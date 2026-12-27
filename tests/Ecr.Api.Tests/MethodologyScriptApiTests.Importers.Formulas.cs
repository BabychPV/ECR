using System.Net;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>D11: an importer calculated by formulas takes the formulas of a library by their names; the publication of an edition says who loses one.</summary>
public sealed partial class MethodologyScriptApiTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95b")]
    public async Task A_library_edition_without_a_formula_names_the_formula_methodology_that_reads_it()
    {
        using var app = new EcrApiFactory(sql);
        var (publisher, _) = await SignInAsync(app, ["Calculation.View", "Calculation.Publish"]).ConfigureAwait(true);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var library = await SeedFormulasAsync("FL" + tag, MethodologyKind.Library, [("KEPT", "1 + 1"), ("GONE", "2 + 2")]).ConfigureAwait(true);
        await SeedFormulasAsync("FR" + tag, MethodologyKind.DataDriven, [("OUT", "!GONE * 2")], library).ConfigureAwait(true);
        await SeedFormulasAsync("FK" + tag, MethodologyKind.DataDriven, [("OUT", "!KEPT * 2")], library).ConfigureAwait(true);

        var warnings = await PublishFormulasAsync(publisher, library, [("KEPT", "1 + 1")]).ConfigureAwait(true);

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

        var warnings = await PublishFormulasAsync(publisher, library, [("KEPT", "1 + 1")]).ConfigureAwait(true);

        Assert.Contains($"FR{tag} 1.0 cannot be calculated because of library FM{tag}", warnings, StringComparison.Ordinal);
    }

    /// <summary>Two imports with one name give no result either.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95b")]
    public async Task A_library_edition_with_a_formula_that_another_import_has_names_the_formula_methodology()
    {
        using var app = new EcrApiFactory(sql);
        var (publisher, _) = await SignInAsync(app, ["Calculation.View", "Calculation.Publish"]).ConfigureAwait(true);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var library = await SeedFormulasAsync("FL" + tag, MethodologyKind.Library, [("KEPT", "1 + 1")]).ConfigureAwait(true);
        var other = await SeedFormulasAsync("FO" + tag, MethodologyKind.Library, [("SAME", "2 + 2")]).ConfigureAwait(true);
        await SeedFormulasAsync("FR" + tag, MethodologyKind.DataDriven, [("OUT", "!SAME * 2")], library, other)
            .ConfigureAwait(true);

        var warnings = await PublishFormulasAsync(publisher, library, [("KEPT", "1 + 1"), ("SAME", "3 + 3")]).ConfigureAwait(true);

        Assert.Contains("FR" + tag, warnings, StringComparison.Ordinal);
        Assert.Contains("!SAME", warnings, StringComparison.Ordinal);
    }

    /// <summary>Any methodology can be imported, not only a library: an ordinary one that loses a formula names its importer as well.</summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95b")]
    public async Task An_edition_of_an_ordinary_methodology_without_a_formula_names_the_methodology_that_reads_it()
    {
        using var app = new EcrApiFactory(sql);
        var (publisher, _) = await SignInAsync(app, ["Calculation.View", "Calculation.Publish"]).ConfigureAwait(true);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var ordinary = await SeedFormulasAsync("FD" + tag, MethodologyKind.DataDriven, [("KEPT", "1 + 1"), ("GONE", "2 + 2")]).ConfigureAwait(true);
        await SeedFormulasAsync("FR" + tag, MethodologyKind.DataDriven, [("OUT", "!GONE * 2")], ordinary).ConfigureAwait(true);
        await SeedFormulasAsync("FK" + tag, MethodologyKind.DataDriven, [("OUT", "!KEPT * 2")], ordinary).ConfigureAwait(true);

        var warnings = await PublishFormulasAsync(publisher, ordinary, [("KEPT", "1 + 1")]).ConfigureAwait(true);

        Assert.Contains("FR" + tag, warnings, StringComparison.Ordinal);
        Assert.Contains("!GONE", warnings, StringComparison.Ordinal);
        Assert.DoesNotContain("FK" + tag, warnings, StringComparison.Ordinal);
    }

    /// <summary>Publishes a second edition of the library with these formulas and gives the warnings of the answer.</summary>
    private async Task<string> PublishFormulasAsync(HttpClient publisher, int libraryId, (string Code, string Expression)[] formulas)
    {
        var draft = await AddFormulaVersionAsync(libraryId, "2.0", formulas, from: null).ConfigureAwait(false);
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

    private async Task<int> AddFormulaVersionAsync(
        int methodologyId, string number, (string Code, string Expression)[] formulas, DateOnly? from, params int[] imports)
    {
        await using var db = Context();
        var version = new MethodologyVersion(methodologyId, number, CalculationLevel.Configuration, 1, Seeded, MethodologyEngine.Formulas);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.MethodologyFormulas.AddRange(formulas.Select(f => new MethodologyFormula(version.Id, EcrCode.Create(f.Code), f.Expression)));
        db.MethodologyImports.AddRange(imports.Select(id => new MethodologyImport(version.Id, id, methodologyId)));
        await db.SaveChangesAsync().ConfigureAwait(false);
        if (from is { } day)
        {
            version.Publish(2, "test", day, testsPassed: true, Seeded);
            await db.SaveChangesAsync().ConfigureAwait(false);
        }

        return version.Id;
    }
}
