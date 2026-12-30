using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Every kind of job says who it is queued for (<see cref="JobAsking"/>, F390): without it a new button starts work that "My tasks" of the
/// person never shows once it has succeeded.
/// </summary>
[Trait(TestCategories.Category, TestCategories.Architecture)]
public sealed class JobAskingRuleTests
{
    private static readonly string[] Projects = ["Ecr.Application", "Ecr.Infrastructure"];

    [Fact]
    public void Every_kind_of_job_has_a_decision()
    {
        var kinds = new[] { typeof(IBackgroundJob).Assembly, typeof(EcrDbContext).Assembly }
            .SelectMany(a => a.GetTypes())
            .Where(t => t is { IsInterface: true, IsGenericType: false } && t != typeof(IBackgroundJob) && typeof(IBackgroundJob).IsAssignableFrom(t))
            .ToList();
        Assert.True(kinds.Count > 20, "The kinds of jobs are not found.");

        var undecided = kinds.Where(k => !JobAsking.Kinds.ContainsKey(k)).Select(k => k.Name).Order(StringComparer.Ordinal).ToList();
        Assert.True(
            undecided.Count == 0,
            "Add to JobAsking.Kinds who queues it: a person (then AskedByAsync at that place) or the system: " + string.Join(", ", undecided));
    }

    [Fact]
    public void A_kind_that_a_person_asks_for_is_recorded_where_it_is_queued()
    {
        var root = RepositoryRoot();
        var texts = Projects
            .SelectMany(p => Directory.EnumerateFiles(Path.Combine(root, "src", p), "*.cs", SearchOption.AllDirectories))
            .Select(File.ReadAllText)
            .Where(t => t.Contains("AskedByAsync(", StringComparison.Ordinal) || t.Contains("MarkAskedAsync(", StringComparison.Ordinal))
            .ToList();

        var forgotten = JobAsking.Kinds
            .Where(k => k.Value != JobAsker.System)
            .Select(k => k.Key.Name)
            .Where(name => !texts.Exists(t => Regex.IsMatch(t, $@"Enqueue\w*Async<{name}>")))
            .ToList();
        Assert.True(forgotten.Count == 0, "Nothing records who asked for: " + string.Join(", ", forgotten));
    }

    [Fact]
    public void A_kind_that_only_a_person_asks_for_is_queued_nowhere_without_the_record()
    {
        var root = RepositoryRoot();
        var bare = new List<string>();
        foreach (var file in Projects.SelectMany(p => Directory.EnumerateFiles(Path.Combine(root, "src", p), "*.cs", SearchOption.AllDirectories)))
        {
            var text = File.ReadAllText(file);
            bare.AddRange(JobAsking.Kinds
                .Where(k => k.Value == JobAsker.Person && Regex.IsMatch(text, $@"Enqueue\w*Async<{k.Key.Name}>"))
                .Where(_ => !text.Contains("AskedByAsync(", StringComparison.Ordinal) && !text.Contains("MarkAskedAsync(", StringComparison.Ordinal))
                .Select(k => $"{Path.GetFileName(file)}: {k.Key.Name}"));
        }

        Assert.True(bare.Count == 0, string.Join("; ", bare));
    }

    /// <summary>A save costs no command more and starts nothing that anybody asked for.</summary>
    [Theory]
    [InlineData("PatchCellsHandler.cs")]
    [InlineData("CreateRowHandler.cs")]
    [InlineData("DeleteRowHandler.cs")]
    [InlineData("DocumentHeaderHandlers.cs")]
    public void A_save_records_no_request(string file)
    {
        var path = Assert.Single(Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "Ecr.Application"), file, SearchOption.AllDirectories));
        var text = File.ReadAllText(path);
        Assert.Contains("jobs", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Asked", text, StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln is not found.");
    }
}
