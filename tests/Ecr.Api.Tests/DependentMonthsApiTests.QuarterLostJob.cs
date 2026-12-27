// tests/Ecr.Api.Tests/DependentMonthsApiTests.QuarterLostJob.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A project of quarters whose template has the year layout: every quarter keeps its own copy of the tables, so a number of the second quarter is
/// calculated and submitted in the second quarter, and what happened to the first one says nothing about it.
/// </summary>
public sealed partial class DependentMonthsApiTests
{
    private const int SecondQuarter = 209902;

    /// <summary>
    /// The second sheet reads a formula of the first one. The job of that formula is lost in a quarter: the second sheet of the same quarter is not submitted
    /// with the old number, and the same sheet of another quarter is.
    /// </summary>
    /// <param name="lost">Quarter whose job was lost.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "C06")]
    [InlineData(SecondQuarter)]
    [InlineData(Anchor)]
    public async Task A_sheet_of_a_quarter_waits_for_the_numbers_of_its_own_quarter_only(int lost)
    {
        var s = await ArrangeAsync(rows: 1).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, []).ConfigureAwait(true);
        var instances = new Dictionary<int, TestPeriodInstance>
        {
            [Anchor] = await s.Builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(Anchor)).ConfigureAwait(true),
            [SecondQuarter] = await s.Builder.AddPeriodInstanceAsync(s.Doc, new PeriodKey(SecondQuarter)).ConfigureAwait(true),
        };
        var reader = await AddReaderOfQuartersAsync(s).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<FailedFormulaJobMarks>()
                .OnNotDoneAsync(
                    "lost",
                    JsonSerializer.Serialize(new FormulaRecalculationRequest(
                        instances[lost].TableInstanceId, lost, [new DirtyCell(instances[lost].RowIds[0], s.ColumnIds[Fuel])])),
                    CancellationToken.None)
                .ConfigureAwait(true);
        }

        await using (var db = s.Builder.CreateContext())
        {
            Assert.Equal(
                [lost],
                await db.Database.SqlQuery<int>($"""
                    SELECT DISTINCT PeriodKey AS [Value] FROM aud.RowChange
                     WHERE DocumentId = {s.Doc.DocumentId} AND Origin = {CellChangeOrigins.FormulasNotWorkedOut}
                    """).ToListAsync().ConfigureAwait(true));
        }

        using var answer = await client.PostAsJsonAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}/submit", UriKind.Relative),
            new { sheetDefId = reader, periodKey = SecondQuarter, acknowledgeWarnings = true }).ConfigureAwait(true);
        var text = await answer.Content.ReadAsStringAsync().ConfigureAwait(true);

        Assert.True(
            answer.StatusCode == (lost == SecondQuarter ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.NoContent),
            $"quarter 2 after a lost job of {lost}: {answer.StatusCode}: {text}\n{app.ErrorsText}");
    }

    /// <summary>
    /// Makes the project one of quarters, FREE = FUEL * 2 in the table of the scenario, and a second sheet in both quarters with a formula that reads FREE.
    /// </summary>
    /// <returns>The second sheet.</returns>
    private async Task<int> AddReaderOfQuartersAsync(Scenario s)
    {
        await using var db = s.Builder.CreateContext();
        Assert.Equal(1, await db.Projects.Where(p => p.Id == s.Doc.ProjectId)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, PeriodKind.Quarterly)).ConfigureAwait(false));
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.ColumnDef SET IsMonthColumn = 0, MonthNumber = NULL WHERE TableDefId = {s.Doc.TableDefId}").ConfigureAwait(false);

        static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var sheet = new SheetDef(s.Doc.TemplateVersionId, EcrCode.Create($"SHQ{tag}"), Text("Reader of quarters"), 2);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var table = new TableDef(sheet.Id, EcrCode.Create($"TBQ{tag}"), Text("Reader of quarters"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var column = new ColumnDef(table.Id, EcrCode.Create($"RQ{tag}"), Text("Reader"), 1, CellDataType.Decimal);
        var row = new RowDef(table.Id, RowKey.Create("ONE"), 1, Text("One"), RowKind.Item);
        db.ColumnDefs.Add(column);
        db.RowDefs.Add(row);
        db.DocumentSheets.Add(new DocumentSheet(s.Doc.DocumentId, sheet.Id));
        await db.SaveChangesAsync().ConfigureAwait(false);

        var doubled = new FormulaDef(s.Doc.TableDefId, FormulaScope.Column, $"[{s.ColumnCodes[Fuel]}] * 2", ExpressionDialect.Template);
        doubled.AssignColumn(s.ColumnIds[Free]);
        var reads = new FormulaDef(table.Id, FormulaScope.Column, "1", ExpressionDialect.Template);
        reads.AssignColumn(column.Id);
        db.FormulaDefs.AddRange(doubled, reads);
        await db.SaveChangesAsync().ConfigureAwait(false);
        foreach (var (formula, read) in new[] { (doubled.Id, Fuel), (reads.Id, Free) })
        {
            db.FormulaDependencies.Add(FormulaDependency.ForFormula(
                formula, dependsOnKind: 0, s.Doc.TableDefId, rowKey: null, s.ColumnIds[read], filterJson: null, periodOffset: null, sortOrder: 0));
        }

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 2, CancellationToken.None).ConfigureAwait(false);
        var first = await loader.ReserveIdsAsync("doc.TableRowSeq", 2, CancellationToken.None).ConfigureAwait(false);
        foreach (var (quarter, i) in new[] { (Anchor, 0), (SecondQuarter, 1) })
        {
            db.TableInstances.Add(new TableInstance(new PeriodKey(quarter), instance + i, s.Doc.DocumentId, table.Id, Now));
            db.TableRows.Add(new TableRow(new PeriodKey(quarter), first + i, instance + i, RowKey.Create("ONE"), 1, Now, row.Id));
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        return sheet.Id;
    }
}
