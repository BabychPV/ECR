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

public sealed partial class MonthMirrorRowsApiTests
{
    /// <summary>
    /// A row added on the page of the year gets its number of the year, whether January is approved or not. The number is kept in January.
    /// Without it the person sees an empty cell, and nobody tells why.
    /// </summary>
    /// <param name="approved">January is approved before the row is added.</param>
    /// <param name="registry">The formula reads a registry too.</param>
    /// <param name="asPage">The button of the page: an empty row first, then an edit of the row that is there; otherwise a pasted row.</param>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-late-row-year-number-missing")]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public Task A_row_added_on_the_page_of_the_year_gets_its_number_of_the_year(bool approved, bool registry, bool asPage)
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

                var expected = (Period: Jan, Row: "LATER", Value: (decimal?)8m);
                var numbers = await CalculatedAsync(s, Formula).ConfigureAwait(true);
                for (var i = 0; i < 100 && !numbers.Contains(expected); i++)
                {
                    await Task.Delay(200).ConfigureAwait(true);
                    numbers = await CalculatedAsync(s, Formula).ConfigureAwait(true);
                }

                Assert.True(
                    numbers.Contains(expected),
                    $"numbers: {string.Join("; ", numbers)}\nanswer: {answer}\n{await StateAsync(s).ConfigureAwait(true)}"
                    + $"\npage: {await RowOnPageAsync(client, page, "LATER").ConfigureAwait(true)}\nserver: {app.ErrorsText}");
            },
            beforeStart: s => AddYearFormulaAsync(s, Formula, registry));
    }

    private static async Task<JsonElement> RowOnPageAsync(HttpClient client, YearlyPage page, string rowKey)
        => JsonDocument.Parse(await ReadAsync(
                client, $"/api/v1/documents/{page.S.Doc.DocumentId}/tables/{page.TableInstanceId}?periodKey={Jan}").ConfigureAwait(false))
            .RootElement.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("rowKey").GetString() == rowKey);

    /// <summary>The jobs and the errors of the document, for the message of a failure.</summary>
    private static async Task<string> StateAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        var id = s.Doc.DocumentId;
        var jobs = await db.Database.SqlQuery<string>($"""
            SELECT CONCAT(JobCode, ' ', State, ' ', TargetKey, ' ', Message, ' ', Error, ' ', LEFT(Payload, 600)) AS Value
              FROM itg.JobProgress WHERE DocumentId = {id} OR TargetKey LIKE CONCAT('%doc', {id}, '-%')
            """).ToListAsync().ConfigureAwait(false);
        var errors = await db.FormulaErrors.AsNoTracking().Where(e => e.DocumentId == id)
            .Select(e => $"{e.RowKey} {e.Kind} {e.ErrorCode}").ToListAsync().ConfigureAwait(false);
        return $"jobs: {string.Join("\n      ", jobs)}\nerrors: {string.Join("; ", errors)}";
    }

    /// <summary>A column of the year with [PLAIN] * 2, on request with a factor that reads a registry and is always 1.</summary>
    private static async Task AddYearFormulaAsync(Scenario s, string code, bool readsRegistry)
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
            s.Doc.TableDefId, FormulaScope.Column, $"[{s.ColumnCodes["PLAIN"]}] * 2{factor}", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.FormulaDependencies.Add(FormulaDependency.ForFormula(
            formula.Id, dependsOnKind: 0, s.Doc.TableDefId, rowKey: null, s.ColumnIds["PLAIN"], filterJson: null, periodOffset: null, sortOrder: 0));
        if (readsRegistry)
        {
            db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registry.Id, null));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    /// <summary>The calculated cells of a column in all months of the document, the empty ones too: the rule counts them all.</summary>
    private static async Task<List<(int Period, string Row, decimal? Value)>> CalculatedAsync(Scenario s, string code)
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
