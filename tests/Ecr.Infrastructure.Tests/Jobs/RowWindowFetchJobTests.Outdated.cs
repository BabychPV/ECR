// tests/Ecr.Infrastructure.Tests/Jobs/RowWindowFetchJobTests.Outdated.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>A run that has read the source for a time window which is not the one of the row any more.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <summary>What is changed while a run is under way, and when.</summary>
    public enum Changed
    {
        /// <summary>The window of the row, while the source is being read.</summary>
        WindowDuringReading,

        /// <summary>The window of the row, when the run is about to write the cell.</summary>
        WindowDuringWriting,

        /// <summary>How the number is counted over the window, when the run is about to write the cell.</summary>
        MapDuringWriting,

        /// <summary>Nothing in the document: only the source answers the later question differently.</summary>
        AnswerOfTheSource,
    }

    /// <summary>
    /// The run of the new window ends first; the number of the old one must not stay in the cell. Whatever the order, the row is looked at again
    /// until its number is that of the window it has, and then nobody asks for it any more.
    /// </summary>
    [Theory]
    [InlineData(Changed.WindowDuringReading, false)]
    [InlineData(Changed.WindowDuringReading, true)]
    [InlineData(Changed.WindowDuringWriting, false)]
    [InlineData(Changed.WindowDuringWriting, true)]
    [InlineData(Changed.MapDuringWriting, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "fx-refresh-event-row-conflict")]
    public async Task The_number_of_an_older_window_never_stays_over_that_of_the_newer(Changed what, bool readBefore)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        if (readBefore)
        {
            await RunAsync(stand, new FakeWindowSource(Result(null, percentGood: 0m)));
        }

        var asked = 0;
        var error = await RunWhileAsync(stand, what, Result(7m), () => asked++);
        var passes = await RunUntilNobodyAsksAsync(stand, Result(7m), asked);

        var cell = (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric;
        output.WriteLine($"{what}, read before {readBefore}: cell {cell}, the older run {error?.GetType().Name ?? "ended well"}, {passes} more pass(es)");
        Assert.Equal(7m, cell);
        Assert.Null(error);
        var current = Assert.Single(await ValuesAsync(stand), v => v.IsCurrent);
        Assert.Equal((RowWindowValueStatus.Fetched, (decimal?)7m), (current.Status, current.ValueTarget));
        if (what != Changed.MapDuringWriting)
        {
            // Asia/Atyrau, +05:00.
            Assert.Equal((LocalStart.AddMinutes(1).AddHours(-5), LocalStart.AddMinutes(6).AddHours(-5)), (current.FromUtc, current.ToUtc));
        }
    }

    /// <summary>
    /// A refresh and the job of the table ask the source for the same window, and the source is corrected between the two answers. The older answer
    /// is written last: nobody can tell from the records which number the cell has, so the row is read once more and then left alone. Before, the
    /// older number stayed for good, because the window is closed and looked as read.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "D43")]
    public async Task Of_two_answers_for_the_same_window_the_older_does_not_stay(bool readBefore)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        if (readBefore)
        {
            await RunAsync(stand, new FakeWindowSource(Result(null, percentGood: 0m)));
        }

        var asked = 0;
        Assert.Null(await RunWhileAsync(stand, Changed.AnswerOfTheSource, Result(7m), () => asked++));
        var passes = await RunUntilNobodyAsksAsync(stand, Result(7m), asked);

        Assert.Equal(7m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
        var current = Assert.Single(await ValuesAsync(stand), v => v.IsCurrent);
        Assert.Equal((RowWindowValueStatus.Fetched, (decimal?)7m), (current.Status, current.ValueTarget));
        Assert.Equal(1, passes);
    }

    /// <summary>The source has nothing for the new window: the integration never empties a cell, so it is told that the number there is of another one.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "fx-refresh-event-row-conflict")]
    public async Task The_number_of_an_older_window_is_told_when_the_newer_has_none()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var asked = 0;
        Assert.Null(await RunWhileAsync(stand, Changed.WindowDuringWriting, Result(null, percentGood: 0m), () => asked++));
        await RunUntilNobodyAsksAsync(stand, Result(null, percentGood: 0m), asked);

        Assert.Equal(5m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
        Assert.Equal(RowWindowValueStatus.NoData, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
        Assert.Contains("\"R1\"", Assert.Single(await StaleEventsAsync(stand)).Details, StringComparison.Ordinal);
    }

    /// <summary>
    /// The cell has the number of an older window, and the row is asked for again at once: either that number was written while the window was being
    /// changed, or the number of the newer window met an edit. The coverage journal tells about the older number only when the next pass brings no
    /// number, and once. Before, it was told at once, also when the right number was in the cell some seconds later. A number of the window the row
    /// still has is nothing to tell.
    /// </summary>
    /// <remarks>Mutation: tell it at the conflict too (rows 1 and 2), or never look at the cell after a conflict (row 3), or not at its window (row 4).</remarks>
    [Theory]
    [InlineData("written", 7, 0)]
    [InlineData("met an edit", 7, 0)]
    [InlineData("met an edit", null, 1)]
    [InlineData("met an edit, same window", null, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "D43")]
    public async Task The_number_of_an_older_window_is_told_only_when_the_next_pass_brings_none(string how, int? newer, int told)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        var next = Result(newer, percentGood: newer is null ? 0m : 100m);
        var asked = 0;
        if (how == "written")
        {
            Assert.Null(await RunWhileAsync(stand, Changed.WindowDuringWriting, next, () => asked++));
        }
        else
        {
            // Before the end of the window, so that the same window is read again.
            await RunAsync(stand, new FakeWindowSource(Result(5m)), now: new DateTime(2026, 1, 28, 9, 20, 0, DateTimeKind.Utc));
            if (how == "met an edit")
            {
                await AddRowAsync(stand, "R1", LocalStart.AddMinutes(1), LocalStart.AddMinutes(6));
            }

            Assert.Null(await PassAsync(stand, new FakeWindowSource(Result(6m)), _ => RowIsBeingChanged(), () => asked++));
        }

        Assert.Equal(1, asked);
        Assert.Equal(1, await RunUntilNobodyAsksAsync(stand, next, asked));
        Assert.Null(await PassAsync(stand, new FakeWindowSource(next), null, () => asked++));

        Assert.Equal(newer ?? 5m, (await CellsAsync(stand, "R1"))[stand.VolumeColumn].Numeric);
        Assert.Equal(told, (await StaleEventsAsync(stand)).Count);
    }

    /// <summary>A patcher that finds the row being changed at every attempt.</summary>
    private static ICellPatcher RowIsBeingChanged()
    {
        var patcher = Substitute.For<ICellPatcher>();
        patcher.ApplyIntegrationAsync(
                Arg.Any<long>(), Arg.Any<long>(), Arg.Any<PeriodKey>(),
                Arg.Any<IReadOnlyList<IntegrationCellValue>>(), Arg.Any<CancellationToken>())
            .Returns(call => new IntegrationWriteResult(
                0, [], WriteConflicts: [.. ((IReadOnlyList<IntegrationCellValue>)call[3]).Select(c => $"{c.RowKey}:VOL")]));
        return patcher;
    }

    /// <summary>A run with 5 for the row as it is now; meanwhile something is changed and a whole run with <paramref name="newer"/> goes by.</summary>
    private async Task<Exception?> RunWhileAsync(Stand stand, Changed what, WindowResult newer, Action asksAgain)
    {
        var done = false;
        async Task MeanwhileAsync()
        {
            if (done)
            {
                return;
            }

            done = true;
            if (what == Changed.MapDuringWriting)
            {
                await ExecuteAsync(
                    $"UPDATE m SET Summary = {(int)RowWindowSummaryKind.Maximum} FROM ext.RowWindowMap m WHERE m.TargetColumnDefId = {stand.VolumeColumn}");
            }
            else if (what != Changed.AnswerOfTheSource)
            {
                await AddRowAsync(stand, "R1", LocalStart.AddMinutes(1), LocalStart.AddMinutes(6));
            }

            Assert.Null(await PassAsync(stand, new FakeWindowSource(newer), null, asksAgain));
        }

        var source = new FakeWindowSource(Result(5m)) { Before = what == Changed.WindowDuringReading ? MeanwhileAsync : null };
        return await PassAsync(
            stand, source,
            inner =>
            {
                var patcher = Substitute.For<ICellPatcher>();
                patcher.ApplyIntegrationAsync(
                        Arg.Any<long>(), Arg.Any<long>(), Arg.Any<PeriodKey>(),
                        Arg.Any<IReadOnlyList<IntegrationCellValue>>(), Arg.Any<CancellationToken>())
                    .Returns(async call =>
                    {
                        if (what != Changed.WindowDuringReading)
                        {
                            await MeanwhileAsync();
                        }

                        return await inner.ApplyIntegrationAsync(
                            (long)call[0], (long)call[1], (PeriodKey)call[2], (IReadOnlyList<IntegrationCellValue>)call[3], CancellationToken.None);
                    });
                return patcher;
            },
            asksAgain);
    }

    /// <summary>The passes the runs have asked for; more than three would be a circle.</summary>
    private async Task<int> RunUntilNobodyAsksAsync(Stand stand, WindowResult result, int asked)
    {
        var passes = 0;
        while (asked > 0)
        {
            Assert.True(++passes <= 3, "The rows are asked for again and again.");
            asked = 0;
            Assert.Null(await PassAsync(stand, new FakeWindowSource(result), null, () => asked++));
        }

        return passes;
    }

    private async Task<Exception?> PassAsync(Stand stand, FakeWindowSource source, Func<ICellPatcher, ICellPatcher>? patcher, Action asksAgain)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now.AddDays(1));
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedAsync<IRowWindowFetchJob>(Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(_ =>
            {
                asksAgain();
                return "again";
            });
        jobs.EnqueueCoalescedDelayedAsync<IRowWindowFetchJob>(
                Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
            .Returns(_ =>
            {
                asksAgain();
                return "later";
            });
        var inner = services.GetRequiredService<ICellPatcher>();
        var job = ActivatorUtilities.CreateInstance<RowWindowFetchJob>(
            services, new IExternalDataSource[] { source }, patcher?.Invoke(inner) ?? inner, clock, jobs, Substitute.For<ICalculationTrigger>());
        Exception? error = null;
        var cost = await ConnectionCost.OfAsync(
            services.GetRequiredService<EcrDbContext>(),
            async () => error = await Record.ExceptionAsync(() => job.ExecuteAsync(
                new RowWindowFetchRequest(stand.InstanceId, 202601), Substitute.For<IJobProgress>(), CancellationToken.None)));
        output.WriteLine($"pass: {cost.Commands} commands, {cost.Pages} pages");
        return error;
    }
}
