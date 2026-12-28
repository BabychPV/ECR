// tests/Ecr.Infrastructure.Tests/Jobs/SourceDocumentOtherMonthsTests.Dying.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>G10: the process ends between the switch of a month and the hook that tells the documents which read it.</summary>
public sealed partial class SourceDocumentOtherMonthsTests
{
    private const string Waiting = "DispatchedAt IS NULL";

    /// <summary>The page had a number of October, the new run has none, and nobody was told. Another process tells both months.</summary>
    /// <remarks>MUTATION: do not store the intent in the switch - red: nobody is told.</remarks>
    [Fact]
    [Trait("Finding", "G10")]
    public async Task A_process_that_ends_after_the_switch_leaves_the_telling_to_the_next_one()
    {
        var (source, clock) = await DiedAsync();
        Assert.Empty(await ToldMonthsAsync(source));

        clock.Advance(RecalcOutbox.CallerGrace + TimeSpan.FromSeconds(1));
        await using var next = DyingCalculation.Process(Sql, clock);
        await DyingCalculation.DispatchAsync(next);

        Assert.Equal(JanuaryAndOctober, await ToldMonthsAsync(source));
        Assert.Equal(0, await DyingCalculation.OutboxAsync(Sql, Waiting));
    }

    /// <summary>
    /// The calculation is repeated before the dispatcher comes, and its process ends as well. The second run replaces one without October, so only the
    /// first switch can say it: the second must not take its place.
    /// </summary>
    /// <remarks>
    /// MUTATION: one key for the document and month - red: January only. <c>ReplacedHadNoResults</c> not stored - red: also the whole year, since the
    /// first run gave no number and that looked like a run that was cleaned up.
    /// </remarks>
    [Fact]
    [Trait("Finding", "G10")]
    public async Task Two_switches_before_the_dispatcher_comes_are_both_told()
    {
        var (source, clock) = await DiedAsync();
        clock.Advance(TimeSpan.FromSeconds(5));
        await DieAsync(source, clock);
        Assert.Equal(2, await DyingCalculation.OutboxAsync(Sql, Waiting));

        clock.Advance(RecalcOutbox.CallerGrace + TimeSpan.FromSeconds(1));
        await using var next = DyingCalculation.Process(Sql, clock);
        await DyingCalculation.DispatchAsync(next);

        Assert.Equal(JanuaryAndOctober, await ToldMonthsAsync(source));
        Assert.Equal(0, await DyingCalculation.OutboxAsync(Sql, Waiting));
    }

    /// <summary>The numbers of the replaced run are cleaned up before the dispatcher comes: nobody can say which months it had, so the whole year is told.</summary>
    /// <remarks>MUTATION: the handler takes a run without results for one that never had any - red: January only.</remarks>
    [Fact]
    [Trait("Finding", "G10")]
    public async Task A_replaced_run_cleaned_up_before_the_dispatcher_comes_tells_the_whole_year()
    {
        var (source, clock) = await DiedAsync();
        await ExecAsync($"DELETE FROM calc.CalculationResult WHERE PeriodKey = {source.PeriodKey.Value} AND DocumentId = {source.DocumentId}");

        clock.Advance(RecalcOutbox.CallerGrace + TimeSpan.FromSeconds(1));
        await using var next = DyingCalculation.Process(Sql, clock);
        await DyingCalculation.DispatchAsync(next);

        Assert.Equal(TheYear, await ToldMonthsAsync(source));
        Assert.Equal(0, await DyingCalculation.OutboxAsync(Sql, Waiting));
    }

    /// <summary>The document is gone, or its project is in the archive, when the dispatcher comes: nothing is asked for, and the intent ends.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Finding", "G10")]
    public async Task A_deleted_document_or_an_archived_project_ends_the_intent(bool deleted)
    {
        var (source, clock) = await DiedAsync();
        await ExecAsync(deleted
            ? (FormattableString)$"UPDATE itg.RecalcOutbox SET PayloadJson = JSON_MODIFY(PayloadJson, '$.documentId', -1)"
            : $"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Archived} WHERE Id = {source.ProjectId}");

        clock.Advance(RecalcOutbox.CallerGrace + TimeSpan.FromSeconds(1));
        await using var next = DyingCalculation.Process(Sql, clock);
        await DyingCalculation.DispatchAsync(next);

        Assert.Empty(await ToldMonthsAsync(source));
        Assert.Equal(1, await DyingCalculation.OutboxAsync(Sql, "DispatchedAt IS NOT NULL AND LastError IS NOT NULL"));
    }

    /// <summary>A calculation that reaches its end tells the readers itself and leaves nothing for the dispatcher.</summary>
    [Fact]
    [Trait("Finding", "G10")]
    public async Task A_calculation_that_ends_as_usual_leaves_no_intent()
    {
        await DyingCalculation.ClearOutboxAsync(Sql);
        var source = await SourceAsync();
        var (_, version) = await MethodologyAsync();
        await RunAsync(source, version, current: true, (0, 1), (0, 10));
        await using (var process = DyingCalculation.Process(Sql, new TestClock(Now)))
        {
            await CalculateInAsync(process, source);
        }

        Assert.Contains(source.PeriodKey.Value % 100, await ToldMonthsAsync(source));
        Assert.Equal(0, await DyingCalculation.OutboxAsync(Sql, Waiting));
    }

