// tests/Ecr.Api.Tests/ScriptMethodologyRunSqlTests.WholePress.cs
using System.Collections.Concurrent;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// PR5 evidence harness (integ-recalc-whole-doc-onejob): a "Recalculate whole document" press through the database queue — the
/// same claim → <see cref="IRecalculationJob"/> → continue/complete loop as the worker, with the real orchestrator and script
/// methodologies. <c>budget</c> = 0 is one month per claim (before PR5); a large budget runs the in-place chain of PR5.
/// </summary>
public sealed partial class ScriptMethodologyRunSqlTests
{
    private const int PressYear = 2099;

    /// <summary>A document with <paramref name="months"/> open months (from January), the same inputs in each, and three
    /// script methodologies that read a registry entry.</summary>
    private async Task<Fixture> ArrangeYearAsync(int months, int methodologies = 3)
    {
        var f = await ArrangeAsync((PressYear * 100) + 1);
        await InsertValuesAsync(f, ("gas", 10m), ("gas", 5m), ("oil", 7m));
        await using (var db = f.Builder.CreateContext())
        {
            for (var m = 2; m <= months; m++)
            {
                var instance = await f.Builder.AddPeriodInstanceAsync(f.Document, new PeriodKey((PressYear * 100) + m));
                var period = await db.Periods.SingleAsync(
                    p => p.ProjectId == f.Document.ProjectId && p.PeriodKeyValue == instance.PeriodKey.Value);
                period.AdvanceTo(PeriodState.Open, Now);
                string[] kinds = ["gas", "gas", "oil"];
                for (var i = 0; i < instance.RowIds.Count; i++)
                {
                    db.CellValues.Add(new CellValue(
                        new CellAddress(instance.PeriodKey, instance.RowIds[i], f.Document.ColumnDefIds[0]),
                        f.Document.TableDefId, new CellValueData { ValueString = kinds[i % kinds.Length] }));
                    db.CellValues.Add(new CellValue(
                        new CellAddress(instance.PeriodKey, instance.RowIds[i], f.Document.ColumnDefIds[1]),
                        f.Document.TableDefId, new CellValueData { ValueNumeric = (i + 1) * m }));
                }
            }

            db.RegistryDefs.Add(new RegistryDef(EcrCode.Create("RW_" + f.Tag), Name("reg"), isTemporal: false));
            await db.SaveChangesAsync();
        }

        for (var i = 1; i <= methodologies; i++)
        {
            var column = await AddCalculatedColumnAsync(f, $"WP{i}_{f.Tag}", ordinal: 60 + i);
            await PublishScriptAsync(
                f, $"W{i}",
                $"rows from {f.TableCode} where row.{f.C1} == \"gas\";\nvar e = entry(\"RW_{f.Tag}\", \"X\");\n"
                + $"output V{i}: kg = row.{f.C2} * {i};",
                [($"V{i}", column)]);
        }

        return f;
    }

    /// <summary>Result of one press: claims taken and SQL commands issued while the job ran (when measured).</summary>
    private sealed record WholePress(int Claims, IReadOnlyList<string> Commands);

    /// <summary>Enqueues the whole-document press (the button payload) and runs it to the end as the worker would.</summary>
    private async Task<WholePress> PressWholeDocumentAsync(
        Fixture f, int budget, bool measure = false, IJobProgress? progress = null)
    {
        // A press counts reads, not seconds: the process-wide metadata cache of the press's provider keeps a draft template's
        // snapshot and revision for 30 min (production: 5 s window), so no wall-clock reload lands inside a press, however slow
        // the machine. Every press gets its own provider, i.e. its own caches.
        await using var provider = Provider(services => services.AddSingleton(new Ecr.Infrastructure.Caching.CacheLifetimes(
            TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30), revision: TimeSpan.FromMinutes(30))));
        string jobId;
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();
            var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
            var scheduler = new DbBackgroundJobScheduler(
                queue, new QuartzJobScheduler(null, new JobProgressStore(db), new Ecr.Infrastructure.SystemClock()), new JobQueueSignal());
            jobId = await scheduler.EnqueueCoalescedAsync<IRecalculationJob>(
                RecalculateDocumentHandler.YearScopedTargetOf(f.Document.DocumentId, PressYear, null),
                new
                {
                    f.Document.DocumentId,
                    SheetDefId = (int?)null,
                    PeriodKey = (int?)null,
                    Year = PressYear,
                    TriggeredByUserId = 7,
                    ForceFull = true,
                    ScreenPeriods = new[] { f.Document.PeriodKey.Value },
                },
                CancellationToken.None,
                7);
        }

        var texts = new ConcurrentQueue<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (!MeasuringCommands.Value)
            {
                return false;
            }

            texts.Enqueue(command.CommandText ?? string.Empty);
            return true;
        });

        var claims = 0;
        while (true)
        {
            await using var scope = provider.CreateAsyncScope();
            var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
            var claimed = await queue.ClaimAsync(
                [JobLanes.Recalc], "test/whole-press", JobQueueLimits.DefaultLease, CancellationToken.None);
            if (claimed is null)
            {
                break;
            }

            Assert.Equal(jobId, claimed.Claim.JobId);
            claims++;
            scope.ServiceProvider.GetRequiredService<JobLeaseContext>().Bind(claimed.Claim);
            var job = (RecalculationJob)scope.ServiceProvider.GetRequiredService<IRecalculationJob>();

            // The budget comes from configuration (a static of the process); the instance takes it here, not the whole process.
            typeof(RecalculationJob).GetProperty(nameof(RecalculationJob.StepBudgetMs))!.SetValue(job, budget);
            typeof(RecalculationJob).GetProperty(nameof(RecalculationJob.YieldToQueuedAfterMs))!.SetValue(job, 0);

            MeasuringCommands.Value = measure;
            try
            {
                await job.ExecuteAsync(claimed.PayloadJson, progress ?? new NoOpProgress(), CancellationToken.None);
                MeasuringCommands.Value = false;
                Assert.True(await queue.CompleteAsync(claimed.Claim, CancellationToken.None));
            }
            catch (JobContinuedException next)
            {
                MeasuringCommands.Value = false;
                Assert.True(await queue.ContinueAsync(
                    claimed.Claim, next.PayloadJson, next.Delay, next.SettleThrough, CancellationToken.None));
            }
            finally
            {
                MeasuringCommands.Value = false;
            }
        }

        if (measure)
        {
            counter.AssertObserved();
        }

        return new WholePress(claims, [.. texts]);
    }

    /// <summary>Current results of the document: period → "output|row|value" lines, ordered (exact decimal text).</summary>
    private async Task<SortedDictionary<int, List<string>>> CurrentResultsAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        var periods = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == f.Document.DocumentId
                        && r.Status == Ecr.Domain.Entities.Calculations.CalculationRun.CurrentStatus && r.PeriodKey != null)
            .Select(r => r.PeriodKey!.Value)
            .ToListAsync();
        var store = new CalculationResultStore(db, new TestClock(Now));
        var results = new SortedDictionary<int, List<string>>();
        foreach (var period in periods.Distinct())
        {
            var rows = await store.ReadCurrentAsync(f.Document.DocumentId, period, CancellationToken.None);
            results[period] = [.. rows
                .Select(r => string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"{r.OutputCode}|{r.SourceRowKey}|{r.Value}|{r.UnitId}"))
                .Order(StringComparer.Ordinal)];
        }

        return results;
    }
}
