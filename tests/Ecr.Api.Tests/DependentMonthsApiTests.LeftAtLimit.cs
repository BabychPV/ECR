using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-host-stop-limit: a recalculation that does not end by its cancellation is still running when the service has reached
/// <c>Jobs:ShutdownTimeoutSeconds</c>, and ends with the process. Its row stays open. The next process does the work, once, and until then the
/// old number is not shown as a current one.
/// </summary>
public sealed partial class DependentMonthsApiTests
{
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-host-stop-limit")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recalculation_left_running_at_the_limit_of_the_stop_is_done_once_by_the_next_process(bool databaseQueue)
    {
        var s = await ArrangeAsync(readerOnOtherSheet: true).ConfigureAwait(true);
        await ShowInReaderAsync(s).ConfigureAwait(true);
        using (var settled = Boot(databaseQueue: databaseQueue))
        {
            using var writer = await SignInAsync(settled, s.Writer).ConfigureAwait(true);
            _ = await ExpectAsync(settled, HttpStatusCode.OK, PatchAsync(writer, s, (Fuel, 50m))).ConfigureAwait(true);
            await DocumentRecalculationWait.UntilSettledAsync(settled, s.Doc.DocumentId, March).ConfigureAwait(true);
            await UntilNothingIsOpenAsync(s).ConfigureAwait(true);
        }

        Assert.Equal([(March, 50m)], await ShownAsync(s, otherSheet: true).ConfigureAwait(true));

        var stubborn = new StubbornWork();
        try
        {
            var left = await LeaveAtTheLimitAsync(s, stubborn, databaseQueue).ConfigureAwait(true);
            var runs = new FormulaRuns();
            using var app = Boot(
                services =>
                {
                    services.AddSingleton(runs);
                    services.AddScoped<FormulaRecalculationJob>();
                    services.AddScoped<IFormulaRecalculationJob, CountedFormulaJob>();
                },
                databaseQueue);
            using var reader = await SignInAsync(app, s.Writer).ConfigureAwait(true);

            var silent = new List<string>();
            var seen = new List<string>();
            var watch = Stopwatch.StartNew();
            while (await ShownAsync(s, otherSheet: true).ConfigureAwait(true) is [(March, 50m)])
            {
                var status = await ExpectAsync(app, HttpStatusCode.OK, reader.GetAsync(new Uri(
                    $"/api/v1/documents/{s.Doc.DocumentId.ToString(CultureInfo.InvariantCulture)}/calc-status?periodKey={March}",
                    UriKind.Relative))).ConfigureAwait(true);
                var facts = JsonDocument.Parse(status).RootElement;
                var told = facts.GetProperty("resultsStale").ValueKind == JsonValueKind.True
                    || facts.GetProperty("staleMonths").GetArrayLength() > 0 || facts.GetProperty("activeJobs").GetArrayLength() > 0;
                if (seen.Count == 0 || !seen[^1].EndsWith(status, StringComparison.Ordinal))
                {
                    seen.Add($"{watch.Elapsed.TotalSeconds:0.0} s: {status}");
                }

                // The number may have come between the two answers.
                if (!told && await ShownAsync(s, otherSheet: true).ConfigureAwait(true) is [(March, 50m)])
                {
                    silent.Add($"{watch.Elapsed.TotalSeconds:0.0} s");
                }

                if (watch.Elapsed > TimeSpan.FromMinutes(4))
                {
                    break;
                }

                await Task.Delay(500).ConfigureAwait(true);
            }

            var took = watch.Elapsed;
            await UntilNothingIsOpenAsync(s).ConfigureAwait(true);
            var shown = await ShownAsync(s, otherSheet: true).ConfigureAwait(true);
            var mine = runs.Payloads.Where(p => p.Contains($"\"documentId\":{s.Doc.DocumentId},", StringComparison.OrdinalIgnoreCase)).ToArray();
            await using var db = s.Builder.CreateContext();
            var rows = await db.JobProgresses.AsNoTracking().Where(j => j.DocumentId == s.Doc.DocumentId)
                .OrderBy(j => j.CreatedAt).ToListAsync().ConfigureAwait(true);
            var text = $"database {databaseQueue}, after {took.TotalSeconds:0} s: {string.Join(",", shown)}\nleft: {string.Join("; ", left)}"
                + $"\nruns: {string.Join("\n      ", runs.Payloads)}"
                + $"\nrows: {string.Join("\n      ", rows.Select(j => $"{j.JobId} {j.State} attempt {j.Attempt} error {j.Error}"))}"
                + $"\nstatus: {string.Join("\n        ", seen)}\nsilent at: {string.Join(", ", silent)}\n{app.ErrorsText}";

            Assert.True(shown is [(March, 77m)], $"The next process has not calculated the change. {text}");
            Assert.True(mine.Length == 1, $"The work was done {mine.Length} times. {text}");
            Assert.True(silent.Count == 0, $"The old number looked current. {text}");
            foreach (var job in rows.Where(j => left.Contains(j.JobId)))
            {
                // Its own row goes on (queue in the database), or it is closed with a reason (queue in memory).
                Assert.True(
                    databaseQueue
                        ? job.State == "Succeeded"
                        : job.State == "Failed" && JobProgressMessageCodec.TryDecode(job.Error, out var reason) && reason.Key == "jobs.applicationRestarted",
                    $"The row of the job that was left says nothing. {text}");
            }
        }
        finally
        {
            stubborn.End.TrySetResult();
        }
    }

