// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.SharedNumberOrder.cs
using System.Net;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-shared-number-of-approved-months: a submission calculates its own sheet and reads what the other sheets hold. So the order of the submissions
/// says which number of another sheet was approved.
/// </summary>
public sealed partial class MonthMirrorRowsApiTests
{
    private const string RateColumn = "RATE";
    private const string RateRow = "RATEROW";

    /// <summary>
    /// The number is (January + October) * the rate of another sheet, and the rate is one more than the entries of a registry: 10. The registry gets an
    /// entry, then January of both sheets is submitted, and January of the number is approved. October becomes 7.
    /// </summary>
    /// <param name="first">
    /// What makes the rate 2 before the number is submitted: the submission of its own sheet, or a calculation of everything after the submission of the
    /// number was refused. The number is 20, it is approved with the rate 2, and follows October. With nothing the submission is refused, as the number
    /// is one of an old rate; but an approval from before there was such a refusal has the 10, though the rate was 2 soon: it stays and has its mark.
    /// </param>
    /// <param name="approvedWith">The number January is approved with.</param>
    /// <param name="expected">The number after the edit of October.</param>
    [Theory(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Kept)]
    [InlineData("nothing", 10, 10)]
    [InlineData("the sheet of the rate", 20, 24)]
    [InlineData("everything", 20, 24)]
    public Task The_rate_of_another_sheet_is_the_approved_one_only_if_the_number_was_calculated_with_it(string first, int approvedWith, int expected)
    {
        var (rateSheet, registry, registryCode) = (0, 0, string.Empty);
        return OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                await TypeAsync(app, client, page, ("M1", "5"), ("M10", "5")).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                Assert.Equal(10m, await SharedAsync(client, page).ConfigureAwait(false));

                await AddEntryAsync(app, client, registry, registryCode).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                Assert.Equal(1m, await RateAsync(s).ConfigureAwait(false));
                if (first == "the sheet of the rate")
                {
                    await SubmitJanuaryAsync(client, s, rateSheet).ConfigureAwait(false);
                    await SubmitJanuaryAsync(client, s, s.Doc.SheetDefId).ConfigureAwait(false);
                }
                else
                {
                    var (status, text) = await TriedToSubmitJanuaryAsync(client, s, s.Doc.SheetDefId).ConfigureAwait(false);
                    Assert.True(
                        status == HttpStatusCode.UnprocessableEntity && text.Contains("err.ECR-SUB-4221.staleSources", StringComparison.Ordinal), $"{(int)status}: {text}");
                    if (first == "everything")
                    {
                        await CalculateAllAsync(app, client, page).ConfigureAwait(false);
                        await SubmitJanuaryAsync(client, s, s.Doc.SheetDefId).ConfigureAwait(false);
                    }
                    else
                    {
                        await ApproveNowAsync(s, 1).ConfigureAwait(false);
                    }

                    await SubmitJanuaryAsync(client, s, rateSheet).ConfigureAwait(false);
                }

                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                Assert.Equal(((decimal?)2m, (decimal?)approvedWith), (await RateAsync(s).ConfigureAwait(false), await SharedAsync(client, page).ConfigureAwait(false)));
                if (first != "nothing")
                {
                    await ExpectAsync(
                        app, HttpStatusCode.NoContent,
                        WorkflowStepAsync(client, s, "approve", new { sheetDefId = s.Doc.SheetDefId, periodKey = Jan, approved = true })).ConfigureAwait(false);

                    // Nobody waits here for the minutes a calculation may have begun before the moment of its submission.
                    await using var db = s.Builder.CreateContext();
                    await db.Database.ExecuteSqlAsync($"""
                        UPDATE wf.ApprovalState SET SubmittedAt = DATEADD(MINUTE, 10, SubmittedAt), ApprovedAt = DATEADD(MINUTE, 11, ApprovedAt)
                         WHERE DocumentId = {s.Doc.DocumentId} AND SheetDefId = {s.Doc.SheetDefId} AND PeriodKey = {Jan};
                        """).ConfigureAwait(false);
                }

                await TypeAsync(app, client, page, ("M10", "7")).ConfigureAwait(false);
                await AfterTheMoveAsync(client, page).ConfigureAwait(false);
                await CalculateAllAsync(app, client, page).ConfigureAwait(false);

                var shown = await SharedAsync(client, page).ConfigureAwait(false);
                var entries = await EntriesAsync(client, s, SharedNumber).ConfigureAwait(false);
                var seen = $"January was approved with {approvedWith} and shows {shown}; its issues: [{string.Join(", ", entries)}]. ";
                output.WriteLine("SHARED-FACT " + seen);
                Assert.True(shown == expected, $"{seen}Expected {expected}. {await StateAsync(s).ConfigureAwait(false)}");
                Assert.Equal(expected == approvedWith ? [FormulaError.YearApprovedCode] : [], entries.Select(e => e.Code));
            },
            beforeStart: async s => (rateSheet, registry, registryCode) = await RateOnAnotherSheetAsync(s).ConfigureAwait(false));
    }

    /// <summary>A second sheet with the rate, and the shared number (January + October) * rate on the sheet of the scenario.</summary>
    /// <returns>The second sheet, and the registry the rate counts.</returns>
    private async Task<(int SheetDefId, int RegistryId, string RegistryCode)> RateOnAnotherSheetAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var sheet = new SheetDef(s.Doc.TemplateVersionId, EcrCode.Create($"RATES{Guid.NewGuid():N}"[..14].ToUpperInvariant()), InEnglish("Rates"), 91);
        var registry = new RegistryDef(EcrCode.Create($"RT{Guid.NewGuid():N}"[..12].ToUpperInvariant()), InEnglish("Rates"), isTemporal: false);
        db.SheetDefs.Add(sheet);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.DocumentSheets.Add(new DocumentSheet(s.Doc.DocumentId, sheet.Id));
        await db.SaveChangesAsync().ConfigureAwait(false);
        var rate = await AddTableAsync(s, sheet.Id, "RATET", RateColumn, CellDataType.Formula, [(RateRow, null)]).ConfigureAwait(false);
        var table = await db.ColumnDefs.Where(c => c.Id == rate).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        var formula = new FormulaDef(table, FormulaScope.Column, $"1 + REGCOUNT('{registry.Code}', 1 = 1)", ExpressionDialect.Template);
        formula.AssignColumn(rate);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));

        await AddYearFormulaAsync(s, SharedNumber, readsRegistry: false, monthFormula: false, source: "M10").ConfigureAwait(false);
        await SetFormulaAsync(
            db, s, s.Doc.TemplateVersionId, SharedNumber,
            $"([{s.ColumnCodes["M1"]}] + [{s.ColumnCodes["M10"]}]) * [{sheet.Code}].[RATET].[{RateRow}].[{RateColumn}]", [new("M1"), new("M10")]).ConfigureAwait(false);
        var number = await db.FormulaDefs
            .Where(f => db.ColumnDefs.Any(c => c.Id == f.ColumnDefId && c.TableDefId == s.Doc.TableDefId && c.Code == SharedNumber))
            .Select(f => f.Id).SingleAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            number, dependsOnKind: 0, table, RateRow, rate, filterJson: null, periodOffset: null, sortOrder: 9));

        // The registry is older than the calculations of the test, and younger than the document.
        await db.Database.ExecuteSqlAsync($"""
            UPDATE doc.Document SET CreatedAt = DATEADD(HOUR, -2, CreatedAt) WHERE Id = {s.Doc.DocumentId};
            UPDATE cfg.RegistryDef SET DataChangedAt = DATEADD(HOUR, -1, SYSUTCDATETIME()) WHERE Id = {registry.Id};
            """).ConfigureAwait(false);
        var role = await db.RoleAssignments.Where(a => db.Users.Any(u => u.Id == a.UserId && u.UserName == s.UserName))
            .Select(a => a.RoleId).SingleAsync().ConfigureAwait(false);
        db.RolePermissions.AddRange(
            new RolePermission(role, "Registry.View"), new RolePermission(role, "Registry.EditData"), new RolePermission(role, "Calculation.Recalculate"));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return (sheet.Id, registry.Id, registry.Code);
    }

    private static async Task<decimal?> RateAsync(Scenario s) => (await StoredInJanuaryAsync(s, RateColumn).ConfigureAwait(false))[RateRow];

    /// <summary>January of a sheet is submitted. A job of the registry may still set its marks; until it ends nobody can submit.</summary>
    private static async Task SubmitJanuaryAsync(HttpClient client, Scenario s, int sheetDefId)
    {
        var (status, text) = await TriedToSubmitJanuaryAsync(client, s, sheetDefId).ConfigureAwait(false);
        Assert.True(status == HttpStatusCode.NoContent, $"{(int)status}: {text} {await StateAsync(s).ConfigureAwait(false)}");
    }

    private static async Task<(HttpStatusCode Status, string Text)> TriedToSubmitJanuaryAsync(HttpClient client, Scenario s, int sheetDefId)
    {
        var (status, text) = (default(HttpStatusCode), string.Empty);
        await UntilAsync(async () =>
        {
            using var answer = await WorkflowStepAsync(
                client, s, "submit", new { sheetDefId, periodKey = Jan, acknowledgeWarnings = true }).ConfigureAwait(false);
            (status, text) = (answer.StatusCode, await answer.Content.ReadAsStringAsync().ConfigureAwait(false));
            return !text.Contains("ownRecalculationPending", StringComparison.Ordinal);
        }).ConfigureAwait(false);
        return (status, text);
    }
}
