// tests/Ecr.Infrastructure.Tests/Jobs/SourceDocumentOtherMonthsTests.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F104: in a template with a page for each month a page still has the columns of all months, and a number of October may stand on the page of
/// January. The documents that read October have to be told when it changes there, not only those that read January.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F104")]
public sealed class SourceDocumentOtherMonthsTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private static readonly DateTime Now = new(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc);
    private static readonly int[] January = [1];
    private static readonly int[] JanuaryAndOctober = [1, 10];
    private static readonly int[] JanuaryMarchAndOctober = [1, 3, 10];

    /// <summary>The own calculation of the source is asked first and carries both months; after it both months are told, each by its own job.</summary>
    /// <remarks>MUTATION: leave out the own month in the months of a page - red (the second half).</remarks>
    [Fact]
    public async Task A_change_of_the_October_column_on_the_January_page_reaches_October()
    {
        var source = await SourceAsync();

        await EditAsync(source, [source.MonthColumnDefIds[9]]);

        Assert.Equal(JanuaryAndOctober, SourceMonths(Assert.Single(await OwnAsync(source))));
        Assert.Empty(await ToldMonthsAsync(source));

        await SucceededAsync(source, JanuaryAndOctober);

        Assert.Equal(JanuaryAndOctober, await ToldMonthsAsync(source));
    }

    /// <summary>
    /// Two edits before the source is calculated, and of one of them the months are not known: the joined job does not know them either. Then
    /// every month the page has a cell for is told; the row of March was deleted by one of the edits, so it counts too.
    /// </summary>
    /// <remarks>MUTATION: ask for live rows only - red without March.</remarks>
    [Fact]
    public async Task Two_edits_with_unknown_months_reach_every_month_the_page_holds()
    {
        var source = await SourceAsync();
        await CellAsync(source, source.RowIds[0], source.MonthColumnDefIds[0]);
        await CellAsync(source, source.RowIds[0], source.MonthColumnDefIds[9]);
        await CellAsync(source, source.RowIds[1], source.MonthColumnDefIds[2]);
        await ExecAsync($"UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {source.PeriodKey.Value} AND Id = {source.RowIds[1]}");

        await EditAsync(source, [source.MonthColumnDefIds[9]]);
        await EditAsync(source, [source.ColumnDefIds[1]]);
        Assert.Null(SourceMonths(Assert.Single(await OwnAsync(source))));

        await SucceededAsync(source, months: null);

        Assert.Equal(JanuaryMarchAndOctober, await ToldMonthsAsync(source));
    }

    /// <summary>The usual page holds only its own month: nobody else is told.</summary>
    [Fact]
    public async Task A_page_with_its_own_month_only_reaches_that_month()
    {
        var source = await SourceAsync();
        await CellAsync(source, source.RowIds[0], source.MonthColumnDefIds[0]);

        await EditAsync(source, [source.MonthColumnDefIds[0]]);
        Assert.Empty(await ToldMonthsAsync(source));
        await SucceededAsync(source, months: null);

        Assert.Equal(January, await ToldMonthsAsync(source));
    }

    /// <summary>January of the source is approved, so nothing of it is calculated: the months are told at once.</summary>
    [Fact]
    public async Task An_approved_page_that_is_not_calculated_tells_both_months_at_once()
    {
        var source = await SourceAsync();
        await new SourceDependencyWorld(Sql).SetSheetAsync(source, 1, DocumentStatus.Approved);

        await EditAsync(source, [source.MonthColumnDefIds[9]]);

        Assert.Empty(await OwnAsync(source));
        Assert.Equal(JanuaryAndOctober, await ToldMonthsAsync(source));
    }

    /// <summary>In a yearly layout a number of October is written to October's own instance, so a change of January is told to January.</summary>
    [Fact]
    public async Task In_a_yearly_layout_an_instance_tells_its_own_month()
    {
        var source = await SourceAsync();
        await ExecAsync($"UPDATE cfg.TemplateVersion SET Layout = 1 WHERE Id = {source.TemplateVersionId}");
        try
        {
            await CellAsync(source, source.RowIds[0], source.MonthColumnDefIds[9]);
            await EditAsync(source, [source.MonthColumnDefIds[0]]);
            Assert.Null(SourceMonths(Assert.Single(await OwnAsync(source))));

            await SucceededAsync(source, months: null);

            Assert.Equal(January, await ToldMonthsAsync(source));
        }
        finally
        {
            await ExecAsync($"UPDATE cfg.TemplateVersion SET Layout = 0 WHERE Id = {source.TemplateVersionId}");
        }
    }

    private async Task<TestDocument> SourceAsync()
    {
        var document = await new TestDocumentBuilder(Sql.ConnectionString)
            .BuildAsync(periodKey: SourceDependencyWorld.Period(1), layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        await SourceDependencyWorld.MakeSourceAsync(Sql, document.TemplateId);
        await using var db = Sql.CreateContext();
        foreach (var period in await db.Periods.Where(p => p.ProjectId == document.ProjectId).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, Now);
        }

        await db.SaveChangesAsync();
        return document;
    }

    private async Task EditAsync(TestDocument source, HashSet<int> columns)
    {
        await using var host = NewHost();
        var jobs = Scheduler(host);
        var trigger = new CalculationTrigger(
            jobs, new PeriodStore(host.Db), new WorkflowStore(host.Db), new DocumentStore(host.Db), new DocumentSheetCopyStore(host.Db));
        await new SourceDocumentChangeHook(host.Db, jobs, trigger).OnCellsEditedAsync(
            new ChangedPeriodsDictionary
            {
                [source.DocumentId] = [source.PeriodKey.Value],
                ChangedColumns = new Dictionary<int, IReadOnlySet<int>> { [source.PeriodKey.Value] = columns },
                PersonEdit = true,
            },
            CancellationToken.None);
    }

    /// <summary>What the own calculation of the source says when it is done; <c>null</c> - it does not know which months changed.</summary>
    private async Task SucceededAsync(TestDocument source, int[]? months)
    {
        await using var host = NewHost();
        await new SourceDocumentChangeHook(host.Db, Scheduler(host)).OnSucceededAsync(
            new ChangedPeriodsDictionary
            {
                [source.DocumentId] = [source.PeriodKey.Value],
                SourceMonths = months is null
                    ? null
                    : new Dictionary<int, IReadOnlySet<int>> { [source.PeriodKey.Value] = months.ToHashSet() },
            },
            0,
            CancellationToken.None);
    }

    private Task CellAsync(TestDocument source, long rowId, int columnId) => ExecAsync(
        $"""
         INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
         VALUES ({source.PeriodKey.Value}, {rowId}, {columnId}, {source.TableDefId}, 1, 0, 0)
         """);

    private async Task ExecAsync(FormattableString statement)
    {
        await using var db = Sql.CreateContext();
        await db.Database.ExecuteSqlAsync(statement);
    }

    private static DbBackgroundJobScheduler Scheduler(Host host)
        => new(host.Queue, new QuartzJobScheduler(null, new JobProgressStore(host.Db), new SystemClock()), new JobQueueSignal());

    private Task<List<JobProgress>> OwnAsync(TestDocument source) => RowsAsync($"{nameof(IRecalculationJob)}~doc{source.DocumentId}-");

    /// <summary>The months whose readers are told: one job each.</summary>
    private async Task<int[]> ToldMonthsAsync(TestDocument source)
        => [.. (await RowsAsync($"{nameof(IRegistryImpactRecalculationJob)}~src-t{source.TemplateId}-"))
            .Select(r => JsonDocument.Parse(r.Payload!).RootElement.GetProperty("month").GetInt32())
            .Order()];

    private async Task<List<JobProgress>> RowsAsync(string prefix)
    {
        await using var db = Sql.CreateContext();
        return await db.JobProgresses.AsNoTracking().Where(p => p.TargetKey!.StartsWith(prefix)).ToListAsync();
    }

    private static int[]? SourceMonths(JobProgress row)
        => JsonDocument.Parse(row.Payload!).RootElement.TryGetProperty("sourceMonths", out var months) && months.ValueKind == JsonValueKind.Array
            ? [.. months.EnumerateArray().Select(m => m.GetInt32())]
            : null;
}
