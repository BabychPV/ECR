using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F425: one job folds the table for all documents, and a closed month may be open for some of them only.</summary>
public sealed partial class MaterializeCellBindingTests
{
    /// <param name="ofTable">The job of the whole table, else of the first document alone.</param>
    /// <param name="openFor">Index of the document the closed month is open for; <c>null</c> - for none.</param>
    /// <param name="ended">The exception has ended.</param>
    [Theory]
    [InlineData(true, 0, false)]
    [InlineData(true, 1, false)]
    [InlineData(true, 1, true)]
    [InlineData(true, null, false)]
    [InlineData(false, 0, false)]
    [InlineData(false, 1, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F425")]
    public async Task A_closed_month_takes_the_numbers_of_the_document_it_is_open_for_and_of_no_other(bool ofTable, int? openFor, bool ended)
    {
        var stand = await MonthlyStandAsync(PeriodState.Closed);
        await using var _ = stand;
        await stand.AddDocumentAsync();
        await stand.AddDocumentAsync();
        var binding = await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        var field = await stand.LegacyMapAsync(stand.Chain.ColumnDefIds[1]);
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);
        await stand.PointsAsync(Local2026, 10, _ => 3m, field);
        if (openFor is { } index)
        {
            var open = stand.Instances[index];
            var document = await stand.Db.TableInstances.Where(i => i.Id == open).Select(i => i.DocumentId).SingleAsync();
            stand.Db.DocumentPeriodReopens.Add(DocumentPeriodReopen.Open(
                document, stand.Chain.PeriodKey.Value, ended ? AfterAll.AddDays(-1) : AfterAll.AddDays(1), "A number has to be corrected",
                await CellSourceBindingTestKit.AnyUserIdAsync(stand.Db), AfterAll.AddDays(-2)));
            await stand.Db.SaveChangesAsync();
        }

        var patcher = RecordingPatcher();
        var coverage = Substitute.For<ICoverageJournal>();
        await using var db = sql.CreateContext();
        await new MaterializeCollectedDataJob(
                db, patcher, coverage, new IntegrationActor(db, new JobActorScope()), recalculation: null, clock: new TestClock(AfterAll))
            .ExecuteAsync(
                new MaterializeTask(
                    stand.EntityId, stand.Chain.ProjectId, stand.Chain.DocumentId, stand.Chain.TableInstanceId,
                    stand.Chain.PeriodKey.Value, Local2026, Local2026.AddDays(31), CellBindings: true, TableDefId: ofTable ? stand.Chain.TableDefId : null),
                Substitute.For<IJobProgress>(),
                CancellationToken.None);

        // The bound cell is written for every document the month is open for, the mapped one for the documents of the job.
        var calls = patcher.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ICellPatcher.ApplyIntegrationAsync))
            .SelectMany(c => ((IReadOnlyList<IntegrationCellValue>)c.GetArguments()[3]!).Select(x => ((long)c.GetArguments()[1]!, x.ColumnDefId, x.Value)))
            .ToList();
        List<(long, int, decimal?)> expected = [];
        if (openFor is { } taken && !ended)
        {
            expected.Add((stand.Instances[taken], binding.ColumnDefId, 744m));
            if (ofTable || taken == 0)
            {
                expected.Add((stand.Instances[taken], stand.Chain.ColumnDefIds[1], 30m));
            }
        }

        Assert.Equal(expected.Order(), calls.Order());
        foreach (var instance in stand.Instances)
        {
            Assert.Equal(744m, (await stand.SourceValuesAsync(instance))[binding.Id].Value);
        }