    /// <summary>A process saves 77, its recalculation ignores the stop, and the process is gone at the limit.</summary>
    /// <returns>The jobs whose rows are still open.</returns>
    private async Task<string[]> LeaveAtTheLimitAsync(Scenario s, StubbornWork stubborn, bool databaseQueue)
    {
        const int Limit = 8;
        using (var app = Boot(
                   services =>
                   {
                       services.AddSingleton(stubborn);
                       services.AddScoped<IFormulaRecalculationJob, StubbornFormulaJob>();
                   },
                   databaseQueue,
                   Limit))
        {
            using var writer = await SignInAsync(app, s.Writer).ConfigureAwait(false);
            _ = await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(writer, s, (Fuel, 77m))).ConfigureAwait(false);
            await stubborn.Started.Task.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);

            var host = app.Services.GetRequiredService<IHostApplicationLifetime>();
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var registration = host.ApplicationStopped.Register(() => ended.TrySetResult()).ConfigureAwait(false);
            var watch = Stopwatch.StartNew();
            host.StopApplication();
            await ended.Task.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(Limit * 2), $"The host stopped after {watch.Elapsed.TotalSeconds:0.0} s, its limit is {Limit} s.");
        }

        await using var db = s.Builder.CreateContext();
        var left = await db.JobProgresses.AsNoTracking()
            .Where(j => j.DocumentId == s.Doc.DocumentId && j.State == "Running").Select(j => j.JobId).ToArrayAsync().ConfigureAwait(false);
        Assert.True(left.Length == 1, $"One job was left running, its row should be open: {string.Join("; ", left)}");

        // All hosts of a test run are one process, so the row gets the identifier of another one: the process that is gone.
        var gone = JobProgressStore.InstanceIdOf(JobProgressStore.CurrentHostName, JobProgressStore.CurrentRole, Guid.NewGuid());
        await db.JobProgresses.Where(j => left.Contains(j.JobId))
            .ExecuteUpdateAsync(j => j.SetProperty(x => x.InstanceId, gone)).ConfigureAwait(false);
        return left;
    }

    /// <summary>The recalculation that does not listen.</summary>
    private sealed class StubbornWork
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The end of the test: nothing of the job stays behind in the test run.</summary>
        public TaskCompletionSource End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class StubbornFormulaJob(StubbornWork work) : IFormulaRecalculationJob
    {
        /// <inheritdoc />
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        {
            work.Started.TrySetResult();
            return work.End.Task;
        }
    }

    private sealed class FormulaRuns
    {
        public ConcurrentQueue<string> Payloads { get; } = new();
    }

    /// <summary>The recalculation of the product, counted.</summary>
    private sealed class CountedFormulaJob(FormulaRecalculationJob job, FormulaRuns runs) : IFormulaRecalculationJob
    {
        /// <inheritdoc />
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        {
            runs.Payloads.Enqueue(payload as string ?? JsonSerializer.Serialize(payload, JsonSerializerOptions.Web));
            return job.ExecuteAsync(payload, progress, ct);
        }
    }
}
