using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// A recalculation that waited for old manual marks longer than the deferral limit says so: not a document lock that nobody
/// holds, and not "restart the job". In both queue modes.
/// </summary>
/// <remarks>Mutation: the envelope by the resource only (<see cref="JobDeferral.Envelope(JobDeferredException, TimeSpan)"/>) - both red.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "D-461")]
public sealed partial class ManualMarksDeferralTests(SqlServerFixture sql) : DbJobQueueTestsBase(sql)
{
    [Fact]
    public async Task Database_after_the_limit_the_job_names_the_manual_marks()
    {
        var clock = new TestClock(new DateTime(2026, 9, 30, 12, 0, 0, DateTimeKind.Utc));
        var services = new ServiceCollection();
        services.AddScoped(_ => Sql.CreateContext());
        services.AddSingleton<IClock>(clock);
        services.AddScoped<IJobQueue>(sp => new DbJobQueue(sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<IClock>()));
        services.AddScoped<IJobProgressStore>(sp => new JobProgressStore(sp.GetRequiredService<EcrDbContext>()));
        services.AddScoped<JobLeaseContext>();
        services.AddScoped<IJobLeaseContext>(sp => sp.GetRequiredService<JobLeaseContext>());
        services.AddSingleton<JobQueueSignal>();
        services.AddScoped<MarksWaitingJob>();
        await using var provider = services.BuildServiceProvider();

        string jobId;
        await using (var host = NewHost())
        {
            var since = clock.UtcNow.AddMinutes(-31).ToString("O", CultureInfo.InvariantCulture);
            jobId = (await host.Queue.EnqueueAsync(
                new JobEnqueueRequest(
                    typeof(MarksWaitingJob).FullName!, JobLanes.Default, $$"""{"{{JobDeferral.PayloadProperty}}":"{{since}}"}"""),
                CancellationToken.None)).JobId;
        }

        using var worker = new JobWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new JobWorkerOptions
            {
                Lanes = JobLanes.All,
                Role = JobProgressStore.CurrentRole,
                MaxConcurrency = 1,
                PollInterval = TimeSpan.FromMilliseconds(50),
                RenewInterval = TimeSpan.FromMilliseconds(200),
            },
            provider.GetRequiredService<JobQueueSignal>(),
            NullLogger<JobWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            JobProgress? row = null;
            for (var i = 0; i < 600 && row?.State != "Failed"; i++)
            {
                await Task.Delay(50);
                row = await RowAsync(jobId);
            }

            Assert.Equal("Failed", row?.State);
            AssertNamesTheMarks(row!.Message, row.Error);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Quartz_after_the_limit_the_job_names_the_manual_marks()
    {
        var now = new DateTime(2026, 9, 30, 12, 0, 0, DateTimeKind.Utc);
        var progress = Substitute.For<IJobProgressStore>();
        var services = new ServiceCollection();
        services.AddSingleton(progress);
        services.AddSingleton<IClock>(new TestClock(now));
        services.AddScoped<MarksWaitingJob>();
        await using var provider = services.BuildServiceProvider();

        var detail = Substitute.For<IJobDetail>();
        detail.Key.Returns(new JobKey("manual-marks-limit"));
        detail.JobDataMap.Returns(new JobDataMap
        {
            { QuartzJobScheduler.JobCodeKey, typeof(MarksWaitingJob).FullName! },
            { QuartzJobScheduler.PayloadKey, "null" },
        });
        var trigger = Substitute.For<ITrigger>();
        trigger.JobDataMap.Returns(new JobDataMap
        {
            { QuartzJobScheduler.RetryAttemptKey, "0" },
            { JobDeferral.QuartzSinceKey, now.AddMinutes(-31).Ticks.ToString(CultureInfo.InvariantCulture) },
        });
        var scheduler = Substitute.For<IScheduler>();
        var context = Substitute.For<IJobExecutionContext>();
        context.JobDetail.Returns(detail);
        context.Trigger.Returns(trigger);
        context.Scheduler.Returns(scheduler);

        await Assert.ThrowsAsync<JobExecutionException>(
            () => new QuartzJobAdapter(provider, NullLogger<QuartzJobAdapter>.Instance).Execute(context));

        var reported = progress.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IJobProgressStore.ReportAsync))
            .Select(c => c.GetArguments()[2] as string)
            .Last(m => m is not null);
        AssertNamesTheMarks(reported, error: null);
    }

    /// <summary>The refusal the protection gives a job (<see cref="ManualMarkProtection"/>).</summary>
    internal static ConcurrencyConflictException Refusal()
        => new(
            ErrorCodes.SheetBusy, "Manual values over formulas are not protected yet.",
            new Dictionary<string, object?> { ["messageKey"] = ManualMarkProtection.MessageKey });

    private static void AssertNamesTheMarks(string? message, string? error)
    {
        Assert.True(JobProgressMessageCodec.TryDecode(message, out var envelope), message);
        Assert.Equal(JobDeferral.ManualMarksKey, envelope.Key);
        Assert.DoesNotContain("ecr:recalc", message, StringComparison.Ordinal);
        Assert.DoesNotContain("resource", error ?? string.Empty, StringComparison.Ordinal);

        // What a person reads, in every language: the time waited is in the text and nothing is left unfilled.
        var texts = CatalogueRow().Matches(File.ReadAllText(SeedFile())).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        Assert.Equal(["en", "kz", "ru"], texts.Keys.Order(StringComparer.Ordinal));
        foreach (var (language, text) in texts)
        {
            var shown = envelope.Params!.Aggregate(text, (t, p) => t.Replace($"{{{p.Key}}}", p.Value, StringComparison.Ordinal));
            Assert.True(shown.Contains("00:31:00", StringComparison.Ordinal) && !shown.Contains('{', StringComparison.Ordinal), $"{language}: {shown}");
        }
    }

    private static string SeedFile()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory!.FullName, "src", "Ecr.Infrastructure", "Persistence", "Sql", "seed", "features", "HEALTH-manual-marks.sql");
    }

    [GeneratedRegex(@"\(N'jobs\.manualMarksNotMoved', N'(\w\w)', N'([^']+)'")]
    private static partial Regex CatalogueRow();
}

/// <summary>A recalculation refused because the manual marks are not moved, deferred the way both recalculation jobs do it.</summary>
public sealed class MarksWaitingJob : IBackgroundJob
{
    /// <inheritdoc />
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
        => throw RecalculationDocumentLock.LockWaitDeferral(ManualMarksDeferralTests.Refusal(), 1);
}
