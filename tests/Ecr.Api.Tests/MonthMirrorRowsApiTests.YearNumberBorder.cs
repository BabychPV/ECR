// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.YearNumberBorder.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The border of an approved month on the page of the year (owner, 22.12): a formula of the year follows, the numbers of the approved month's own
/// columns stay, and the approved month says that a number of the year is another one now. The number of a methodology in a shared column stays:
/// <see cref="YearResultInApprovedMonthTests"/>.
/// </summary>
public sealed partial class MonthMirrorRowsApiTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    public Task An_approved_january_keeps_its_own_numbers_and_says_that_a_number_of_the_year_changed()
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                await EditPlainAsync(app, client, page, "4", 8m).ConfigureAwait(true);
                await ApproveAsync(s, 1, markIsKnown: true).ConfigureAwait(true);
                await ApproveAsync(s, 11, markIsKnown: true).ConfigureAwait(true);
                var before = await OwnCellsAsync(s, "M1").ConfigureAwait(true);
                Assert.Contains("\"ValueNumeric\":12", before, StringComparison.Ordinal);
                Assert.Equal((false, false, false), await MarkedAsync(client, s).ConfigureAwait(true));

                await EditPlainAsync(app, client, page, "5", 10m).ConfigureAwait(true);

                // January's own number: the same row of the table, byte for byte, and a mark that it would be another one today.
                Assert.Equal(before, await OwnCellsAsync(s, "M1").ConfigureAwait(true));
                Assert.Equal((s.RowKey, FormulaError.ApprovedCode), Assert.Single(await EntriesAsync(client, s, "M1").ConfigureAwait(true)));
                // The number of the year followed: both approved months say so, the open one does not.
                Assert.Equal((true, false, true), await MarkedAsync(client, s).ConfigureAwait(true));

                // Returned and approved again: whoever approved it has seen the number.
                await ExpectAsync(app, HttpStatusCode.NoContent, ReopenAsync(client, s, 11)).ConfigureAwait(true);
                await ApproveNowAsync(s, 11).ConfigureAwait(true);
                Assert.Equal((true, false, false), await MarkedAsync(client, s).ConfigureAwait(true));
            },
            beforeStart: async s =>
            {
                await AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula: false).ConfigureAwait(false);
                await AddFormulaOfJanuaryAsync(s).ConfigureAwait(false);
            });

    /// <summary>
    /// A number that never existed cannot have been approved: the entry says that it was not calculated, not that the approved number stays.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    public Task A_number_that_january_never_had_is_not_called_approved()
        => OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                var answer = await ExpectAsync(
                    app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("PLAIN", "4"))).ConfigureAwait(true);
                await ExpectNumberAsync(s, app, client, page, "YF", "LATER", 8m, answer).ConfigureAwait(true);

                Assert.Empty((await CalculatedAsync(s, s.ColumnCodes["M1"]).ConfigureAwait(true)).Where(c => c.Value is not null));
                Assert.Equal(("LATER", "#NOTCALCULATED"), Assert.Single(await EntriesAsync(client, s, "M1").ConfigureAwait(true)));
            },
            beforeStart: async s =>
            {
                await AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula: false).ConfigureAwait(false);
                await AddFormulaOfJanuaryAsync(s).ConfigureAwait(false);
            });

    private static async Task EditPlainAsync(EcrApiFactory app, HttpClient client, YearlyPage page, string value, decimal ofYear)
    {
        var s = page.S;
        var version = (await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(false)).GetProperty("rowVersion").GetString();
        var answer = await ExpectAsync(
            app, HttpStatusCode.OK, page.PatchRowAsync(client, s.RowKey, version, ("PLAIN", value))).ConfigureAwait(false);
        await ExpectNumberAsync(s, app, client, page, "YF", s.RowKey, ofYear, answer).ConfigureAwait(false);
    }

    /// <summary>The column of January holds [PLAIN] * 3.</summary>
    private static async Task AddFormulaOfJanuaryAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var formula = new FormulaDef(
            s.Doc.TableDefId, FormulaScope.Column, $"[{s.ColumnCodes["PLAIN"]}] * 3", ExpressionDialect.Template);
        formula.AssignColumn(s.ColumnIds["M1"]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, s.Doc.TableDefId, rowKey: null, s.ColumnIds["PLAIN"], filterJson: null, periodOffset: null, sortOrder: 0));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>Everything the table of values holds for a column of the document, as text.</summary>
    private static async Task<string> OwnCellsAsync(Scenario s, string alias)
    {
        var (document, column) = (s.Doc.DocumentId, s.ColumnIds[alias]);
        await using var db = s.Builder.CreateContext();
        return (await db.Database.SqlQuery<string>($"""
            SELECT ISNULL((SELECT c.* FROM doc.CellValue AS c
                             JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
                             JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                            WHERE i.DocumentId = {document} AND c.ColumnDefId = {column}
                            ORDER BY c.PeriodKey, c.TableRowId FOR JSON PATH), N'') AS Value
            """).ToListAsync().ConfigureAwait(false)).Single();
    }

    /// <summary>What the list of issues of January says about a column: row and code.</summary>
    private static async Task<List<(string? Row, string? Code)>> EntriesAsync(HttpClient client, Scenario s, string alias)
    {
        using var issues = JsonDocument.Parse(await ReadAsync(
            client, $"/api/v1/documents/{s.Doc.DocumentId}/calculation-issues?periodKey={Jan}").ConfigureAwait(false));
        return [.. issues.RootElement.GetProperty("formulaErrors").EnumerateArray()
            .Where(e => e.GetProperty("columnCode").GetString() == s.ColumnCodes[alias])
            .Select(e => (e.GetProperty("rowKey").GetString(), e.GetProperty("errorCode").GetString()))];
    }

    /// <summary>Whether the card says "calculated again after the decision", for January, October and November.</summary>
    private static async Task<(bool January, bool October, bool November)> MarkedAsync(HttpClient client, Scenario s)
    {
        return (await OfAsync(Jan).ConfigureAwait(false), await OfAsync(Oct).ConfigureAwait(false), await OfAsync(202611).ConfigureAwait(false));

        async Task<bool> OfAsync(int period)
        {
            using var card = JsonDocument.Parse(
                await ReadAsync(client, $"/api/v1/documents/{s.Doc.DocumentId}?periodKey={period}").ConfigureAwait(false));
            return Assert.Single(card.RootElement.GetProperty("sheets").EnumerateArray())
                .GetProperty("recalculatedAfterSubmission").GetBoolean();
        }
    }

    private static async Task ApproveNowAsync(Scenario s, int month)
    {
        await using var db = s.Builder.CreateContext();
        var state = await db.ApprovalStates.SingleAsync(a => a.DocumentId == s.Doc.DocumentId && a.PeriodKey == 202600 + month).ConfigureAwait(false);
        state.Submit(userId: 1, DateTime.UtcNow);
        state.Approve(1, DateTime.UtcNow);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }
}
