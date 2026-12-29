// tests/Ecr.Api.Tests/MonthMirrorRowsApiTests.LateRowYearNumber.cs
using System.Net;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class MonthMirrorLateRowsTests
{
    /// <summary>
    /// A row added on the page of the year gets its number of the year, whether January is approved or not. The number is kept in January.
    /// Without it the person sees an empty cell, and nobody tells why.
    /// </summary>
    /// <param name="approved">January is approved before the row is added.</param>
    /// <param name="registry">The formula reads a registry too.</param>
    /// <param name="asPage">The button of the page: an empty row first, then an edit of the row that is there; otherwise a pasted row.</param>
    /// <param name="monthFormula">Another formula writes a column of a month: the numbers of the year must not depend on it.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, true)]
    public Task A_row_added_on_the_page_of_the_year_gets_its_number_of_the_year(bool approved, bool registry, bool asPage, bool monthFormula)
    {
        const string Formula = "YF";
        return OnYearlyPageAsync(
            approved ? [1] : [],
            async (s, app, client, page) =>
            {
                string answer;
                if (asPage)
                {
                    await ExpectAsync(app, HttpStatusCode.Created, page.PostRowAsync(client, "LATER")).ConfigureAwait(true);
                    var version = (await RowOnPageAsync(client, page, "LATER").ConfigureAwait(true)).GetProperty("rowVersion").GetString();
                    answer = await ExpectAsync(
                        app, HttpStatusCode.OK, page.PatchRowAsync(client, "LATER", version, ("PLAIN", "4"))).ConfigureAwait(true);
                }
                else
                {
                    answer = await ExpectAsync(
                        app, HttpStatusCode.OK, page.PatchNewRowAsync(client, "LATER", ("PLAIN", "4"))).ConfigureAwait(true);
                }

                await ExpectNumberAsync(s, app, client, page, Formula, "LATER", 8m, answer).ConfigureAwait(true);
            },
            beforeStart: s => AddYearFormulaAsync(s, Formula, registry, monthFormula));
    }

    /// <summary>
    /// October stays editable while January is approved. The number of the year made of it has to follow: otherwise the page shows a new input next
    /// to the old number. (A typed value of the whole year is refused here: an approved month shows it.)
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    public Task An_edit_of_october_with_january_approved_renews_the_number_of_the_year()
        => OnYearlyPageAsync(
            [1],
            async (s, app, client, page) =>
            {
                var row = await RowOnPageAsync(client, page, s.RowKey).ConfigureAwait(true);
                var answer = await ExpectAsync(app, HttpStatusCode.OK, page.PatchSeenRowAsync(client, row, ("M10", "5"))).ConfigureAwait(true);
                await ExpectNumberAsync(s, app, client, page, "YF", s.RowKey, 10m, answer).ConfigureAwait(true);
                // As in a template with a calculated column of a month (YearNumberBorder): January does not say that the number is another one.
                Assert.False(await MarkedAsync(client, s).ConfigureAwait(true));
            },
            beforeStart: s => AddYearFormulaAsync(s, "YF", readsRegistry: false, monthFormula: false, source: "M10"));
}

public abstract partial class MonthMirrorTestsBase
{
    private protected static async Task ExpectNumberAsync(
        Scenario s, EcrApiFactory app, HttpClient client, YearlyPage page, string formula, string rowKey, decimal value, string answer)
    {
        var expected = (Period: Jan, Row: rowKey, Value: (decimal?)value);
        var numbers = await CalculatedAsync(s, formula).ConfigureAwait(false);
        for (var i = 0; i < 100 && !numbers.Contains(expected); i++)
        {
            await Task.Delay(200).ConfigureAwait(false);
            numbers = await CalculatedAsync(s, formula).ConfigureAwait(false);
        }

        Assert.True(
            numbers.Contains(expected),
            $"numbers: {string.Join("; ", numbers)}\nanswer: {answer}\n{await StateAsync(s).ConfigureAwait(false)}"
            + $"\npage: {await RowOnPageAsync(client, page, rowKey).ConfigureAwait(false)}\nserver: {app.ErrorsText}");
    }

