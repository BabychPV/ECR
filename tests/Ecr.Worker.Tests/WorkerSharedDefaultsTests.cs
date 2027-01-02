// tests/Ecr.Worker.Tests/WorkerSharedDefaultsTests.cs

using Ecr.TestKit;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Worker.Tests;

/// <summary>
/// F429: the worker recalculates with the settings the Api ships. The step budget stood in the file of the Api only, so every month of a
/// year was a claim of its own and read again what is meant to be read once.
/// </summary>
/// <remarks>The reference is <c>src/Ecr.Api/appsettings.json</c> itself, not the copy inside the worker: a key added there and lost on the way is red.</remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Category", "LaneGuard")]
[Trait("Finding", "F429")]
public sealed class WorkerSharedDefaultsTests
{
    private static readonly string Root = RepositoryRoot();

    // Written out, not taken from the worker: a section it stops sharing is red here.
    private static readonly string[] Shared = ["Jobs:Recalculation", "Recalculation", "Calculations", "Collection"];

    [Fact]
    public void The_worker_has_every_recalculation_setting_of_the_Api_with_the_same_value()
    {
        var api = new ConfigurationBuilder().AddJsonFile(Path.Combine(Root, "src", "Ecr.Api", "appsettings.json")).Build();
        var worker = Worker(Path.Combine(Root, "src", "Ecr.Worker"));
        var shipped = Shared
            .SelectMany(section => api.GetSection(section).AsEnumerable())
            .Where(pair => pair.Value is not null && pair.Key != "Jobs:Recalculation:Executor")
            .ToList();

        Assert.Contains(shipped, pair => pair.Key == "Jobs:Recalculation:StepBudgetMs" && pair.Value != "0");
        Assert.All(shipped, pair => Assert.True(worker[pair.Key] == pair.Value, $"{pair.Key}: Api '{pair.Value}', worker '{worker[pair.Key]}'"));
        Assert.Null(worker["Jobs:Recalculation:Executor"]);
        Assert.Empty(WorkerConfigurationValidation.Validate(worker));
    }

    /// <summary>A key of these sections in the worker's own file is one the Api does not ship: the same key twice is a second source.</summary>
    [Fact]
    public void The_file_of_the_worker_repeats_no_setting_of_the_Api()
    {
        var own = new ConfigurationBuilder().AddJsonFile(Path.Combine(Root, "src", "Ecr.Worker", WorkerProgram.SettingsFile)).Build();

        Assert.Empty(own.AsEnumerable().Where(pair => pair.Value is not null).Select(pair => pair.Key).Intersect(WorkerSharedDefaults.Read().Keys));
    }

    [Fact]
    public void The_file_of_the_worker_and_the_site_stay_stronger()
    {
        var root = Directory.CreateTempSubdirectory("ecr-worker-shared-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "ECR", "config"));
            File.WriteAllText(
                Path.Combine(root, WorkerProgram.SettingsFile),
                """{ "Jobs": { "Recalculation": { "StepBudgetMs": 7, "YieldToSystemAfterMs": 8 } } }""");
            File.WriteAllText(WorkerProgram.SiteSettingsPath(root), """{ "Jobs": { "Recalculation": { "StepBudgetMs": 9 } } }""");

            var worker = Worker(root, root);

            Assert.Equal("9", worker["Jobs:Recalculation:StepBudgetMs"]);
            Assert.Equal("8", worker["Jobs:Recalculation:YieldToSystemAfterMs"]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // The folder of the site is an empty one: what this computer has in %ProgramData% is not part of the shipped settings.
    private static ConfigurationManager Worker(string content, string? site = null)
        => WorkerProgram.CreateBuilder(
            stub: null, contentRoot: content, commonApplicationData: site ?? Path.Combine(Path.GetTempPath(), "ecr-no-site-" + Guid.NewGuid().ToString("N")))
            .Configuration;

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "src", "Ecr.Api", "appsettings.json")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }
}
