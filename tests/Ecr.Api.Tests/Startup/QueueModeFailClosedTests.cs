// tests/Ecr.Api.Tests/Startup/QueueModeFailClosedTests.cs

using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Api.Tests.Startup;

/// <summary>
/// fx-recalc-queue-mode-fail-closed: the job queue mode (<c>Jobs:Queue:Mode</c>) never falls back to Quartz silently.
/// In-place continuation, cascade merging and SkipUnchanged work only with <c>Database</c>, so an install that lost the
/// key or has a typo in it must stop at startup with the key named, not run recalculation in the Api process.
/// </summary>
[Collection("SqlServer")]
public sealed class QueueModeFailClosedTests(SqlServerFixture sql)
{
    /// <summary>AC-2: an invalid value is an error in every environment, not Quartz (numbers included: "1" parsed as Database, "2" as an undefined mode).</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "fx-recalc-queue-mode-fail-closed")]
    [InlineData("Databse")]
    [InlineData("Quarts")]
    [InlineData("InProcess")]
    [InlineData("1")]
    [InlineData("2")]
    public void Invalid_mode_is_an_error_not_Quartz(string value)
    {
        var failure = Assert.Throws<InvalidOperationException>(() => DbBackgroundJobScheduler.ReadMode(Config(value)));

        Assert.Contains("Jobs:Queue:Mode = «" + value + "»", failure.Message, StringComparison.Ordinal);
        Assert.Contains("ECR_Jobs__Queue__Mode", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Valid names read case-insensitively; not set stays Quartz here (Development), startup validation refuses it elsewhere.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "fx-recalc-queue-mode-fail-closed")]
    [InlineData("Database", JobQueueMode.Database)]
    [InlineData("database", JobQueueMode.Database)]
    [InlineData(" Database ", JobQueueMode.Database)]
    [InlineData("Quartz", JobQueueMode.Quartz)]
    [InlineData("", JobQueueMode.Quartz)]
    [InlineData(null, JobQueueMode.Quartz)]
    public void Valid_or_unset_mode_is_read(string? value, JobQueueMode expected)
        => Assert.Equal(expected, DbBackgroundJobScheduler.ReadMode(Config(value)));

    /// <summary>
    /// AC-1: the real Program.cs in Production without the key does not start, and the reason names the key
    /// (log and exception). Red before the fix: the host started on the silent Quartz default of appsettings.json.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "fx-recalc-queue-mode-fail-closed")]
    public void Production_without_queue_mode_does_not_start_and_names_the_key()
    {
        var app = new EcrApiFactory(sql);
        var production = app.WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("Auth:DataProtection:AllowUnprotectedKeys", "true");
            b.UseSetting(DbBackgroundJobScheduler.ModeKey, string.Empty);
        });
        Exception? failure;
        try
        {
            failure = Record.Exception(() => production.CreateClient().Dispose());
        }
        finally
        {
            _ = Record.Exception(production.Dispose);
            _ = Record.Exception(app.Dispose);
        }

        Assert.True(failure is not null, "Production started without Jobs:Queue:Mode (silent Quartz).");
        Assert.Contains("Jobs:Queue:Mode = «»", Flatten(failure!), StringComparison.Ordinal);
        Assert.Contains(app.ServerErrors, l => l.Contains("Jobs:Queue:Mode = «»", StringComparison.Ordinal));
    }

    private static IConfiguration Config(string? mode)
        => new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(DbBackgroundJobScheduler.ModeKey, mode)])
            .Build();

    private static string Flatten(Exception root)
    {
        var parts = new List<string>();
        for (Exception? e = root; e is not null; e = e.InnerException)
        {
            parts.Add(e.Message);
            if (e is AggregateException aggregate)
            {
                parts.AddRange(aggregate.InnerExceptions.Select(i => i.Message));
            }
        }

        return string.Join(Environment.NewLine, parts);
    }
}
