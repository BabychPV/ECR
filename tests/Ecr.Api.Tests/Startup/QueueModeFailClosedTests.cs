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

    /// <summary>AC-U: the recalculation executor reader never maps an invalid value to InProcess either.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "fx-recalc-queue-mode-fail-closed")]
    [InlineData("Workers")]
    [InlineData("1")]
    public void Invalid_executor_is_an_error_not_InProcess(string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(JobLaneMap.ExecutorKey, value)])
            .Build();

        var failure = Assert.Throws<InvalidOperationException>(() => JobLaneMap.ReadExecutor(configuration));
        Assert.Contains("Jobs:Recalculation:Executor = «" + value + "»", failure.Message, StringComparison.Ordinal);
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
    /// AC-1: outside Development an unset mode is a startup problem naming the key; an explicit mode (Quartz included:
    /// a small install, PERF-12 warning) and Development without the key pass.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "fx-recalc-queue-mode-fail-closed")]
    [InlineData("Production", null, true)]
    [InlineData("Production", "", true)]
    [InlineData("Production", "  ", true)]
    [InlineData("Staging", null, true)]
    [InlineData("Production", "Database", false)]
    [InlineData("Production", "Quartz", false)]
    [InlineData("Development", null, false)]
    [InlineData("development", null, false)]
    [InlineData(null, null, false)]
    public void Unset_mode_outside_Development_stops_startup(string? environment, string? mode, bool expectProblem)
    {
        var problems = Ecr.Api.Options.EcrConfigurationValidation.Validate(Config(mode), environment);

        if (expectProblem)
        {
            var problem = Assert.Single(problems);
            Assert.StartsWith("Jobs:Queue:Mode = «»", problem, StringComparison.Ordinal);
            Assert.Contains("ECR_Jobs__Queue__Mode", problem, StringComparison.Ordinal);
            Assert.Contains(environment!, problem, StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(problems);
        }
    }

    /// <summary>The shipped appsettings.json carries no mode (the install states it); Development states Quartz itself.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "fx-recalc-queue-mode-fail-closed")]
    public void Shipped_settings_have_no_silent_Quartz_default()
    {
        var api = Path.Combine(RepositoryRoot(), "src", "Ecr.Api");
        Assert.Equal(string.Empty, ReadJsonMode(Path.Combine(api, "appsettings.json")));
        Assert.Equal("Quartz", ReadJsonMode(Path.Combine(api, "appsettings.Development.json")));
    }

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

    /// <summary>
    /// Review MED-2: an invalid mode or executor reaches the ECR log (Critical line of startup validation), not only an
    /// unhandled exception from service registration before the file log exists. Red on 31642ce21: registration threw
    /// from the strict reader, the captured log stayed empty.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "fx-recalc-queue-mode-fail-closed")]
    [InlineData("Jobs:Queue:Mode", "Databse")]
    [InlineData("Jobs:Queue:Mode", "1")]
    [InlineData("Jobs:Recalculation:Executor", "Workers")]
    public void Invalid_job_mode_is_logged_by_startup_validation(string key, string value)
    {
        var app = new EcrApiFactory(sql);
        var broken = app.WithWebHostBuilder(b => b.UseSetting(key, value));
        Exception? failure;
        try
        {
            failure = Record.Exception(() => broken.CreateClient().Dispose());
        }
        finally
        {
            _ = Record.Exception(broken.Dispose);
            _ = Record.Exception(app.Dispose);
        }

        var line = key + " = «" + value + "»";
        Assert.True(failure is not null, $"Started with {line}.");
        Assert.Contains(line, Flatten(failure!), StringComparison.Ordinal);
        Assert.Contains(app.ServerErrors, l => l.Contains(line, StringComparison.Ordinal) && l.Contains("ECR_", StringComparison.Ordinal));
    }

    /// <summary>Registration readers never throw (MED-2); invalid → the pre-PR default, which startup validation never lets run.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "fx-recalc-queue-mode-fail-closed")]
    [InlineData("Databse", JobQueueMode.Quartz)]
    [InlineData("database", JobQueueMode.Database)]
    [InlineData(null, JobQueueMode.Quartz)]
    public void Registration_reader_does_not_throw(string? value, JobQueueMode expected)
        => Assert.Equal(expected, DbBackgroundJobScheduler.ReadModeForRegistration(Config(value)));

    private static IConfiguration Config(string? mode)
        => new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(DbBackgroundJobScheduler.ModeKey, mode)])
            .Build();

    private static string? ReadJsonMode(string path)
    {
        using var document = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(path),
            new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
        return document.RootElement.GetProperty("Jobs").GetProperty("Queue").GetProperty("Mode").GetString();
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Ecr.sln")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Ecr.sln not found above " + AppContext.BaseDirectory);
    }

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
