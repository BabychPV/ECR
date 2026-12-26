using System.Globalization;
using System.Net.Http.Json;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// Sweep F-1: the revision of the dependency graph contains the moment of the last save of a draft, so every save starts a new graph under a
/// new key, and the old ones stay in memory (the graph for half an hour, its last good copy for four hours). The number of kept graphs must
/// not grow with the number of saves.
/// </summary>
/// <remarks>
/// Counted in the cache of the application of the test, which nobody else uses. The saves go through the API; the graph is read after each
/// one, as the next edit or recalculation does. The window in which a revision is remembered is switched off: on a server it holds five
/// seconds, so there the saves of five seconds give one graph. The sizes are only printed.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "sweep-F-1")]
public sealed class DraftSaveGraphMemoryTests(SqlServerFixture sql, ITestOutputHelper output)
{
    private const int Cycles = 20;

    /// <summary>How many graphs a cache with a bound may hold: the present one, the one before it, and some room.</summary>
    private const int MaxGraphs = 4;

    private const string Prefix = "dependency-graph:";
    private const string MemoizedRevision = "dependency-graph:rev";

    /// <summary>Control: the same reads without a save keep one graph. Green before the fix.</summary>
    [Fact]
    public async Task Twenty_reads_without_a_save_keep_one_graph()
    {
        using var app = new EcrApiFactory(sql, revisionWindow: TimeSpan.Zero);
        using var client = await SystemHealthControllerTests.SignedInAsync(sql, app, "Template.View", "Template.Edit");
        var draft = await AddDraftAsync();
        await SaveAsync(client, draft, 0);
        Forget(app);

        for (var i = 0; i < Cycles; i++)
        {
            await ReadGraphAsync(app);
        }

        var graphs = Graphs(app).Count;
        Assert.True(graphs == 1, $"{Cycles} reads without a save keep {graphs} graphs");
    }

    /// <remarks>Expected to be red with "20 saves of a draft keep 21 graphs (42 entries of the cache and more)".</remarks>
    [Fact]
    public async Task Twenty_saves_of_a_draft_do_not_keep_twenty_graphs()
    {
        using var app = new EcrApiFactory(sql, revisionWindow: TimeSpan.Zero);
        using var client = await SystemHealthControllerTests.SignedInAsync(sql, app, "Template.View", "Template.Edit");
        var draft = await AddDraftAsync();
        await SaveAsync(client, draft, 0);
        Forget(app);
        var first = await ReadGraphAsync(app);
        var revisions = new HashSet<string>(StringComparer.Ordinal) { first.Revision };
        var before = GC.GetTotalMemory(forceFullCollection: true);

        for (var i = 1; i <= Cycles; i++)
        {
            await SaveAsync(client, draft, i);
            revisions.Add((await ReadGraphAsync(app)).Revision);
        }

        var after = GC.GetTotalMemory(forceFullCollection: true);
        var graphs = Graphs(app).Count;
        var entries = Entries(app).Count;
        Forget(app);
        var emptied = GC.GetTotalMemory(forceFullCollection: true);
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{Cycles} saves: {graphs} graphs, {entries} entries; heap {before:N0} -> {after:N0} bytes, {emptied:N0} without the entries: "
            + $"{(after - emptied) / Math.Max(1, graphs):N0} bytes a graph of {first.Nodes.Count} nodes and {first.Edges.Count} edges"));

        // Set-up: every save is seen by the graph; a draft of another test with a later moment would hide them.
        Assert.True(revisions.Count == Cycles + 1, $"Set-up: {Cycles} saves gave {revisions.Count} revisions");
        Assert.True(graphs <= MaxGraphs, $"{Cycles} saves of a draft keep {graphs} graphs ({entries} entries of the cache)");
    }

    private static MemoryCache Cache(EcrApiFactory app) => (MemoryCache)app.Services.GetRequiredService<IMemoryCache>();

    /// <summary>What was read before the point where the test starts to count, or what the test has counted.</summary>
    private static void Forget(EcrApiFactory app)
    {
        foreach (var key in Entries(app))
        {
            Cache(app).Remove(key);
        }
    }

    /// <summary>Everything the graph keeps: the graphs, their last good copies, the inputs.</summary>
    private static List<string> Entries(EcrApiFactory app)
        => [.. Cache(app).Keys.OfType<string>().Where(k => k.StartsWith(Prefix, StringComparison.Ordinal) && k != MemoizedRevision)];

    /// <summary>Revisions of which a graph is kept, as the present one or as the last good copy.</summary>
    private static HashSet<string> Graphs(EcrApiFactory app)
        => Entries(app)
            .Where(k => k.StartsWith(Prefix + "tv", StringComparison.Ordinal))
            .Select(k => k.EndsWith("|last", StringComparison.Ordinal) ? k[..^"|last".Length] : k)
            .ToHashSet(StringComparer.Ordinal);

    private static async Task<DependencyGraphSnapshot> ReadGraphAsync(EcrApiFactory app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IDependencyGraphProvider>().GetAsync(CancellationToken.None);
    }

    /// <summary>A save of the draft in the constructor of templates: the label of a header field.</summary>
    private static async Task SaveAsync(HttpClient client, int versionId, int number)
    {
        using var response = await client.PutAsJsonAsync(
            new Uri($"/api/v1/template-versions/{versionId}/header-fields/NOTE", UriKind.Relative),
            new
            {
                labelL10n = new Dictionary<string, string> { ["en"] = $"Note {number}" },
                ordinal = (int?)null,
                dataType = "String",
                isRequired = false,
                lookupRegistryDefId = (int?)null,
            });
        Assert.True(response.IsSuccessStatusCode, $"Save {number}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    private async Task<int> AddDraftAsync()
    {
        var now = DateTime.UtcNow;
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        var template = new Template(EcrCode.Create($"GM{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name("Graph memory"), 1, now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var version = new TemplateVersion(template.Id, "1.0.0.0", 1, now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        return version.Id;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