        // The others are still refused, and the journal says so.
        Assert.Contains(Events(coverage), e => e.Status == CollectionCoverage.SkippedPeriodClosed);
    }

    /// <summary>The opening asks for the collected points, and what it asks for brings the numbers.</summary>
    /// <param name="hasTable">The document has its table in the month already, else the opening makes it.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F425")]
    public async Task A_month_opened_for_a_document_gets_its_collected_numbers(bool hasTable)
    {
        var stand = await MonthlyStandAsync(PeriodState.Closed);
        await using var _ = stand;
        await stand.AddDocumentAsync();
        var opened = stand.Instances[1];
        var documentId = await stand.Db.TableInstances.Where(i => i.Id == opened).Select(i => i.DocumentId).SingleAsync();
        var binding = await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
        await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);
        if (!hasTable)
        {
            await stand.Db.Database.ExecuteSqlAsync($"DELETE FROM doc.TableRow WHERE TableInstanceId = {opened}; DELETE FROM doc.TableInstance WHERE Id = {opened};");
            var sheet = await stand.Db.TableDefs.Where(t => t.Id == stand.Chain.TableDefId).Select(t => t.SheetDefId).SingleAsync();
            stand.Db.DocumentSheets.Add(new DocumentSheet(documentId, sheet));
        }

        stand.Db.DocumentPeriodReopens.Add(DocumentPeriodReopen.Open(
            documentId, stand.Chain.PeriodKey.Value, AfterAll.AddDays(1), "A number has to be corrected",
            await CellSourceBindingTestKit.AnyUserIdAsync(stand.Db), AfterAll.AddDays(-2)));
        await stand.Db.SaveChangesAsync();

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await using var db = sql.CreateContext();
        var clock = new TestClock(AfterAll);
        await new MaterializationScheduler(db, jobs, new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), clock), clock: clock)
            .EnqueueAfterDocumentOpenedAsync(documentId, stand.Chain.PeriodKey.Value, CancellationToken.None);

        var patcher = RecordingPatcher();
        foreach (var task in jobs.ReceivedCalls().SelectMany(c => c.GetArguments()).OfType<MaterializeTask>())
        {
            await new MaterializeCollectedDataJob(
                    db, patcher, Substitute.For<ICoverageJournal>(), new IntegrationActor(db, new JobActorScope()), recalculation: null, clock: clock)
                .ExecuteAsync(task, Substitute.For<IJobProgress>(), CancellationToken.None);
        }

        var write = Assert.Single(patcher.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(ICellPatcher.ApplyIntegrationAsync)).GetArguments();
        Assert.Equal(documentId, write[0]);
        var cell = Assert.Single((IReadOnlyList<IntegrationCellValue>)write[3]!);
        Assert.Equal((binding.ColumnDefId, 744m), (cell.ColumnDefId, cell.Value));
    }

    /// <summary>The documents a closed month is open for are read once, however many they are.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F425")]
    public async Task The_number_of_opened_documents_adds_no_commands()
    {
        Assert.Equal(await CommandsAsync(opened: 1), await CommandsAsync(opened: 6));

        async Task<int> CommandsAsync(int opened)
        {
            var stand = await MonthlyStandAsync(PeriodState.Closed);
            await using var _ = stand;
            for (var i = 1; i < 6; i++)
            {
                await stand.AddDocumentAsync();
            }

            await stand.BindAsync(1, AggregationKind.Sum, CellWindowSpec.CalendarMonth);
            await stand.PointsAsync(Local2026, 31 * 24, _ => 1m);
            var user = await CellSourceBindingTestKit.AnyUserIdAsync(stand.Db);
            var documents = await stand.Db.TableInstances.Where(i => stand.Instances.Contains(i.Id)).Select(i => i.DocumentId).ToListAsync();
            stand.Db.DocumentPeriodReopens.AddRange(documents.Take(opened).Select(d => DocumentPeriodReopen.Open(
                d, stand.Chain.PeriodKey.Value, AfterAll.AddDays(1), "A number has to be corrected", user, AfterAll.AddDays(-2))));
            await stand.Db.SaveChangesAsync();

            var counter = new DbCommandCounter();
            var patcher = RecordingPatcher();
            await RunAsync(stand, patcher, Substitute.For<ICoverageJournal>(), counter, stand.Chain.PeriodKey.Value, Local2026, Local2026.AddDays(31));
            Assert.Equal(opened, Written(patcher).Count);
            return counter.Tally.Snapshot().Total;
        }
    }
}
