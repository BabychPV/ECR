// tests/Ecr.Infrastructure.Tests/Jobs/SourceDocumentOtherMonthsTests.cs
using System.Data.Common;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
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
public sealed partial class SourceDocumentOtherMonthsTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    private static readonly DateTime Now = new(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc);
    private static readonly int[] January = [1];
    private static readonly int[] October = [10];
    private static readonly int[] JanuaryAndOctober = [1, 10];
    private static readonly int[] JanuaryMarchAndOctober = [1, 3, 10];

    /// <summary>One job without a month: the readers of the whole year.</summary>
    private static readonly int[] TheYear = [0];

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
    /// Two edits before the source is calculated, and one of them changes a column without a month that a person fills. October, whose column is
    /// known, is told, and so is every other month the page has a cell for; the row of March was deleted by one of the edits, so it counts too.
    /// </summary>
    /// <remarks>MUTATION: ask for live rows only in <c>HeldMonthsAsync</c> - red without March.</remarks>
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
        await CalculateAsync(source);

        Assert.Equal(JanuaryMarchAndOctober, await ToldMonthsAsync(source));
    }

    /// <summary>
    /// The person clears October on the page of January: no cell of October is left there. The edit has changed a column without a month as well,
    /// so not all its months are known, but October is.
    /// </summary>
    /// <remarks>MUTATION: drop the known months in <c>PageMonthsAsync</c> (the held ones only) - red without October.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cleared_October_is_told_though_no_cell_is_left(bool approved)
    {
        var source = await SourceAsync();
        await CellAsync(source, source.RowIds[0], source.MonthColumnDefIds[0]);
        if (approved)
        {
            // Nothing of January is calculated, the months are told at once.
            await new SourceDependencyWorld(Sql).SetSheetAsync(source, 1, DocumentStatus.Approved);
        }

        await EditAsync(source, [source.MonthColumnDefIds[9], source.ColumnDefIds[1]]);
        if (!approved)
        {
            await CalculateAsync(source);
        }

        Assert.Equal(JanuaryAndOctober, await ToldMonthsAsync(source));
    }

    /// <summary>
    /// October is cleared, and before the source is calculated another write asks for the same calculation without saying what it has changed:
    /// the months of the first are lost in the joined job. The readers of the whole year are told.
    /// </summary>
    /// <param name="bySystem">The other write is not an edit but a request by itself, as after rows were removed for good.</param>
    /// <remarks>MUTATION: do not set <c>SourceMonthsUnknown</c> in <c>RecalculationJob</c> - red: January only.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_edit_merged_with_one_without_columns_tells_the_whole_year(bool bySystem)
    {
        var source = await SourceAsync();
        await CellAsync(source, source.RowIds[0], source.MonthColumnDefIds[0]);

        await EditAsync(source, [source.MonthColumnDefIds[9]]);
        if (bySystem)
        {
            await using var host = NewHost();
            Assert.NotNull(await Trigger(host).RequestAsync(source.DocumentId, source.PeriodKey, CancellationToken.None));
        }
        else
        {
            await EditAsync(source, columns: null);
        }

        await CalculateAsync(source);

        Assert.Equal(TheYear, await ToldMonthsAsync(source));
    }

    /// <summary>
    /// The page holds all months. An edit of October also changes a total of the year, which a formula fills: two months are told. Only when a
    /// methodology of the page names the total may the change reach the others: then the year is one job.
    /// </summary>
    /// <remarks>MUTATION: <c>MethodologiesNameAsync</c> always <c>false</c> - the second row is red; always <c>true</c> - the first.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_total_of_the_year_does_not_tell_all_months_unless_a_methodology_reads_it(bool read)
    {
        var source = await SourceAsync();
        foreach (var column in source.MonthColumnDefIds)
        {
            await CellAsync(source, source.RowIds[0], column);
        }

        var total = source.ColumnDefIds[1];
        await using (var db = Sql.CreateContext())
        {
            await db.ColumnDefs.Where(c => c.Id == total).ExecuteUpdateAsync(s => s.SetProperty(c => c.DataType, CellDataType.Formula));
            if (read)
            {
                await ScriptAsync(db, source, await db.ColumnDefs.Where(c => c.Id == total).Select(c => c.Code).SingleAsync());
            }
        }

        await EditAsync(source, [source.MonthColumnDefIds[9], total]);
        await CalculateAsync(source);

        Assert.Equal(read ? TheYear : JanuaryAndOctober, await ToldMonthsAsync(source));
    }

    /// <summary>The months a page holds cannot be read, four times: nobody is forgotten, the readers of the whole year are told.</summary>
    /// <remarks>MUTATION: leave out the <c>catch</c> in <c>PageMonthsAsync</c> - red: nothing is told.</remarks>
    [Fact]
    public async Task When_the_months_of_a_page_cannot_be_read_its_readers_are_told_all_the_same()
    {
        var source = await SourceAsync();
        var refused = new HeldMonthsRefused();
        await using (var host = new Host(Sql.CreateContext(refused)))
        {
            var hook = new SourceDocumentChangeHook(host.Db, Scheduler(host));
            await hook.OnSucceededAsync(
                new ChangedPeriodsDictionary { [source.DocumentId] = [source.PeriodKey.Value] }, 0, CancellationToken.None);
            Assert.False(hook.QueueingFailed);
        }

        Assert.Equal(4, refused.Count);
        Assert.Equal(TheYear, await ToldMonthsAsync(source));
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

    /// <summary>
    /// The readers take only approved months of the source. October is approved and has no number of its own, so they read the one that stands on the
    /// page of January, and that page is still open. A person changes it there: the readers of October are told, those of January, which is not
    /// approved, are not.
    /// </summary>
    [Fact]
    [Trait("Requirement", "A22")]
    public async Task A_change_of_an_approved_October_on_the_open_page_of_January_reaches_October()
    {
        var source = await SourceAsync(DocumentSourceState.ApprovedOnly);
        await new SourceDependencyWorld(Sql).SetSheetAsync(source, 10, DocumentStatus.Approved);

        await EditAsync(source, [source.MonthColumnDefIds[9]]);

        Assert.Equal(JanuaryAndOctober, SourceMonths(Assert.Single(await OwnAsync(source))));
        await SucceededAsync(source, JanuaryAndOctober);
        Assert.Equal(October, await ToldMonthsAsync(source));
    }

    /// <summary>The page of January is calculated by hand and nobody says which months have changed: of those it holds only the approved one is told.</summary>
    [Fact]
    [Trait("Requirement", "A22")]
    public async Task A_calculation_of_the_open_page_tells_only_the_approved_month_it_holds()
    {
        var source = await SourceAsync(DocumentSourceState.ApprovedOnly);
        await new SourceDependencyWorld(Sql).SetSheetAsync(source, 10, DocumentStatus.Approved);
        await CellAsync(source, source.RowIds[0], source.MonthColumnDefIds[2]);
        await CellAsync(source, source.RowIds[0], source.MonthColumnDefIds[9]);

        await SucceededAsync(source, months: null);

        Assert.Equal(October, await ToldMonthsAsync(source));
    }

    /// <summary>What the readers do not see wakes nobody: a change of the open January, and one of October while it is not approved.</summary>
    [Theory]
    [Trait("Requirement", "A22")]
    [InlineData(1, true)]
    [InlineData(10, false)]
    public async Task A_change_of_a_month_that_is_not_approved_tells_nobody(int month, bool octoberApproved)
    {
        var source = await SourceAsync(DocumentSourceState.ApprovedOnly);
        if (octoberApproved)
        {
            await new SourceDependencyWorld(Sql).SetSheetAsync(source, 10, DocumentStatus.Approved);
        }

        await EditAsync(source, [source.MonthColumnDefIds[month - 1]]);
        Assert.Empty(await OwnAsync(source));

        await SucceededAsync(source, [month]);
        Assert.Empty(await ToldMonthsAsync(source));
    }

    private async Task<TestDocument> SourceAsync(DocumentSourceState state = DocumentSourceState.Any)
    {
        var document = await new TestDocumentBuilder(Sql.ConnectionString)
            .BuildAsync(periodKey: SourceDependencyWorld.Period(1), layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        await SourceDependencyWorld.MakeSourceAsync(Sql, document.TemplateId, state);
        await using var db = Sql.CreateContext();
        foreach (var period in await db.Periods.Where(p => p.ProjectId == document.ProjectId).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, Now);
        }

        await db.SaveChangesAsync();
        return document;
    }

    /// <summary>A person's edit; <c>null</c> - nobody says which columns it has changed.</summary>
    private async Task EditAsync(TestDocument source, HashSet<int>? columns)
    {
        await using var host = NewHost();
        await new SourceDocumentChangeHook(host.Db, Scheduler(host), Trigger(host)).OnCellsEditedAsync(
            new ChangedPeriodsDictionary
            {
                [source.DocumentId] = [source.PeriodKey.Value],
                ChangedColumns = columns is null
                    ? null
                    : new Dictionary<int, IReadOnlySet<int>> { [source.PeriodKey.Value] = columns },
                PersonEdit = true,
            },
            CancellationToken.None);
    }

    /// <summary>The own calculation of the source, with what the job in the queue says.</summary>
    private async Task CalculateAsync(TestDocument source)
    {
        var row = Assert.Single(await OwnAsync(source));
        await using var host = NewHost();
        await SourceImpactCascadeParityTests.NewJob(host.Db, new SourceDocumentChangeHook(host.Db, Scheduler(host)))
            .ExecuteAsync(
                JsonSerializer.Deserialize<RecalculationRequest>(row.Payload!, JsonSerializerOptions.Web)!,
                Substitute.For<IJobProgress>(),
                CancellationToken.None);
    }

    /// <summary>A methodology of the source's table with a script that reads this column.</summary>
    private static async Task ScriptAsync(EcrDbContext db, TestDocument source, string column)
    {
        var methodology = new Methodology(
            EcrCode.Create($"F104_{Guid.NewGuid().ToString("N")[..8]}"), new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        db.CalculationBindings.Add(new CalculationBinding(source.TableDefId, source.ColumnDefIds[2], methodology.Id, "tons", "{}"));
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Module, 1, Now, MethodologyEngine.Script);
        version.SetScript($"rows from T1; var a = row.{column}; output O1 : t = a;", [1]);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
    }

    /// <summary>Refuses the command that reads which months a page holds.</summary>
    private sealed class HeldMonthsRefused : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("cd.MonthNumber <> a.P % 100", StringComparison.Ordinal))
            {
                return ValueTask.FromResult(result);
            }

            Count++;
            throw new InvalidOperationException("The months of the page are not read.");
        }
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

    private static CalculationTrigger Trigger(Host host) => new(
        Scheduler(host), new PeriodStore(host.Db), new WorkflowStore(host.Db), new DocumentStore(host.Db), new DocumentSheetCopyStore(host.Db));

    private static DbBackgroundJobScheduler Scheduler(Host host)
        => new(host.Queue, new QuartzJobScheduler(null, new JobProgressStore(host.Db), new SystemClock()), new JobQueueSignal());

    private Task<List<JobProgress>> OwnAsync(TestDocument source) => RowsAsync($"{nameof(IRecalculationJob)}~doc{source.DocumentId}-");

    /// <summary>The months whose readers are told: one job each; 0 - the whole year.</summary>
    private async Task<int[]> ToldMonthsAsync(TestDocument source)
        => [.. (await RowsAsync($"{nameof(IRegistryImpactRecalculationJob)}~src-t{source.TemplateId}-"))
            .Select(r => JsonDocument.Parse(r.Payload!).RootElement.GetProperty("month"))
            .Select(m => m.ValueKind == JsonValueKind.Null ? 0 : m.GetInt32())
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
