// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.SecondPress.Queue.cs
using System.Data.Common;
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <content>
/// fx-year-needs-no-second-press with the real queue in the database, with a service that stops between two passes, and what the passes cost beside
/// other documents.
/// </content>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    /// <summary>One press with the queue in the database: the passes are merged there, and other jobs of the document wait beside them.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData(Way.Scripts)]
    [InlineData(Way.Formula)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task One_press_is_enough_with_the_queue_in_the_database(Way way)
    {
        var world = await AtRestAsync(way);
        await SetInputAsync(world, month: 3, 30m);

        await using var service = new QueueHarness(sql.ConnectionString, Now.AddMinutes(60));
        await service.PressAsync(world);
        var ran = await service.DrainAsync(world, stopAfterMonth: null);

        Assert.True(
            await StateAsync(world, way) == Right(way), $"{await StateAsync(world, way)} instead of {Right(way)}; ran: {string.Join(", ", ran)}");
    }

    /// <summary>
    /// The service stops after the new number of a month is stored and before the months that read it are queued. The job runs again and finds
    /// nothing to change, so their passes may be lost. No month may look right with its old number, and the next press puts all of them right.
    /// </summary>
    /// <param name="way">How the number of March gets to January.</param>
    /// <param name="stopAfterMonth">Month whose number is stored last.</param>
    [Theory(Skip = "TEMP")]
    [InlineData(Way.Scripts, 2)]
    [InlineData(Way.Formula, 1)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task A_stop_between_the_number_and_its_readers_leaves_a_mark_and_no_silent_old_number(Way way, int stopAfterMonth)
    {
        var world = await AtRestAsync(way);
        await SetInputAsync(world, month: 3, 30m);

        await using var service = new QueueHarness(sql.ConnectionString, Now.AddMinutes(60));
        await service.PressAsync(world);
        var ran = await service.DrainAsync(world, Period(stopAfterMonth));

        Assert.True(service.Stopped, "The service was not stopped; ran: " + string.Join(", ", ran));
        var stale = await StaleMonthsAsync(world);
        var numbers = await NumbersAsync(world, way);
        Assert.All(
            numbers,
            n => Assert.True(
                n.Number.EndsWith("|60", StringComparison.Ordinal) || stale.Contains(Period(n.Month)),
                $"{string.Join(", ", numbers)}; out of date: {string.Join(", ", stale)}; ran: {string.Join(", ", ran)}"));

        await service.PressAsync(world);
        ran = await service.DrainAsync(world, stopAfterMonth: null);
        numbers = await NumbersAsync(world, way);
        Assert.All(numbers, n => Assert.EndsWith("|60", n.Number, StringComparison.Ordinal));
        Assert.True(
            await StateAsync(world, way) == Right(way), $"{await StateAsync(world, way)} after the next press; ran: {string.Join(", ", ran)}");
    }

    /// <summary>An approved January that reads March through February: its number stays, and it is told that it would be another one today.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task An_approved_month_behind_the_readers_has_its_mark_after_one_press()
    {
        var world = await AtRestAsync(Way.Scripts);
        await ApproveAsync(world, 1, Now.AddMinutes(40));
        await SetInputAsync(world, month: 3, 30m);

        await PressYearAsync(world, minutes: 60);

        Assert.Equal("M01|20", await ReaderValueAsync(world, 1, "M01"));
        Assert.Equal([Period(1)], await OutOfDateMonthsAsync(world));
    }

    /// <summary>Every month reads itself only: a change in all of them is followed by no pass and leaves no mark.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task A_year_whose_months_read_only_themselves_is_followed_by_nothing()
    {
        var world = await ArrangeEmptyAsync(TemplateLayout.YearWithMonthColumns);
        for (var month = 1; month <= 3; month++)
        {
            await PublishRecordedAsync(world, "M0" + month, Code("X", month), $"row.IN[{month}]", " * 2", library: false);
            await SetInputAsync(world, month, 10m);
        }

        await PressYearAsync(world, minutes: 0);
        for (var month = 1; month <= 3; month++)
        {
            await SetInputAsync(world, month, 30m);
        }

        Assert.Empty(await PressYearAsync(world, minutes: 10));
        Assert.Equal("M03|60", await ReaderValueAsync(world, 3, "M03"));
        Assert.Equal(0, await MarksWrittenAsync(world));
        Assert.Empty(await StaleMonthsAsync(world));
    }

    /// <summary>The passes after the press of one month cost the same beside a hundred documents of the project as alone.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-year-needs-no-second-press")]
    public async Task The_passes_cost_no_more_beside_a_hundred_documents()
    {
        const int Documents = 100;
        var alone = await CostOfPassesAsync(1);
        var beside = await CostOfPassesAsync(Documents);

        Print(1, [alone]);
        Print(Documents, [beside]);
        Assert.True(
            beside.Commands.Count <= alone.Commands.Count,
            $"{alone.Commands.Count} commands with 1 document, {beside.Commands.Count} with {Documents}");
        var allowed = alone.Pages + PagesOfChance + ((Documents - 1L) * alone.PagesPerDocument);
        Assert.True(beside.Pages <= allowed, $"{alone.Pages} pages with 1 document, {beside.Pages} with {Documents}, allowed {allowed}");
    }

    private async Task<Cost> CostOfPassesAsync(int documents)
    {
        var world = await AtRestAsync(Way.Scripts);
        await CloneDocumentAsync(world, documents - 1);
        await RefreshStatisticsAsync(world);
        await SetInputAsync(world, month: 3, 30m);

        await using var press = new Harness(sql.ConnectionString, Now.AddMinutes(60), running: true);
        await press.RefreshRegistryAsync();
        await press.RunAsync(world, Period(3));
        var cost = await CostOfAsync("passes after the press of March", 20, () => press.DrainAsync());
        Assert.Equal(Right(Way.Scripts), await StateAsync(world, Way.Scripts));
        return cost;
    }

    /// <summary>The world after some presses with 10 in March: the number is everywhere and nothing is out of date.</summary>
    private async Task<World> AtRestAsync(Way way)
    {
        var world = await ArrangeLaterReadersAsync(way);
        await SetInputAsync(world, month: 3, 10m);
        for (var press = 0; press < 3; press++)
        {
            await PressYearAsync(world, minutes: press * 10);
        }

        Assert.Equal($"{OutputOf(way)}|20; out of date: ", await StateAsync(world, way));
        return world;
    }

    private static string OutputOf(Way way) => way == Way.Scripts ? "M01" : "Z";

    private static string Right(Way way) => $"{OutputOf(way)}|60; out of date: ";

    /// <summary>What every month that gets the number of March shows.</summary>
    private static async Task<List<(int Month, string Number)>> NumbersAsync(World world, Way way)
    {
        (int Month, string Output)[] asked = way == Way.Scripts ? [(1, "M01"), (2, "M02")] : [(1, "Z"), (2, "Z"), (3, "Z")];
        var numbers = new List<(int Month, string Number)>();
        foreach (var (month, output) in asked)
        {
            numbers.Add((month, await ReaderValueAsync(world, month, output)));
        }

        return numbers;
    }

    /// <summary>The number of January and the months that are out of date.</summary>
    private static async Task<string> StateAsync(World world, Way way)
        => $"{await ReaderValueAsync(world, 1, OutputOf(way))}; out of date: {string.Join(", ", await StaleMonthsAsync(world))}";

    /// <summary>The real container with the queue in the database; the test takes the jobs from it as the worker does.</summary>
    private sealed class QueueHarness : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly TestClock _clock;
        private readonly StopAfterCommit _stop = new();

        public QueueHarness(string connectionString, DateTime now)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Ecr"] = connectionString, [DbBackgroundJobScheduler.ModeKey] = nameof(JobQueueMode.Database),
                })
                .Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddEcrInfrastructure(configuration);
            services.AddEcrCalculations();
            services.AddEcrApplication();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton(Substitute.For<ICurrentUser>());
            _clock = new TestClock(now);
            services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new RunningClock(_clock));
            services.ConfigureDbContext<EcrDbContext>(o => o.AddInterceptors(_stop));
            _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
            StandaloneQuartz.DetachLog();
        }

        /// <summary>Whether the stop asked for has happened.</summary>
        public bool Stopped => _stop.Happened;

        public async Task PressAsync(World world)
        {
            await _provider.GetRequiredService<ITemplateLayoutRegistry>().RefreshAsync(CancellationToken.None);
            await using var scope = _provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>().EnqueueCoalescedAsync<IRecalculationJob>(
                RecalculateDocumentHandler.YearTargetOf(world.Doc.DocumentId),
                new RecalculationRequest(world.Doc.ProjectId, world.Doc.DocumentId, PeriodKey: null, TriggeredByUserId: 7, Year: Year),
                CancellationToken.None,
                createdByUserId: 7);
        }

        /// <summary>Runs the jobs one after the other until none waits.</summary>
        /// <param name="world">The document.</param>
        /// <param name="stopAfterMonth">The service stops after the first job behind the year has stored other numbers of this month.</param>
        public async Task<List<string>> DrainAsync(World world, int? stopAfterMonth)
        {
            var ran = new List<string>();
            while (await ClaimAsync() is { } claimed)
            {
                Assert.True(ran.Count < 200, "The queue does not end: " + string.Join(", ", ran.Take(40)));
                if (claimed.DocumentId != world.Doc.DocumentId)
                {
                    await SettleAsync(q => q.FailAsync(claimed.Claim, "Left by another test.", errorCode: null, CancellationToken.None));
                    continue;
                }

                _clock.Advance(TimeSpan.FromSeconds(1));
                var formulas = claimed.JobCode == typeof(IFormulaRecalculationJob).FullName;
                var behind = formulas || claimed.PayloadJson!.Contains("\"foreignOwnerPass\":true", StringComparison.OrdinalIgnoreCase);
                if (stopAfterMonth is { } month && !Stopped && behind
                    && claimed.PayloadJson!.Contains($"\"periodKey\":{month}", StringComparison.OrdinalIgnoreCase))
                {
                    _stop.Arm(formulas);
                }

                ran.Add($"{(formulas ? "formulas" : behind ? "pass" : "year")} {claimed.TargetKey}");
                await using var scope = _provider.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<JobLeaseContext>().Bind(claimed.Claim);
                IBackgroundJob job = formulas
                    ? scope.ServiceProvider.GetRequiredService<IFormulaRecalculationJob>()
                    : scope.ServiceProvider.GetRequiredService<IRecalculationJob>();
                try
                {
                    await job.ExecuteAsync(claimed.PayloadJson, new Said([]), CancellationToken.None);
                    await SettleAsync(q => q.CompleteAsync(claimed.Claim, CancellationToken.None));
                }
                catch (JobContinuedException next)
                {
                    await SettleAsync(q => q.ContinueAsync(claimed.Claim, next.PayloadJson, next.Delay, next.SettleThrough, CancellationToken.None));
                }
                catch (Exception) when (_stop.Active)
                {
                    // The service starts again and the job is taken once more.
                    _stop.End();
                    ran.Add("stop");
                    await SettleAsync(q => q.RequeueAsync(claimed.Claim, TimeSpan.Zero, CancellationToken.None));
                }
            }

            return ran;
        }

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            StandaloneQuartz.DetachLog();
        }

        private async Task<ClaimedJob?> ClaimAsync()
        {
            await using var scope = _provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IJobQueue>()
                .ClaimAsync([JobLanes.Recalc, JobLanes.Interactive], "test/second-press", JobQueueLimits.DefaultLease, CancellationToken.None);
        }

        private async Task SettleAsync(Func<IJobQueue, Task<bool>> settle)
        {
            await using var scope = _provider.CreateAsyncScope();
            Assert.True(await settle(scope.ServiceProvider.GetRequiredService<IJobQueue>()));
        }
    }

    /// <summary>The service is gone from the first command after the commit of the numbers: every later command fails too.</summary>
    private sealed class StopAfterCommit : DbCommandInterceptor, IDbTransactionInterceptor
    {
        private bool _armed;
        private bool _ofFormulas;
        private bool _written;

        /// <summary>The service is stopped now.</summary>
        public bool Active { get; private set; }

        public bool Happened { get; private set; }

        /// <summary>The next commit of changed numbers is the last thing the service does.</summary>
        /// <param name="ofFormulas">The numbers are those of formulas, not of a run.</param>
        public void Arm(bool ofFormulas) => (_armed, _ofFormulas, _written) = (true, ofFormulas, false);

        public void End() => (Active, _armed) = (false, false);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            See(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            See(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (_armed && _written)
            {
                (_armed, Active, Happened) = (false, true, true);
            }

            return Task.CompletedTask;
        }

        private void See(DbCommand command)
        {
            if (Active)
            {
                throw new InvalidOperationException("The service has stopped.");
            }

            // The mark on the months that read the numbers is written with them.
            _written |= _armed && command.CommandText.Contains("INSERT aud.RowChange", StringComparison.Ordinal)
                        && (_ofFormulas || command.Transaction is not null);
        }
    }
}
