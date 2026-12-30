using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Sheet B is marked as out of date, then something is calculated that is not the whole month: a reader pass or another sheet. Such a run takes
/// over since when the month is calculated in full (<see cref="PartialRunInheritance"/>), and that moment is older than the mark. A run of
/// sheet A must still be widened to the month, or it is newer than the mark and the old number of B counts as current.
/// </summary>
/// <remarks>Mutation proof: ask only whether the run knows a full moment, not whether it is after the mark - the partial cases are red.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "fx-registry-use-complete")]
public sealed class OtherSheetMarkAfterPartialRunTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private readonly TestDocumentBuilder _builder = new(sql.ConnectionString);

    [Theory]
    [InlineData("reader pass", null, true)]
    [InlineData("other sheet", "sheet:1", true)]
    [InlineData("whole month", ModuleProfile.DocumentInputsScope, false)]
    public async Task Only_a_full_run_after_the_mark_serves_it(string run, string? scope, bool widened)
    {
        var document = await _builder.BuildAsync();
        var sheetB = await SecondSheetAsync(document);
        var start = DateTime.UtcNow.AddHours(-3);
        var before = await RunAsync(document, start, ModuleProfile.DocumentInputsScope, previous: null);
        await using var db = _builder.CreateContext();
        Assert.Equal(1, await OutOfDateMarks.MarkAsync(
            db, new TestClock(start.AddHours(1)), document.ProjectId,
            [new OutOfDateMarks.SheetMonth(document.DocumentId, document.PeriodKey.Value, sheetB)], CellChangeOrigins.MethodologyPublished, default));
        Assert.True(await WidenedAsync(db, document));

        await RunAsync(document, start.AddHours(2), scope, before);

        Assert.True(widened == await WidenedAsync(db, document), run);
    }

    /// <summary>
    /// A year of one sheet goes month by month. What the step of a month has marked on the sheets that read it stays there, but no later step calculates that
    /// month again: it must not make the rest of the year a calculation of the document.
    /// </summary>
    [Fact]
    [Trait("Requirement", "F216")]
    public async Task A_mark_in_a_month_the_year_is_done_with_does_not_widen_its_next_steps()
    {
        var document = await _builder.BuildAsync();
        var sheetB = await SecondSheetAsync(document);
        var start = DateTime.UtcNow.AddHours(-3);
        await RunAsync(document, start, ModuleProfile.DocumentInputsScope, previous: null);
        await using var db = _builder.CreateContext();
        Assert.Equal(1, await OutOfDateMarks.MarkAsync(
            db, new TestClock(start.AddHours(1)), document.ProjectId,
            [new OutOfDateMarks.SheetMonth(document.DocumentId, document.PeriodKey.Value, sheetB)], CellChangeOrigins.FormulasNotWorkedOut, default));

        var step = new RecalculationRequest(document.ProjectId, document.DocumentId, null, TriggeredByUserId: 1, document.SheetDefId)
        {
            Year = document.PeriodKey.Value / 100,
        };
        Assert.True(await RecalculationJob.OtherSheetIsMarkedAsync(db, document.ProjectId, step, document.SheetDefId, CancellationToken.None));
        Assert.False(await RecalculationJob.OtherSheetIsMarkedAsync(
            db, document.ProjectId, step with { ChainDone = [document.PeriodKey.Value] }, document.SheetDefId, CancellationToken.None));
    }

    /// <summary>
    /// Sheet B reads sheet A of its own month, of the month before and of the month after. Sheet A of February has new numbers. A run of February alone marks
    /// B in February: the other months get the numbers from the job of the formulas that follows. A step of a year marks March too: nobody asks for the later
    /// months there. January reads a later month, so it gets the job in both cases.
    /// </summary>
    /// <remarks>Mutation: mark every month that reads the numbers - both cases are red.</remarks>
    [Theory]
    [InlineData(false, new[] { 202602 })]
    [InlineData(true, new[] { 202602, 202603 })]
    [Trait("Requirement", "F216")]
    public async Task Another_month_is_marked_only_when_no_job_follows_for_it(bool stepOfYear, int[] marked)
    {
        var document = await _builder.BuildAsync(periodKey: 202602);
        await _builder.AddPeriodInstanceAsync(document, new PeriodKey(202601));
        await _builder.AddPeriodInstanceAsync(document, new PeriodKey(202603));
        var sheetB = await SecondSheetAsync(document);
        await using var db = _builder.CreateContext();
        var table = await db.TableDefs.Where(t => t.SheetDefId == sheetB).Select(t => t.Id).SingleAsync();
        var column = new ColumnDef(table, EcrCode.Create("OUT"), Text("OUT"), 1, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        var formula = new FormulaDef(table, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        var ofSheetA = document.ColumnDefIds[1];
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, TableDefId, ColumnDefId, PeriodOffset, SortOrder)
            VALUES (0, {formula.Id}, 0, {document.TableDefId}, {ofSheetA}, NULL, 1),
                   (0, {formula.Id}, 3, {document.TableDefId}, {ofSheetA}, -1, 2),
                   (0, {formula.Id}, 3, {document.TableDefId}, {ofSheetA}, 1, 3);
            """);

        using var memory = new MemoryCache(new MemoryCacheOptions());
        await new ReaderMonthMarks(db, new TestClock(DateTime.UtcNow), metadata: new MetadataCache(memory, db)).OnSheetCalculatedAloneAsync(
            document.DocumentId, 202602, document.SheetDefId, [ofSheetA], laterMonths: stepOfYear, year: null, CancellationToken.None);

        var found = await db.Database.SqlQuery<int>($"""
            SELECT m.PeriodKey AS Value
              FROM aud.RowChange AS m
              JOIN cfg.TableDef AS t ON t.Id = m.TableDefId
             WHERE m.DocumentId = {document.DocumentId} AND m.Origin = {CellChangeOrigins.FormulasNotWorkedOut} AND t.SheetDefId = {sheetB}
            """).ToListAsync();
        Assert.Equal(marked, found.Order());
    }

    /// <summary>
    /// The question looks for a waiting mark of a registry among the intents. Thousands of others, a few taken by a dispatcher, as after the
    /// publication of a methodology, are not looked up one by one, also for a run of a year.
    /// </summary>
    /// <remarks>Mutation: name no index for the intents - each waiting one is looked up or the table is read. All is undone with the transaction.</remarks>
    [Fact]
    [Trait("Requirement", "fx-registry-change-month-without-run")]
    public async Task Waiting_intents_of_other_kinds_cost_the_question_next_to_nothing()
    {
        var document = await _builder.BuildAsync();
        _ = await SecondSheetAsync(document);
        await using var db = _builder.CreateContext();
        await using var undone = await db.Database.BeginTransactionAsync();
        var year = new RecalculationRequest(document.ProjectId, document.DocumentId, null, TriggeredByUserId: 1, document.SheetDefId)
        {
            Year = document.PeriodKey.Value / 100,
        };
        await AddIntentsAsync(1);
        var one = await PagesAsync();
        await AddIntentsAsync(10_000);
        var many = await PagesAsync();

        output.WriteLine($"pages of the question: 1 other intent {one}, 10,001 other intents {many}");
        Assert.True(many <= one + 200, $"1 other intent: {one} pages, 10,001: {many}");

        async Task<long> PagesAsync()
        {
            _ = await AskAsync(); // the plan is made here
            var before = await ReadAsync();
            Assert.False(await AskAsync());
            return await ReadAsync() - before;
        }

        Task<bool> AskAsync()
            => RecalculationJob.OtherSheetIsMarkedAsync(db, document.ProjectId, year, document.SheetDefId, CancellationToken.None);

        Task<long> ReadAsync()
            => db.Database.SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();

        // A dispatcher takes one at a time: a few are taken.
        Task<int> AddIntentsAsync(int count)
            => db.Database.ExecuteSqlAsync(
                $"""
                INSERT itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts, ClaimedUntil)
                SELECT {RecalcIntents.MethodologyDocument}, CONCAT(N'f398-', NEWID()), REPLICATE(N'x', 400), SYSUTCDATETIME(), SYSUTCDATETIME(), 0,
                       CASE WHEN n.value % 2000 = 0 THEN DATEADD(minute, 2, SYSUTCDATETIME()) END
                  FROM (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS value FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
                """);
    }

    private static Task<bool> WidenedAsync(EcrDbContext db, TestDocument document)
        => RecalculationJob.OtherSheetIsMarkedAsync(
            db, document.ProjectId,
            new RecalculationRequest(document.ProjectId, document.DocumentId, document.PeriodKey.Value, TriggeredByUserId: 1, document.SheetDefId),
            document.SheetDefId, CancellationToken.None);

    private async Task<long> RunAsync(TestDocument document, DateTime start, string? scope, long? previous)
    {
        await using var db = _builder.CreateContext();
        await db.CalculationRuns.Where(r => r.Id == previous)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, CalculationRun.SupersededStatus));
        var profile = scope is null ? null : string.Create(CultureInfo.InvariantCulture, $$"""{"modules":[],"inputsScope":"{{scope}}"}""");
        var run = new CalculationRun(document.ProjectId, document.PeriodKey.Value, null, start, document.DocumentId);
        run.Complete("Succeeded", start.AddMinutes(1), profile, null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        await PartialRunInheritance.ApplyAsync(
            db, run.Id, previous, partial: scope != ModuleProfile.DocumentInputsScope, inputsWatermark: null, sourceState: null, default);
        return run.Id;
    }

    private async Task<int> SecondSheetAsync(TestDocument document)
    {
        await using var db = _builder.CreateContext();
        var sheet = new SheetDef(document.TemplateVersionId, EcrCode.Create("SB"), Text("Sheet B"), 2);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("TB"), Text("Table B"), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var instance = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, default);
        db.TableInstances.Add(new TableInstance(document.PeriodKey, instance, document.DocumentId, table.Id, DateTime.UtcNow));
        await db.SaveChangesAsync();
        return sheet.Id;
    }

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
