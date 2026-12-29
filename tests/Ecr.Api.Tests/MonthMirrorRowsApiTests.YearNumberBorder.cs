// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.YearNumberBorder.cs
using System.Net;
using System.Runtime.CompilerServices;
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
/// columns stay. The number of a methodology in a shared column stays:
/// <see cref="YearResultInApprovedMonthTests"/>.
/// </summary>
public sealed partial class MonthMirrorYearNumberTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    public Task An_approved_january_keeps_its_own_numbers_while_the_number_of_the_year_follows()
        => OnYearlyPageAsync(
            [],
            async (s, app, client, page) =>
            {
                await EditOctoberAsync(app, client, page, "4", 8m).ConfigureAwait(true);
                await UntilAsync(async () => (await CalculatedAsync(s, s.ColumnCodes["M1"]).ConfigureAwait(false)).Contains((Jan, s.RowKey, 12m)))
                    .ConfigureAwait(true);
                await ApproveAsync(s, 1, markIsKnown: true).ConfigureAwait(true);
                var before = await OwnCellsAsync(s, "M1").ConfigureAwait(true);
                Assert.Contains("\"ValueNumeric\":12", before, StringComparison.Ordinal);

                await EditOctoberAsync(app, client, page, "5", 10m).ConfigureAwait(true);

                await UntilAsync(async () => (await EntriesAsync(client, s, "M1").ConfigureAwait(false)).Count > 0).ConfigureAwait(true);

                // January's own number: the same row of the table, byte for byte, and a mark that it would be another one today.
                Assert.Equal(before, await OwnCellsAsync(s, "M1").ConfigureAwait(true));
                Assert.Equal((s.RowKey, FormulaError.ApprovedCode), Assert.Single(await EntriesAsync(client, s, "M1").ConfigureAwait(true)));

                // Nothing says that the number of the year, which January shows too, is another one than at the approval: the same with and without
                // a calculated column of a month. Whether it should is the owner's question; this holds what is there today.
                Assert.Empty(await EntriesAsync(client, s, "YF").ConfigureAwait(true));
                Assert.False(await MarkedAsync(client, s).ConfigureAwait(true));
            },
            beforeStart: async s =>
            {
                await AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula: false, source: "M10").ConfigureAwait(false);
                await AddFormulaOfJanuaryAsync(s, "M10").ConfigureAwait(false);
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

                await UntilAsync(async () => (await EntriesAsync(client, s, "M1").ConfigureAwait(false)).Count > 0).ConfigureAwait(true);
                Assert.DoesNotContain(await CalculatedAsync(s, s.ColumnCodes["M1"]).ConfigureAwait(true), c => c.Value is not null);
                Assert.Equal(("LATER", "#NOTCALCULATED"), Assert.Single(await EntriesAsync(client, s, "M1").ConfigureAwait(true)));
            },
            beforeStart: async s =>
            {
                await AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula: false).ConfigureAwait(false);
                await AddFormulaOfJanuaryAsync(s, "PLAIN").ConfigureAwait(false);
            });
}

public abstract partial class MonthMirrorTestsBase
{
    /// <summary>Waits until it is so. ⛔ Fails if that never comes: a test that goes on would show the state in between as the result.</summary>
    /// <param name="there">What is waited for.</param>
    /// <param name="tries">How often it is asked, five times a second.</param>
    /// <param name="state">What else the message of the failure says.</param>
    /// <param name="what">The text of <paramref name="there"/>, by the compiler.</param>
    private protected static async Task UntilAsync(
        Func<Task<bool>> there, int tries = 300, Func<Task<string>>? state = null, [CallerArgumentExpression(nameof(there))] string? what = null)
    {
        for (var i = 0; i < tries; i++)
        {
            if (await there().ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(200).ConfigureAwait(false);
        }

        Assert.Fail($"Waited {tries} times in vain for: {what}\n{(state is null ? string.Empty : await state().ConfigureAwait(false))}");
    }

    private protected static async Task EditOctoberAsync(EcrApiFactory app, HttpClient client, YearlyPage page, string value, decimal ofYear)
    {
        var s = page.S;
        var row = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(false);
        var answer = await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, row, ("M10", value))).ConfigureAwait(false);
        await ExpectNumberAsync(s, app, client, page, "YF", s.RowKey, ofYear, answer).ConfigureAwait(false);
    }

    /// <summary>The column of January holds the source * 3.</summary>
    private protected static Task AddFormulaOfJanuaryAsync(Scenario s, string source) => AddFormulaOfMonthAsync(s, "M1", source);

    /// <summary>The column of a month holds the source * 3.</summary>
    private protected static async Task AddFormulaOfMonthAsync(Scenario s, string month, string source)
    {
        await using var db = s.Builder.CreateContext();
        var formula = new FormulaDef(
            s.Doc.TableDefId, FormulaScope.Column, $"[{s.ColumnCodes[source]}] * 3", ExpressionDialect.Template);
        formula.AssignColumn(s.ColumnIds[month]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, s.Doc.TableDefId, rowKey: null, s.ColumnIds[source], filterJson: null, periodOffset: null, sortOrder: 0));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>Everything the table of values holds for a column of the document, as text.</summary>
    private protected static async Task<string> OwnCellsAsync(Scenario s, string alias)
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
    private protected static async Task<List<(string? Row, string? Code)>> EntriesAsync(HttpClient client, Scenario s, string column)
    {
        using var issues = JsonDocument.Parse(await ReadAsync(
            client, $"/api/v1/documents/{s.Doc.DocumentId}/calculation-issues?periodKey={Jan}").ConfigureAwait(false));
        var errors = issues.RootElement.GetProperty("formulaErrors");
        return errors.ValueKind == JsonValueKind.Null ? [] : [.. errors.EnumerateArray()
            .Where(e => e.GetProperty("columnCode").GetString() == s.ColumnCodes.GetValueOrDefault(column, column))
            .Select(e => (e.GetProperty("rowKey").GetString(), e.GetProperty("errorCode").GetString()))];
    }

    /// <summary>Whether the card says for January that it was calculated again after the decision.</summary>
    private protected static async Task<bool> MarkedAsync(HttpClient client, Scenario s)
    {
        using var card = JsonDocument.Parse(
            await ReadAsync(client, $"/api/v1/documents/{s.Doc.DocumentId}?periodKey={Jan}").ConfigureAwait(false));
        var sheet = Assert.Single(card.RootElement.GetProperty("sheets").EnumerateArray());
        return sheet.GetProperty("recalculatedAfterSubmission").GetBoolean() || sheet.GetProperty("recalculatedAfterInputClosed").GetBoolean();
    }
}