    /// <summary>The document is no source and has no submitted sheet: the same number of commands as without the outbox.</summary>
    [Fact]
    [Trait("Finding", "G10")]
    public async Task An_ordinary_calculation_pays_no_command_for_it()
    {
        await DyingCalculation.ClearOutboxAsync(Sql);
        await SourceAsync();   // some other template is a source, so the hook does not end at once
        var (_, version) = await MethodologyAsync();
        var counts = new List<int>();
        foreach (var withOutbox in new[] { false, false, true })
        {
            var document = await PlainAsync();
            await RunAsync(document, version, current: true, (0, 1));
            var counter = new DyingCalculation.Counter();
            await using var process = DyingCalculation.Process(Sql, new TestClock(Now), counter);
            await using (var warm = process.CreateAsyncScope())
            {
                _ = await warm.ServiceProvider.GetRequiredService<SourceBindingGateCache>()
                    .GetAsync(warm.ServiceProvider.GetRequiredService<EcrDbContext>(), CancellationToken.None);
            }

            counter.Commands.Clear();
            if (withOutbox)
            {
                await CalculateInAsync(process, document);
            }
            else
            {
                await using var scope = process.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
                await new RecalculationJob(
                        db, Runner(), Runs(db), SourceImpactCascadeParityTests.FormulaService(), new TestClock(Now),
                        jobs: scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>(),
                        audit: scope.ServiceProvider.GetRequiredService<IAuditWriter>(),
                        completionHook: scope.ServiceProvider.GetRequiredService<IRecalculationCompletionHook>())
                    .ExecuteAsync(RequestOf(document), Substitute.For<IJobProgress>(), CancellationToken.None);
            }

            counts.Add(counter.Commands.Count);
            Assert.DoesNotContain(counter.Commands, c => c.Contains("INSERT INTO itg.RecalcOutbox", StringComparison.Ordinal));
        }

        // The first one is not compared: it fills what the process keeps.
        Assert.Equal(counts[1], counts[2]);
    }

    /// <summary>January of a source with a number of October, calculated without a result by a process that ends after the switch.</summary>
    private async Task<(TestDocument Source, TestClock Clock)> DiedAsync()
    {
        await DyingCalculation.ClearOutboxAsync(Sql);
        var source = await SourceAsync();
        var (_, version) = await MethodologyAsync();
        await RunAsync(source, version, current: true, (0, 1), (0, 10));
        await EditAsync(source, [source.MonthColumnDefIds[0]]);
        var clock = new TestClock(Now);
        await DieAsync(source, clock);
        return (source, clock);
    }

    private async Task DieAsync(TestDocument source, TestClock clock)
    {
        var row = Assert.Single(await OwnAsync(source));
        var dies = new DyingCalculation.DiesAfterSwitch();
        await using var process = DyingCalculation.Process(Sql, clock, dies);
        Assert.NotNull(await Record.ExceptionAsync(() => CalculateInAsync(
            process, source, JsonSerializer.Deserialize<RecalculationRequest>(row.Payload!, JsonSerializerOptions.Web))));
        Assert.True(dies.Dead, "precondition: the calculation got past the switch");
    }

    private static Task CalculateInAsync(ServiceProvider process, TestDocument document, RecalculationRequest? request = null)
        => DyingCalculation.RunAsync(
            process, request ?? RequestOf(document), Runner(), Runs, SourceImpactCascadeParityTests.FormulaService());

    private static RecalculationRequest RequestOf(TestDocument document)
        => JsonSerializer.Deserialize<RecalculationRequest>(
            JsonSerializer.Serialize(new { documentId = document.DocumentId, projectId = document.ProjectId, periodKey = document.PeriodKey.Value }),
            JsonSerializerOptions.Web)!;

    private static NoNumbersRunner Runner() => new();

    /// <summary>The methodologies give nothing: no binding is left.</summary>
    private sealed class NoNumbersRunner : ICalculationRunner
    {
        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
            => Task.FromResult(new ModuleProfile());
    }

    private static RunCalculationHandler Runs(EcrDbContext db)
    {
        var clock = new TestClock(Now);
        return new RunCalculationHandler(
            Substitute.For<IPeriodStore>(), Substitute.For<IWorkflowStore>(), new CalculationResultStore(db, clock),
            Substitute.For<IBackgroundJobScheduler>(), new UnitOfWork(db), Substitute.For<IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(), clock);
    }

    private async Task<TestDocument> PlainAsync()
    {
        var document = await new TestDocumentBuilder(Sql.ConnectionString)
            .BuildAsync(periodKey: SourceDependencyWorld.Period(1), layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        await using var db = Sql.CreateContext();
        foreach (var period in await db.Periods.Where(p => p.ProjectId == document.ProjectId).ToListAsync())
        {
            period.AdvanceTo(PeriodState.Open, Now);
        }

        await db.SaveChangesAsync();
        return document;
    }
}
