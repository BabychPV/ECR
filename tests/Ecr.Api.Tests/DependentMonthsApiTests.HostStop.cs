using System.Net;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-missed-month-looks-current: the service is stopped while a job of formulas runs. Its recalculation is stored for the next process
/// (<c>LostRecalculations</c>), so the job is over here and its row is closed. A row that stays open looks like a job lost by a crash, and the
/// next stop or start queues every recalculation since then again.
/// </summary>
public sealed partial class DependentMonthsApiTests
{
    [Theory]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-memory-queue-lost-on-restart")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stopping_the_service_closes_the_row_of_a_running_formula_job(bool inDatabase)
    {
        var s = await ArrangeAsync(readerOnOtherSheet: true).ConfigureAwait(true);
        await ShowInReaderAsync(s).ConfigureAwait(true);
        using (var settled = Boot())
        {
            using var writer = await SignInAsync(settled, s.Writer).ConfigureAwait(true);
            _ = await ExpectAsync(settled, HttpStatusCode.OK, PatchAsync(writer, s, (Fuel, 50m))).ConfigureAwait(true);
            await DocumentRecalculationWait.UntilSettledAsync(settled, s.Doc.DocumentId, March).ConfigureAwait(true);
        }

        await using var db = s.Builder.CreateContext();
        var standing = new StandingWork(inDatabase);
        var app = Boot(services =>
        {
            services.AddSingleton(standing);
            services.AddScoped<IFormulaRecalculationJob, InterruptedFormulaJob>();
        });
        List<string> jobs;
        string? endedWith;
        List<(string JobId, string State)> rows;
        using (app)
        {
            using var writer = await SignInAsync(app, s.Writer).ConfigureAwait(true);
            _ = await ExpectAsync(app, HttpStatusCode.OK, PatchAsync(writer, s, (Fuel, 77m))).ConfigureAwait(true);
            await standing.Started.Task.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(true);
            jobs = await db.JobProgresses.AsNoTracking()
                .Where(j => j.DocumentId == s.Doc.DocumentId && j.State == "Running").Select(j => j.JobId).ToListAsync().ConfigureAwait(true);

            await StopAsTheServiceDoesAsync(app).ConfigureAwait(true);

            // Before the host is disposed: from here on the process of the service ends, whatever still runs.
            endedWith = standing.EndedWith;
            rows = (await db.JobProgresses.AsNoTracking()
                    .Where(j => jobs.Contains(j.JobId)).Select(j => new { j.JobId, j.State }).ToListAsync().ConfigureAwait(true))
                .ConvertAll(j => (j.JobId, j.State));
        }

        Assert.NotEmpty(jobs);
        var text = $"{string.Join("; ", rows)}; the job ended with {endedWith ?? "nothing yet"}\n{app.ErrorsText}";

        Assert.True(endedWith is not null, $"The service has not waited for its running job: {text}");
        Assert.True(rows.TrueForAll(r => r.State is not ("Running" or "Queued")), $"The job is over, and its row is open: {text}");
    }

    /// <summary>
    /// Stops the host by its own signal, as the service control does, and waits until it says it has stopped. Disposing the factory is no
    /// such stop: it stops the host a second time beside <c>app.Run()</c>, and the container may be gone while a job still ends.
    /// </summary>
    private static async Task StopAsTheServiceDoesAsync(EcrApiFactory app)
    {
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = lifetime.ApplicationStopped.Register(() => stopped.TrySetResult()).ConfigureAwait(false);
        lifetime.StopApplication();
        await stopped.Task.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
    }

    /// <summary>What the job of the test does until it is stopped.</summary>
    /// <param name="inDatabase">It waits for the database; otherwise for its token only.</param>
    private sealed class StandingWork(bool inDatabase)
    {
        /// <summary>The job runs.</summary>
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The job waits for the database.</summary>
        public bool InDatabase { get; } = inDatabase;

        /// <summary>How the job ended.</summary>
        public string? EndedWith { get; set; }
    }

    /// <summary>A formula job that calculates nothing until it is stopped.</summary>
    private sealed class InterruptedFormulaJob(StandingWork work, EcrDbContext db) : IFormulaRecalculationJob
    {
        /// <inheritdoc />
        public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        {
            try
            {
                var waiting = work.InDatabase
                    ? db.Database.ExecuteSqlRawAsync("WAITFOR DELAY '00:01:00'", ct)
                    : Task.Delay(Timeout.InfiniteTimeSpan, ct);
                work.Started.TrySetResult();
                await waiting.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                work.EndedWith = ex.GetType().Name;
                throw;
            }
        }
    }
}
