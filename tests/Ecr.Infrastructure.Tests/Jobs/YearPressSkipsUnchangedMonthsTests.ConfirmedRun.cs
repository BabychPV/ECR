// tests/Ecr.Infrastructure.Tests/Jobs/YearPressSkipsUnchangedMonthsTests.ConfirmedRun.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <content>H20: a month whose last calculation changed nothing keeps its older run; that calculation counts all the same.</content>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    /// <summary>
    /// March changed its numbers, then May was calculated without a change and kept its run, then March too. The pass of the scripts of May may be left
    /// out: May has seen the change, although the number of its run is smaller than that of the change. If March changed only after the calculation of
    /// May, May needs its pass.
    /// </summary>
    /// <remarks>MUTATION: <c>ChangedAfter(previous.LastCalculation)</c> to <c>ChangedAfter(previous.Id)</c> in <c>NeededBecauseAsync</c> - red.</remarks>
    [Theory]
    [Trait("Requirement", "H20")]
    [InlineData(false, "numbers did not change: 202605;")]
    [InlineData(true, "they read a change: 202605;")]
    public async Task Watching_counts_a_calculation_that_kept_the_older_run(bool changedAfterMay, string expected)
    {
        var (builder, document) = await ArrangeAsync();
        var numbers = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            numbers.Add(await UsedRunNumberAsync(document.DocumentId, document.ProjectId));
        }

        var (change, may) = changedAfterMay ? (numbers[1], numbers[0]) : (numbers[0], numbers[1]);
        await using (var db = Sql.CreateContext())
        {
            var entry = $"{{\"run\":{change.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"columns\":null}}";
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE calc.CalculationRun SET ModulesProfileJson = JSON_MODIFY(ModulesProfileJson, '$.confirmedRun', {may})
                 WHERE DocumentId = {document.DocumentId} AND PeriodKey = 202605 AND Status = N'Current'
                """));
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE calc.CalculationRun
                   SET ModulesProfileJson = JSON_MODIFY(
                           JSON_MODIFY(ModulesProfileJson, '$.confirmedRun', {numbers[2]}), 'append $.numbersChanged.changes', JSON_QUERY({entry}))
                 WHERE DocumentId = {document.DocumentId} AND PeriodKey = 202603 AND Status = N'Current'
                   AND JSON_QUERY(ModulesProfileJson, '$.numbersChanged.changes') IS NOT NULL
                """));
        }

        var log = new RecordingLogger();
        _logger = log;
        await using var host = NewHost();
        await Scheduler(host).EnqueueCoalescedAsync<IRecalculationJob>(
            RecalculateDocumentHandler.TargetOf(document.DocumentId, new PeriodKey(202605)),
            new { document.DocumentId, PeriodKey = 202605, TriggeredByUserId = Presser, ForeignOwnerPass = true },
            CancellationToken.None, Presser);
        var steps = new List<int>();
        Assert.True(await StepAsync(builder, host, Press, steps, null));

        Assert.Equal([202605], steps);
        var summary = Assert.Single(log.Entries, e => e.Text.StartsWith("Later months:", StringComparison.Ordinal));
        Assert.Contains(expected, summary.Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// The numbers of April come out the same, so it is judged inside its switch. A fault of the judging alone touches nothing. If the server has ended the
    /// transaction with it (a deadlock), there is nothing left to commit: the job is put off and starts again, it does not fail.
    /// </summary>
    /// <remarks>MUTATION: <c>WatchLaterMonthAsync</c> does not look at the transaction after a fault - red in the second row.</remarks>
    [Theory]
    [Trait("Requirement", "H20")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_fault_of_the_watching_inside_the_switch_does_not_fail_the_job(bool endsTheTransaction)
    {
        var (builder, document) = await ArrangeAsync();
        var (changed, read) = (await ComputedColumnAsync(document), await ComputedColumnAsync(document));
        await ReadsAsync(document, read, kind: 5, offset: 3);
        await RecalculatedAsync(document, 202603, changed, Baseline.AddMinutes(1));
        _runnerFactory = _ => new KeepingRunner(builder, _methodologyVersionId, _unitId);
        var seen = new SeenContext();
        _interceptor = seen;
        var insideSwitch = 0;
        _beforeWatching = month =>
        {
            var database = seen.Last!.Database;
            if (database.CurrentTransaction is null)
            {
                return;
            }

            insideSwitch++;
            if (endsTheTransaction)
            {
                database.ExecuteSqlRaw("ROLLBACK TRANSACTION; THROW 51205, N'test: the server has ended the transaction', 1;");
            }

            throw new InvalidOperationException($"test: watching {month}");
        };

        if (!endsTheTransaction)
        {
            Assert.Empty(await CascadeAsync(builder, document, Press, 202603));
            Assert.Equal(3, insideSwitch);
            Assert.Equal([202603, 202604, 202605, 202606], await CurrentPeriodsStartedAtAsync(document.DocumentId, Press));
            return;
        }

        var refused = await Record.ExceptionAsync(() => CascadeAsync(builder, document, Press, 202603));

        // Not left to the other tests of the queue.
        await ExecAsync("UPDATE itg.JobProgress SET State = N'Cancelled' WHERE JobId = @id;", _lastCascade);
        Assert.Equal(1, insideSwitch);
        // The step names what stalled the database and keeps the answer of the job inside (NamingTheStallAsync).
        Assert.IsType<JobDeferredException>(refused?.InnerException);
        Assert.Equal(Months, await CurrentPeriodsAsync(document.DocumentId));
        Assert.Equal([202603], await CurrentPeriodsStartedAtAsync(document.DocumentId, Press));
    }

    /// <summary>The context of the job, by its last read.</summary>
    private sealed class SeenContext : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public DbContext? Last { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Last = eventData.Context;
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Gives the numbers of <see cref="WritingRunner"/> and, as the real one does, does not write what the present run holds already.</summary>
    private sealed class KeepingRunner(TestDocumentBuilder builder, int versionId, int unitId) : ICalculationRunner
    {
        public async Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey, IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress,
            CancellationToken ct)
        {
            await using var db = builder.CreateContext();
            var store = new CalculationResultStore(db, new TestClock(Press));
            List<CalculationOutput> outputs =
            [
                new CalculationOutput(documentId, "R-1", [new CalculationOutputValue(versionId, null, "tons", periodKey.Sequence, unitId)], []),
            ];
            if (!await store.KeepUnchangedAsync(calculationRunId, outputs, Ecr.Domain.Enums.TraceLevel.Full, ct))
            {
                await store.WriteResultsAsync(calculationRunId, outputs, ct);
                await db.SaveChangesAsync(ct);
            }

            return new ModuleProfile();
        }
    }

    /// <summary>The number of a calculation that changed nothing: its run is gone.</summary>
    private async Task<long> UsedRunNumberAsync(long documentId, int projectId)
    {
        await using var db = Sql.CreateContext();
        var run = new CalculationRun(projectId, 202605, Presser, Baseline.AddMinutes(1), documentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        db.CalculationRuns.Remove(run);
        await db.SaveChangesAsync();
        return run.Id;
    }
}