    private protected static async Task<JsonElement> RowOnPageAsync(HttpClient client, YearlyPage page, string rowKey)
        => JsonDocument.Parse(await ReadAsync(
                client, $"/api/v1/documents/{page.S.Doc.DocumentId}/tables/{page.TableInstanceId}?periodKey={Jan}").ConfigureAwait(false))
            .RootElement.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("rowKey").GetString() == rowKey);

    /// <summary>The jobs of the document and of its project and the errors of the document, for the message of a failure.</summary>
    private protected static async Task<string> StateAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var id = s.Doc.DocumentId;
        var jobs = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(JobId, ' ', State, ' ', TargetKey, ' ', Message, ' ', Error, ' ', LEFT(Payload, 600)) AS Value
              FROM itg.JobProgress
             WHERE DocumentId = {id} OR JobId LIKE CONCAT('%doc', {id}, '-%') OR TargetKey LIKE CONCAT('%doc', {id}, '-%')
                OR JobId LIKE CONCAT('%~project', {s.Doc.ProjectId}, '-%') OR TargetKey LIKE CONCAT('%~project', {s.Doc.ProjectId}, '-%')
            """).ToListAsync().ConfigureAwait(false);
        var errors = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == id)
            .Select(e => $"{e.RowKey} {e.Kind} {e.ErrorCode}").ToListAsync().ConfigureAwait(false);
        return $"jobs: {string.Join("\n      ", jobs)}\nerrors: {string.Join("; ", errors)}";
    }

    /// <summary>A column of the year with the source * 2, on request with a factor that reads a registry and is always 1.</summary>
    private protected static async Task AddYearFormulaAsync(Scenario s, string code, bool readsRegistry, bool monthFormula, string source = "PLAIN")
    {
        static LocalizedText Name(string text) => new(new Dictionary<string, string> { ["en"] = text });

        await using var db = s.Builder.CreateContext();
        var registry = new RegistryDef(EcrCode.Create($"LR{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name("Registry"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        var column = new ColumnDef(s.Doc.TableDefId, EcrCode.Create(code), Name(code), 90, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var factor = readsRegistry ? $" * IFERROR(REGCOUNT('{registry.Code}', 1 = 1) * 0 + 1, 1)" : string.Empty;
        var formula = new FormulaDef(
            s.Doc.TableDefId, FormulaScope.Column, $"[{s.ColumnCodes[source]}] * 2{factor}", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, s.Doc.TableDefId, rowKey: null, s.ColumnIds[source], filterJson: null, periodOffset: null, sortOrder: 0));
        if (monthFormula)
        {
            var ofMonth = new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, "1 + 1", ExpressionDialect.Template);
            ofMonth.AssignColumn(s.ColumnIds["M12"]);
            db.FormulaDefs.Add(ofMonth);
        }

        if (readsRegistry)
        {
            db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The calculated cells of a column in all months of the document, the empty ones too: the rule counts them all.</summary>
    private protected static async Task<List<(int Period, string Row, decimal? Value)>> CalculatedAsync(Scenario s, string code)
    {
        await using var db = s.Builder.CreateContext();
        var found = await (
                from cell in db.CellValues.AsNoTracking()
                join column in db.ColumnDefs.AsNoTracking() on cell.ColumnDefId equals column.Id
                join row in db.TableRows.AsNoTracking()
                    on new { P = cell.PeriodKeyValue, R = cell.TableRowId } equals new { P = row.PeriodKeyValue, R = row.Id }
                where column.TableDefId == s.Doc.TableDefId && column.Code == code && cell.IsCalculated
                select new { cell.PeriodKeyValue, row.RowKeyValue, cell.ValueNumeric })
            .ToListAsync().ConfigureAwait(false);
        return [.. found.Select(f => (f.PeriodKeyValue, f.RowKeyValue, f.ValueNumeric))];
    }
}
