using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>A registry that formulas of two sheets read: the freshness names the table that has not been calculated since the change.</summary>
public sealed partial class RecalculationJobSheetScopeResultsTests
{
    /// <summary>
    /// After the change both tables are named. A run of the first sheet only does not calculate what reads its formula on other sheets, so no table is
    /// told, only the sheet it left out: any formula that reads the registry may still stand behind an old number. A run of the document leaves
    /// out the approved second sheet, and then only its table is named, whatever ran before. A change after a run of one sheet names both tables again: nobody has seen it.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task Only_the_table_that_was_left_out_is_named_after_a_change_of_a_registry()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        var left = await AddFormulaOfFirstSheetAsync(arranged, registry);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        Assert.Empty(await FormulaRegistriesAsync(arranged));

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        var both = await FormulaRegistriesAsync(arranged);
        Assert.Equal(
            new[] { FirstSheet(arranged, registry), SecondSheet(arranged, registry, left) }.OrderBy(r => r.TableDefId),
            both.OrderBy(r => r.TableDefId));

        await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 2_000m, at: Now.AddMinutes(2));
        Assert.Equal([new ChangedFormulaRegistry(registry, SheetDefId: arranged.SecondSheetId)], await FormulaRegistriesAsync(arranged));

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(3));
        Assert.Equal(both, await FormulaRegistriesAsync(arranged));

        await SubmitSecondSheetAsync(arranged);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 3_000m, at: Now.AddMinutes(4));
        Assert.Equal([SecondSheet(arranged, registry, left)], await FormulaRegistriesAsync(arranged));
    }

    /// <summary>
    /// The registry changes while the month is being calculated: some of its numbers may be of before the change, so both tables stay named after a
    /// run of the document and after a run of one sheet alike. The next run of the document has seen the change and ends it.
    /// </summary>
    /// <param name="oneSheet">Only the first sheet was being calculated.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-old-number-approved-other-reader")]
    public async Task A_change_of_a_registry_during_a_run_names_every_table_until_the_next_run(bool oneSheet)
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        var left = await AddFormulaOfFirstSheetAsync(arranged, registry);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);

        await RunJobAsync(
            arranged, SheetRequest(arranged, oneSheet ? arranged.Document.SheetDefId : null), label: 2_000m,
            during: () => ChangeRegistryAsync(arranged, registry, Now.AddMinutes(2).AddSeconds(1)), at: Now.AddMinutes(2));
        Assert.Equal(
            new[] { FirstSheet(arranged, registry), SecondSheet(arranged, registry, left) }.OrderBy(r => r.TableDefId),
            (await FormulaRegistriesAsync(arranged)).OrderBy(r => r.TableDefId));

        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 3_000m, at: Now.AddMinutes(3));
        Assert.Empty(await FormulaRegistriesAsync(arranged));
    }

    private static ChangedFormulaRegistry FirstSheet(Arranged arranged, string registry)
        => new(registry, arranged.Document.TableDefId, SheetDefId: arranged.Document.SheetDefId);

    private static ChangedFormulaRegistry SecondSheet(Arranged arranged, string registry, int table)
        => new(registry, table, SheetDefId: arranged.SecondSheetId);

    /// <summary>The first sheet gets a formula that reads the registry too. Returns the table of the second one.</summary>
    private static async Task<int> AddFormulaOfFirstSheetAsync(Arranged arranged, string registry)
    {
        await using var db = arranged.Builder.CreateContext();
        var formula = new FormulaDef(arranged.Document.TableDefId, FormulaScope.Column, $"REGCOUNT('{registry}')", ExpressionDialect.Template);
        formula.AssignColumn(arranged.Document.ColumnDefIds[1]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(
            formula.Id, await db.RegistryDefs.Where(r => r.Code == registry).Select(r => r.Id).SingleAsync(), null));
        await db.SaveChangesAsync();
        return await db.TableDefs.Where(t => t.SheetDefId == arranged.SecondSheetId).Select(t => t.Id).SingleAsync();
    }

    /// <summary>The answer for the month, the same as the one for several months.</summary>
    private static async Task<IReadOnlyList<ChangedFormulaRegistry>> FormulaRegistriesAsync(Arranged arranged)
    {
        await using var db = arranged.Builder.CreateContext();
        var (document, period) = (arranged.Document.DocumentId, arranged.Document.PeriodKey.Value);
        var one = await new MethodologyStore(db).GetCalculationFreshnessAsync(document, period, null, CancellationToken.None);
        var many = await new MethodologyStore(db).GetCalculationFreshnessManyAsync(document, [period], null, CancellationToken.None);
        Assert.Equal(one.FormulaRegistries, many[period].FormulaRegistries);
        return one.FormulaRegistries;
    }
}
