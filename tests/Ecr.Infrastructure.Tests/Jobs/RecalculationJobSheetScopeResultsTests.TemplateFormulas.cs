using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// fx-registry-use-complete: a run that did not calculate every template formula of the month must not hide a registry change from the
/// formulas it left out.
/// </summary>
/// <remarks>
/// Needs <c>calc.CalculationRun.FullAsOfUtc</c>. Mutation proof: in <c>RecalculationJob</c> leave the column empty for a partial
/// run - every "stays" case is red.
/// </remarks>
public sealed partial class RecalculationJobSheetScopeResultsTests
{
    /// <summary>What the second run calculates; the formula that reads the registry is on the second sheet.</summary>
    public enum SecondRun
    {
        /// <summary>The whole document, no approved sheet: everything is calculated.</summary>
        WholeDocument,

        /// <summary>The whole document, the second sheet is approved: only the draft is calculated.</summary>
        SecondSheetApproved,

        /// <summary>The whole document, the first sheet is approved: the sheet of the formula is calculated.</summary>
        FirstSheetApproved,

        /// <summary>The first sheet only.</summary>
        FirstSheetOnly,

        /// <summary>The second sheet only: the one of the formula.</summary>
        SecondSheetOnly,

        /// <summary>All sheets of the named month are approved: the run is refused.</summary>
        AllSheetsApproved,
    }

    /// <summary>The mark goes away only after a run that calculated the formula.</summary>
    [Theory]
    [InlineData(SecondRun.WholeDocument, false)]
    [InlineData(SecondRun.SecondSheetApproved, true)]
    [InlineData(SecondRun.FirstSheetApproved, false)]
    [InlineData(SecondRun.FirstSheetOnly, true)]
    [InlineData(SecondRun.SecondSheetOnly, false)]
    [InlineData(SecondRun.AllSheetsApproved, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-use-complete")]
    public async Task Registry_change_stays_visible_until_the_formula_is_calculated(SecondRun second, bool stays)
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        Assert.Empty(await ChangedRegistriesAsync(arranged));

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        Assert.Equal([registry], await ChangedRegistriesAsync(arranged));
        if (second is SecondRun.SecondSheetApproved or SecondRun.AllSheetsApproved)
        {
            await SubmitSecondSheetAsync(arranged);
        }

        if (second is SecondRun.AllSheetsApproved or SecondRun.FirstSheetApproved)
        {
            await SubmitSheetAsync(arranged, arranged.Document.SheetDefId);
        }

        var request = SheetRequest(arranged, second switch
        {
            SecondRun.FirstSheetOnly => arranged.Document.SheetDefId,
            SecondRun.SecondSheetOnly => arranged.SecondSheetId,
            _ => null,
        });
        var refused = await Record.ExceptionAsync(() => RunJobAsync(arranged, request, label: 2_000m, at: Now.AddMinutes(2)));

        Assert.Equal(second == SecondRun.AllSheetsApproved, refused is not null);
        Assert.Equal(stays ? [registry] : [], await ChangedRegistriesAsync(arranged));
    }

    /// <summary>
    /// The sheet was approved during the run, then returned and approved again: the run left it out, whatever the state says now.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-use-complete")]
    public async Task Sheet_approved_again_after_the_run_that_left_it_out_stays_marked()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        await SubmitSecondSheetAsync(arranged);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 2_000m, at: Now.AddMinutes(2));

