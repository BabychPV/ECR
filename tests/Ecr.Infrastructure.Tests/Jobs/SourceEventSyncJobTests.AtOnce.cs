// tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncJobTests.AtOnce.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// F106: two synchronisations of one source at once. The queue runs one job of a target at a time, but an ordinary run and one with a
/// confirmed removal have different targets, and so have two templates that fill the same table. Here the second run does all its work
/// between the reading and the writing of the first one.
/// </summary>
public sealed partial class SourceEventSyncJobTests
{
    /// <summary>
    /// A new event, and the ordinary run and the one with a confirmed removal of the same template write it at once. It must have one row
    /// with a link to it, and neither run may fail.
    /// </summary>
    /// <param name="otherMonth">The event moves to the next month between the two readings.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F106")]
    public async Task Two_runs_of_one_template_at_once_make_one_row_and_do_not_fail(bool otherMonth)
    {
        Assert.NotEqual(SourceEventSyncTarget.Of(1), SourceEventSyncTarget.OfConfirmed(1));
        await using var stand = await ArrangeAsync();
        var days = otherMonth ? 5 : 0;
        var source = new FakeEventSource(Ev("E1", Start, End, volume: 10m));

        var failure = await Record.ExceptionAsync(() => RunInterruptedAsync(stand, source, stand.EntityId, async () =>
        {
            source.Result = Read(Ev("E1", Start.AddDays(days), End.AddDays(days), volume: 10m));
            await RunAsync(stand, source);
        }));
        await RunAsync(stand, source);

        var rows = await RowsOfE1Async(stand);
        var links = (await LinksAsync(stand)).Count(l => l.RowKey is not null);
        Assert.True(
            failure is null && links == 1 && !rows.Contains(',', StringComparison.Ordinal),
            $"Rows of the event: [{rows}], links: {links}, the first run: {failure?.GetType().Name ?? "finished"} "
            + $"{failure?.InnerException?.Message}");
    }

    /// <summary>
    /// Two templates of one table are synchronised at once, and between the two readings a new event moves from one to the other, alone or
    /// together with its month. After both have run once more it must have one row, with the last value of the source.
    /// </summary>
    /// <param name="otherMonth">The month changes together with the template.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "sweep-F106")]
    public async Task Two_templates_at_once_make_one_row_of_an_event_that_moves_between_them(bool otherMonth)
    {
        await using var stand = await ArrangeAsync();
        var sibling = await AddSiblingAsync(stand, LowerPriority);
        try
        {
            var days = otherMonth ? 5 : 0;
            var other = Ev("E2", Start.AddHours(1), End.AddHours(1));
            var source = new FakeEventSource();
            source.ByTemplate[stand.EntityCode] = Read(Ev("E1", Start, End, volume: 10m), other);
            source.ByTemplate[sibling.Code] = Read();

            var failure = await Record.ExceptionAsync(() => RunInterruptedAsync(stand, source, stand.EntityId, async () =>
            {
                source.ByTemplate[stand.EntityCode] = Read(other);
                source.ByTemplate[sibling.Code] = Read(Ev("E1", Start.AddDays(days), End.AddDays(days), volume: 25m));
                await RunAsync(stand, source, entityId: sibling.EntityId);
            }));
            await RunAsync(stand, source, entityId: sibling.EntityId);
            await RunAsync(stand, source);

            var rows = await RowsOfE1Async(stand);
            var volume = await ScalarAsync(
                "SELECT SUM(v.ValueNumeric) FROM doc.CellValue AS v JOIN doc.TableRow AS r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId "
                + $"WHERE r.TableInstanceId IN ({stand.JanuaryInstanceId}, {stand.FebruaryInstanceId}) AND r.IsDeleted = 0 AND r.RowKey = N'EF-E1' "
                + $"AND v.ColumnDefId = {stand.VolumeColumn}");
            Assert.True(
                failure is null && volume is 25m && !rows.Contains(',', StringComparison.Ordinal),
                $"The source has one event of 25. Its rows: [{rows}], their volume: {volume}, notes about two rows: "
                + $"{(await NotesAsync(stand, sibling, "eventTwoRows")).Count}, the first run: {failure?.GetType().Name ?? "finished"}.");
        }
        finally
        {
            await DeactivateAsync(sibling.EntityId);
        }
    }

    /// <summary>One run of the template; <paramref name="between"/> happens once, after it has read the source and the links and before it writes.</summary>
    private async Task RunInterruptedAsync(Stand stand, FakeEventSource source, int entityId, Func<Task> between)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);
        var job = new SourceEventSyncJob(
            services.GetRequiredService<EcrDbContext>(), [source], new InterruptedPatcher(services.GetRequiredService<ICellPatcher>(), between),
            services.GetRequiredService<ICoverageJournal>(), services.GetRequiredService<IntegrationActor>(), clock, null, null, null);
        await job.ExecuteAsync(new SourceEventSyncRequest(entityId, From, Now), Substitute.For<IJobProgress>(), CancellationToken.None);
    }

    /// <summary>Does something once before the first rows are written.</summary>
    private sealed class InterruptedPatcher(ICellPatcher inner, Func<Task> between) : ICellPatcher
    {
        private Func<Task>? _between = between;

        public Task<IntegrationWriteResult> ApplyIntegrationAsync(
            long documentId, long tableInstanceId, PeriodKey periodKey, IReadOnlyList<IntegrationCellValue> cells, CancellationToken ct)
            => inner.ApplyIntegrationAsync(documentId, tableInstanceId, periodKey, cells, ct);

        public async Task<IntegrationWriteResult> ApplyIntegrationRowsAsync(
            long documentId, long tableInstanceId, PeriodKey periodKey, IReadOnlyList<IntegrationRowUpsert> rows, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _between, null) is { } once)
            {
                await once();
            }

            return await inner.ApplyIntegrationRowsAsync(documentId, tableInstanceId, periodKey, rows, ct);
        }
    }
}
