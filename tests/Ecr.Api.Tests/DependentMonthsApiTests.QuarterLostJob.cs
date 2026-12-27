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
            [Anchor] = await CopyOfQuarterAsync(s, Anchor).ConfigureAwait(true),
            [SecondQuarter] = await CopyOfQuarterAsync(s, SecondQuarter).ConfigureAwait(true),
        };
        var reader = await AddReaderOfQuartersAsync(s).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await LoseTheJobAsync(app, s, instances[lost], lost).ConfigureAwait(true);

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
    /// The card and the state of the calculation give one answer about the second quarter: it is out of date when its own job was lost, and not because of
    /// the first quarter, which keeps its own copy.
    /// </summary>
    /// <param name="lost">Quarter whose job was lost.</param>
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "C06")]
    [InlineData(SecondQuarter)]
    [InlineData(Anchor)]
    public async Task The_card_and_the_state_of_the_calculation_say_the_same_about_a_quarter(int lost)
    {
        var s = await ArrangeAsync(rows: 1).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, []).ConfigureAwait(true);
        var instances = new Dictionary<int, TestPeriodInstance>
        {
            [Anchor] = await CopyOfQuarterAsync(s, Anchor).ConfigureAwait(true),
            [SecondQuarter] = await CopyOfQuarterAsync(s, SecondQuarter).ConfigureAwait(true),
        };
        await AddReaderOfQuartersAsync(s).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await LoseTheJobAsync(app, s, instances[lost], lost).ConfigureAwait(true);

        var card = await ExpectAsync(app, HttpStatusCode.OK, client.GetAsync(
            new Uri($"/api/v1/documents/{s.Doc.DocumentId}?periodKey={SecondQuarter}", UriKind.Relative))).ConfigureAwait(true);
        var status = await StatusOfQuarterAsync(app, client, s, SecondQuarter).ConfigureAwait(true);

        Assert.True(
            JsonDocument.Parse(card).RootElement.GetProperty("resultsStale").GetBoolean() == (lost == SecondQuarter), $"card of quarter 2: {card}");
        Assert.True(status.GetProperty("resultsStale").GetBoolean() == (lost == SecondQuarter), $"state of quarter 2: {status}");
    }

    /// <summary>
    /// G19: the first quarter is approved with all its sheets and the job of its formula is lost. It holds no rows of the open second quarter, so no
    /// recalculation takes the mark away: it is told as approved, not as one that may be calculated.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "G19")]
    public async Task An_approved_quarter_whose_job_was_lost_is_not_offered_for_a_recalculation()
    {
        var s = await ArrangeAsync(rows: 1).ConfigureAwait(true);
        await MakeYearTableAsync(s, TableLayoutKind.PerPeriodInstance, []).ConfigureAwait(true);
        var first = await CopyOfQuarterAsync(s, Anchor).ConfigureAwait(true);
        var reader = await AddReaderOfQuartersAsync(s).ConfigureAwait(true);
        using var app = Boot();
        using var client = await SignInAsync(app, s.Writer).ConfigureAwait(true);
        await SetStatusAsync(s, 1, DocumentStatus.Approved, at: DateTime.UtcNow).ConfigureAwait(true);
        await SetStatusAsync(s, 1, DocumentStatus.Approved, reader, at: DateTime.UtcNow).ConfigureAwait(true);
        await LoseTheJobAsync(app, s, first, Anchor).ConfigureAwait(true);

        var status = await StatusOfQuarterAsync(app, client, s, Anchor).ConfigureAwait(true);

        var month = Assert.Single(status.GetProperty("staleMonths").EnumerateArray());
        Assert.True(
            !status.GetProperty("resultsStale").GetBoolean() && !month.GetProperty("recalculable").GetBoolean()
            && month.GetProperty("lockedReason").GetString() == "approved",
            $"state of quarter 1: {status}");
    }

    private static async Task<JsonElement> StatusOfQuarterAsync(EcrApiFactory app, HttpClient client, Scenario s, int quarter)
        => JsonDocument.Parse(await ExpectAsync(app, HttpStatusCode.OK, client.GetAsync(
                new Uri($"/api/v1/documents/{s.Doc.DocumentId}/calc-status?periodKey={quarter}", UriKind.Relative))).ConfigureAwait(false))
            .RootElement;
}

public abstract partial class DependentMonthsTestsBase
{
    /// <summary>The copy of the table that the scenario already keeps for the first or the second period.</summary>
    private protected static async Task<TestPeriodInstance> CopyOfQuarterAsync(Scenario s, int quarter)
    {
        await using var db = s.Builder.CreateContext();
        var instance = await db.TableInstances.AsNoTracking()
            .Where(i => i.PeriodKeyValue == quarter && i.DocumentId == s.Doc.DocumentId && i.TableDefId == s.Doc.TableDefId)
            .Select(i => i.Id).SingleAsync().ConfigureAwait(false);
        var rows = await db.TableRows.AsNoTracking()
            .Where(r => r.PeriodKeyValue == quarter && r.TableInstanceId == instance)
            .OrderBy(r => r.Ordinal).Select(r => new { r.Id, r.RowKeyValue }).ToListAsync().ConfigureAwait(false);
        return new TestPeriodInstance(new PeriodKey(quarter), instance, [.. rows.Select(r => r.Id)], [.. rows.Select(r => r.RowKeyValue)]);
    }

    private protected static async Task LoseTheJobAsync(EcrApiFactory app, Scenario s, TestPeriodInstance instance, int quarter)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<FailedFormulaJobMarks>()
            .OnNotDoneAsync(
                "lost",
                JsonSerializer.Serialize(new FormulaRecalculationRequest(
                    instance.TableInstanceId, quarter, [new DirtyCell(instance.RowIds[0], s.ColumnIds[Fuel])])),
                CancellationToken.None)
            .ConfigureAwait(false);
    }
}

public sealed partial class DependentMonthsApiTests
{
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
