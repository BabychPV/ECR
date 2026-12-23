// tests/Ecr.Api.Tests/Startup/SeedOnlyStartTests.cs
using System.Diagnostics;
using Ecr.Api.Startup;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-upgrade-start-leaves-failed-job: the start of the application for the seed alone (<c>setup-dev-db.ps1 -Upgrade</c>) took the rebuild of the
/// report views and was killed a minute later, so every update left one failed job. With <c>Startup:SeedOnly</c> the process ends by itself after
/// the seed, and no job is queued or taken; the ordinary start queues the rebuild as before.
/// </summary>
/// <remarks>The real process is started: that it ends at all, and with code 0, is what the script relies on.</remarks>
[Collection("SqlServer")]
public sealed class SeedOnlyStartTests(SqlServerFixture sql)
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(4);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Seed_only_start_ends_with_0_and_leaves_no_job_behind()
    {
        var before = await JobsAsync();

        var (code, output) = await RunAsync(seedOnly: "true");

        Assert.True(code == 0, $"exit code {code}: {output}");
        Assert.Contains("Startup: seed only", output, StringComparison.Ordinal);
        Assert.Contains("Startup: step '4 seed'", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Now listening on", output, StringComparison.Ordinal);
        Assert.Equal(before, await JobsAsync());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Ordinary_start_after_it_queues_the_rebuild_of_the_views_once()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        using var baseFactory = new EcrApiFactory(sql);
        using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IBackgroundJobScheduler>();
            services.AddSingleton(jobs);
        }));
        using var client = factory.CreateClient();

        Assert.DoesNotContain(baseFactory.ServerLog, line => line.Contains("Startup: seed only", StringComparison.Ordinal));
        await jobs.Received(1).EnqueueCoalescedAsync<IReportViewsJob>(ReportViewsTarget.All, Arg.Any<object?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_misspelt_value_stops_the_start_and_names_the_key()
    {
        var (code, output) = await RunAsync(seedOnly: "ture");

        Assert.NotEqual(0, code);
        Assert.Contains(StartupSequence.SeedOnlyKey, output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_seed_that_fails_ends_with_a_non_zero_code()
    {
        // setup-dev-db.ps1 throws on any exit code but 0 of the seed process; here the database cannot be reached, so the seed fails.
        var (code, output) = await RunAsync(seedOnly: "true", connection: "Server=127.0.0.1,1;Database=NoSuchDb;User Id=x;Password=x;TrustServerCertificate=True;Connect Timeout=3");

        Assert.NotEqual(0, code);
        Assert.DoesNotContain("Startup: seed only", output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void An_empty_value_is_not_set_and_does_not_throw()
    {
        var empty = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [StartupSequence.SeedOnlyKey] = string.Empty }).Build();

        Assert.False(StartupSequence.IsSeedOnly(empty));
    }

    private async Task<string[]> JobsAsync()
    {
        await using var db = sql.CreateContext();
        return await db.JobProgresses.AsNoTracking().OrderBy(p => p.JobId).Select(p => p.JobId).ToArrayAsync();
    }

    private async Task<(int Code, string Output)> RunAsync(string seedOnly, string? connection = null)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Ecr.Api.dll"));

        // As setup-dev-db.ps1 starts it: Production, the in-process queue, a development key ring.
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        start.Environment["ECR_ConnectionStrings__Ecr"] = connection ?? sql.ConnectionString;
        start.Environment["ECR_Schema__StartupMode"] = "Validate";
        start.Environment["ECR_Auth__DataProtection__AllowUnprotectedKeys"] = "true";
        start.Environment["ECR_Jobs__Queue__Mode"] = "Quartz";
        start.Environment["ECR_Startup__SeedOnly"] = seedOnly;

        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(Limit);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"the process did not end within {Limit}: {await output}");
        }

        return (process.ExitCode, await output + await error);
    }
}
