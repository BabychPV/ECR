// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncJobTests.ToldMonths.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Integration;
using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F104: a sync says which months of a source document it has changed. Without that every sync of one page asks the readers of the whole year,
/// up to twelve calculations for each reading document instead of the ones that are needed.
/// </summary>
public sealed partial class SourceEventSyncJobTests
{
    private static readonly int[] JanuaryAndOctober = [1, 10];
    private static readonly int[] PageOnly = [0];
    private static readonly int[] PageAndOctober = [0, 10];

    /// <summary>The page of January has a column of October, and the event brings a number for it.</summary>
    /// <remarks>MUTATION: ask without months in <c>SourceEventSyncJob.RequestMonthAsync</c> - red, one job for the year (0).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F104")]
    public async Task A_sync_that_writes_October_on_the_page_of_January_tells_both_months()
    {
        await using var stand = await ArrangeAsync();
        var templateId = await OctoberSourceAsync(stand);
        try
        {
            await SyncWithQueueAsync(stand, new FakeEventSource(Ev("E1", Start, End, volume: 5m)));

            Assert.Equal(JanuaryAndOctober, await ToldAfterCalculationAsync(stand, templateId));
        }
        finally
        {
            await PurgeQueueAsync();
        }
    }

    /// <summary>The only row with a number of October leaves with its event: the page itself no longer tells that October was there.</summary>
    /// <remarks>MUTATION: do not add the removed columns to <c>removed</c> in <c>SourceEventSyncJob</c> - red, January only.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F104")]
    public async Task A_sync_that_removes_the_only_row_of_October_tells_both_months()
    {
        await using var stand = await ArrangeAsync();
        var templateId = await OctoberSourceAsync(stand);
        var rest = Ev("E2", Start.AddHours(1), End.AddHours(1));
        var source = new FakeEventSource(Ev("E1", Start, End, volume: 5m), rest);
        await RunAsync(stand, source);
        Assert.Equal(2, (await RowsAsync(stand)).Count);
        try
        {
            source.Result = new SourceEventResult([rest], false, null);
            await SyncWithQueueAsync(stand, source);
            Assert.Equal(["EF-E2"], (await RowsAsync(stand)).Select(r => r.RowKey));

            Assert.Equal(JanuaryAndOctober, await ToldAfterCalculationAsync(stand, templateId));
        }
        finally
        {
            await PurgeQueueAsync();
        }
    }

    /// <summary>A job that clears cells names their months; a column without a month names none, and without cleared cells nothing is read.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F104")]
    public async Task Cleared_cells_name_their_months()
    {
        await using var stand = await ArrangeAsync();
        await ExecuteAsync($"UPDATE cfg.ColumnDef SET IsMonthColumn = 1, MonthNumber = 10 WHERE Id = {stand.VolumeColumn}");
        await using var db = sql.CreateContext();

        Assert.Equal(PageAndOctober, await SourceDocumentChangeHook.MonthsTakenAsync(db, [stand.VolumeColumn, stand.NameColumn], CancellationToken.None));
        using var counter = new SqlClientCommandCounter();
        Assert.Equal(PageOnly, await SourceDocumentChangeHook.MonthsTakenAsync(db, [], CancellationToken.None));
        Assert.Equal(0, counter.Tally.Snapshot().Total);
    }

    /// <summary>The number of the event belongs to October, and other documents read this one.</summary>
    /// <returns>The template of the document.</returns>
    private async Task<int> OctoberSourceAsync(Stand stand)
    {
        await PurgeQueueAsync();
        await ExecuteAsync($"UPDATE cfg.ColumnDef SET IsMonthColumn = 1, MonthNumber = 10 WHERE Id = {stand.VolumeColumn}");
        await using var db = sql.CreateContext();
        var templateId = await (
                from t in db.TableDefs
                where t.Id == stand.TableDefId
                join s in db.SheetDefs on t.SheetDefId equals s.Id
                join v in db.TemplateVersions on s.TemplateVersionId equals v.Id
                select v.TemplateId)
            .SingleAsync();
        await SourceDependencyWorld.MakeSourceAsync(sql, templateId);
        return templateId;
    }

    /// <summary>The sync with the real request of a recalculation over the queue in the database, in the transaction of the job as in the product.</summary>
    private static async Task SyncWithQueueAsync(Stand stand, FakeEventSource source)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<EcrDbContext>();
        var job = new SourceEventSyncJob(
            db,
            [source],
            services.GetRequiredService<ICellPatcher>(),
            services.GetRequiredService<ICoverageJournal>(),
            services.GetRequiredService<IntegrationActor>(),
            new TestClock(Now),
            new CalculationTrigger(
                QueueOf(db), new PeriodStore(db), new WorkflowStore(db), new DocumentStore(db), new DocumentSheetCopyStore(db)));
        await job.ExecuteAsync(
            new SourceEventSyncRequest(stand.EntityId, From, Now, false, null), Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    /// <summary>Runs the queued calculation of the document and returns the months whose readers it asks for; 0 - the whole year.</summary>
    private async Task<int[]> ToldAfterCalculationAsync(Stand stand, int templateId)
    {
        var own = Assert.Single(await QueuedAsync($"{nameof(IRecalculationJob)}~doc{stand.DocumentId}-"));
        await using (var db = sql.CreateContext())
        {
            await SourceImpactCascadeParityTests.NewJob(db, new SourceDocumentChangeHook(db, QueueOf(db)))
                .ExecuteAsync(
                    JsonSerializer.Deserialize<RecalculationRequest>(own, JsonSerializerOptions.Web)!,
                    Substitute.For<IJobProgress>(),
                    CancellationToken.None);
        }

        return [.. (await QueuedAsync($"{nameof(IRegistryImpactRecalculationJob)}~src-t{templateId}-"))
            .Select(p => JsonDocument.Parse(p).RootElement.GetProperty("month"))
            .Select(m => m.ValueKind == JsonValueKind.Null ? 0 : m.GetInt32())
            .Order()];
    }

    private static DbBackgroundJobScheduler QueueOf(EcrDbContext db)
        => new(new DbJobQueue(db, new SystemClock()), new QuartzJobScheduler(null, new JobProgressStore(db), new SystemClock()), new JobQueueSignal());

    private async Task<List<string>> QueuedAsync(string prefix)
    {
        await using var db = sql.CreateContext();
        return await db.JobProgresses.AsNoTracking().Where(p => p.TargetKey!.StartsWith(prefix)).Select(p => p.Payload!).ToListAsync();
    }

    private async Task PurgeQueueAsync()
    {
        await using var db = sql.CreateContext();
        await db.JobProgresses.Where(p => p.Lane != null).ExecuteDeleteAsync();
    }
}
