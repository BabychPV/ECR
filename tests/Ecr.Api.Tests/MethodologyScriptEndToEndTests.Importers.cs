using System.Net;
using System.Net.Http.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>Who takes formulas from a methodology that is no library, when that methodology becomes a script.</summary>
public sealed partial class MethodologyScriptEndToEndTests
{
    /// <summary>Any methodology can be imported by one calculated by formulas; a script has none, so the importer has no result from then on.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95b")]
    public async Task An_ordinary_methodology_that_becomes_a_script_names_the_methodology_that_reads_its_formula()
    {
        var s = await ArrangeAsync(209907, ["OUT_A"], [("gas", 10m)]).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        var u = await SignInAllAsync(app, s).ConfigureAwait(true);
        var a = await CreateScriptVersionAsync(u.Author, "O").ConfigureAwait(true);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await SeedFormulaVersionAsync(s, a.MethodologyId, "0.9", new DateOnly(2098, 1, 1), "GONE", "2 + 2").ConfigureAwait(true);
        await SeedFormulaImporterAsync(s, "FR" + tag, "!GONE * 2", a.MethodologyId).ConfigureAwait(true);
        await SeedFormulaImporterAsync(s, "FK" + tag, "1 + 1", a.MethodologyId).ConfigureAwait(true);
        await SaveTextAsync(u.Author, a, $"rows from {s.TableCode};\noutput OUT_A : t = row.{s.ValueColumn} * 2;").ConfigureAwait(true);
        await AddGoldenAsync(u.Author, a, s, rowIndex: 0, value: 10m, extra: [], expected: """{"OUT_A":20}""").ConfigureAwait(true);

        var published = await JsonAsync(
            await u.Publisher.PostAsJsonAsync(
                new Uri(Root(a) + "/publish", UriKind.Relative), new { changeReason = "becomes a script", effectiveFrom = "2099-01-01" }).ConfigureAwait(true),
            HttpStatusCode.OK).ConfigureAwait(true);

        var answer = published.GetRawText();
        Assert.Contains($"FR{tag} 1.0 cannot be calculated", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("FK" + tag, answer, StringComparison.Ordinal);
    }

    private static async Task SeedFormulaImporterAsync(Stand s, string code, string expression, int imported)
    {
        int id;
        await using (var db = s.Builder.CreateContext())
        {
            var methodology = new Methodology(EcrCode.Create(code), Name(code));
            db.Methodologies.Add(methodology);
            await db.SaveChangesAsync().ConfigureAwait(false);
            id = methodology.Id;
        }

        await SeedFormulaVersionAsync(s, id, "1.0", new DateOnly(2099, 1, 1), "OUT", expression, imported).ConfigureAwait(false);
    }

    /// <summary>A version calculated by one formula, published for the day: such versions exist, new ones cannot be made.</summary>
    private static async Task SeedFormulaVersionAsync(
        Stand s, int methodologyId, string number, DateOnly from, string code, string expression, params int[] imports)
    {
        await using var db = s.Builder.CreateContext();
        var version = new MethodologyVersion(
            methodologyId, number, CalculationLevel.Configuration, 1, DateTime.UtcNow, MethodologyEngine.Formulas);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.MethodologyFormulas.Add(new MethodologyFormula(version.Id, EcrCode.Create(code), expression));
        db.MethodologyImports.AddRange(imports.Select(id => new MethodologyImport(version.Id, id, methodologyId)));
        await db.SaveChangesAsync().ConfigureAwait(false);
        version.Publish(2, "test", from, testsPassed: true, DateTime.UtcNow);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