        var (document, period) = (arranged.Document.DocumentId, arranged.Document.PeriodKey.Value);
        await using (var db = arranged.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO wf.ApprovalEvent (DocumentId, SheetDefId, PeriodKey, FromStatus, ToStatus, Action, ByUserId, At)
                VALUES ({document}, {arranged.SecondSheetId}, {period}, 1, 2, 2, 6, {Now}),
                       ({document}, {arranged.SecondSheetId}, {period}, 2, 0, 6, 6, {Now.AddMinutes(3)}),
                       ({document}, {arranged.SecondSheetId}, {period}, 1, 2, 2, 6, {Now.AddMinutes(4)});
                UPDATE wf.ApprovalState SET ApprovedAt = {Now.AddMinutes(4)}, ReopenedAt = {Now.AddMinutes(3)}, ReopenedByUserId = 6, ReopenReason = N'correction'
                 WHERE DocumentId = {document} AND SheetDefId = {arranged.SecondSheetId} AND PeriodKey = {period};
                """);
        }

        Assert.Equal([registry], await ChangedRegistriesAsync(arranged));
    }

    /// <summary>Partial runs in a row keep the oldest moment; a full run after them clears the mark.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-use-complete")]
    public async Task Partial_runs_in_a_row_keep_the_oldest_moment()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));

        foreach (var minute in new[] { 2, 3 })
        {
            await RunJobAsync(
                arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 2_000m, at: Now.AddMinutes(minute));
            Assert.Equal([registry], await ChangedRegistriesAsync(arranged));
        }

        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 3_000m, at: Now.AddMinutes(4));
        Assert.Empty(await ChangedRegistriesAsync(arranged));
    }

    /// <summary>A partial run without an earlier one: when the other formulas were calculated is unknown, its own start counts.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-use-complete")]
    public async Task First_run_of_one_sheet_counts_from_its_own_start()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(-1));

        await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 1_000m);
        Assert.Empty(await ChangedRegistriesAsync(arranged));

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        Assert.Equal([registry], await ChangedRegistriesAsync(arranged));
    }

    /// <summary>
    /// The current run is from before the column: a full month is not marked by itself, a later change is not hidden by a partial run.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-registry-use-complete")]
    public async Task Run_from_before_the_column_counts_from_its_start()
    {
        var arranged = await ArrangeAsync(submitSecondSheet: false);
        var registry = await AddFormulaOfSecondSheetAsync(arranged);
        await RunJobAsync(arranged, SheetRequest(arranged, sheetDefId: null), label: 1_000m);
        await using (var db = arranged.Builder.CreateContext())
        {
            var full = await db.Database.ExecuteSqlAsync(
                $"UPDATE calc.CalculationRun SET FullAsOfUtc = NULL WHERE DocumentId = {arranged.Document.DocumentId} AND FullAsOfUtc = StartedAt");
            Assert.Equal(1, full);
        }

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(-1));
        Assert.Empty(await ChangedRegistriesAsync(arranged));

        await ChangeRegistryAsync(arranged, registry, Now.AddMinutes(1));
        await RunJobAsync(arranged, SheetRequest(arranged, arranged.Document.SheetDefId), label: 2_000m, at: Now.AddMinutes(2));
        Assert.Equal([registry], await ChangedRegistriesAsync(arranged));
    }

    private static async Task<string> AddFormulaOfSecondSheetAsync(Arranged arranged)
    {
        await using var db = arranged.Builder.CreateContext();
        var registry = new RegistryDef(
            EcrCode.Create($"PF{Guid.NewGuid().ToString("N")[..10].ToUpperInvariant()}"), Name("Registry"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        var table = await db.TableDefs.Where(t => t.SheetDefId == arranged.SecondSheetId).Select(t => t.Id).SingleAsync();
        var column = await db.ColumnDefs.Where(c => c.TableDefId == table).Select(c => c.Id).FirstAsync();
        var formula = new FormulaDef(table, FormulaScope.Column, $"REGCOUNT('{registry.Code}')", ExpressionDialect.Template);
        formula.AssignColumn(column);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));
        await db.SaveChangesAsync();
        return registry.Code;
    }

    private static async Task ChangeRegistryAsync(Arranged arranged, string registry, DateTime at)
    {
        await using var db = arranged.Builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"UPDATE cfg.RegistryDef SET DataChangedAt = {at} WHERE Code = {registry}");
    }

    private static async Task<IReadOnlyList<string>> ChangedRegistriesAsync(Arranged arranged)
    {
        await using var db = arranged.Builder.CreateContext();
        var freshness = await new MethodologyStore(db).GetCalculationFreshnessAsync(
            arranged.Document.DocumentId, arranged.Document.PeriodKey.Value, null, CancellationToken.None);

        // The other readers of the mark agree with the panel.
        var (document, period) = (arranged.Document.DocumentId, arranged.Document.PeriodKey.Value);
        var stale = freshness.ChangedRegistryCodes.Count > 0;
        Assert.Equal(stale, await StaleResultsByIdsQuery.Documents(db, period, [document]).AnyAsync());
        Assert.Equal(stale, await StaleResultsByIdsQuery.PeriodDocuments(db, period).AnyAsync(r => r.DocumentId == document));
        Assert.Equal(stale, await StaleResultsQuery.Documents(db, period).AnyAsync(r => r.DocumentId == document));
        return freshness.ChangedRegistryCodes;
    }
}
