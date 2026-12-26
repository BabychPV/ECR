// tests/Ecr.Infrastructure.Tests/DocumentDependencies/KeptGraphsOfDraftsTests.cs
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.DocumentDependencies;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Infrastructure.Tests.DocumentDependencies;

/// <summary>
/// Which dependency graphs stay in memory: after a newer save of a draft nobody gets the graph of the older one, although a slower
/// reader that began before the save ends after it; and new documents, each a revision of its own, do not add a graph each.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class KeptGraphsOfDraftsTests(SqlServerFixture sql)
{
    /// <summary>The present graph, the one of a publication not committed yet, and the one before it.</summary>
    private const int MaxGraphs = 3;

    /// <remarks>Red before the fix: the slower reader writes the older revision over the newer one, and the next reader gets its graph.</remarks>
    [Fact]
    public async Task A_reader_that_began_before_a_save_does_not_bring_the_older_graph_back()
    {
        var draft = await AddDraftAsync();
        await SaveAsync(draft);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var slowDb = sql.CreateContext();
        var slow = Provider(slowDb, memory, new WaitingEdges(new MethodologyRegistryEdges(slowDb), waits, gate.Task), Window)
            .GetAsync(CancellationToken.None);
        await waits.Task.WaitAsync(TimeSpan.FromSeconds(60));

        await SaveAsync(draft);
        await using var db = sql.CreateContext();
        var saved = await Provider(db, memory, new MethodologyRegistryEdges(db), Window).GetAsync(CancellationToken.None);

        gate.SetResult();
        var older = await slow;
        Assert.NotEqual(saved.Revision, older.Revision);

        await using var nextDb = sql.CreateContext();
        var next = await Provider(nextDb, memory, new MethodologyRegistryEdges(nextDb), Window).GetAsync(CancellationToken.None);
        Assert.Equal(saved.Revision, next.Revision);
        Assert.Same(saved, next);
        Assert.DoesNotContain(Graphs(memory), k => k.EndsWith(older.Revision, StringComparison.Ordinal));
    }

    /// <remarks>Red before the fix: "6 graphs after 5 new documents".</remarks>
    [Fact]
    public async Task New_documents_do_not_add_a_graph_each()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        DependencyGraphSnapshot? last = null;
        for (var i = 0; i <= 5; i++)
        {
            await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: 209911);
            await using var db = sql.CreateContext();
            last = await Provider(db, memory, new MethodologyRegistryEdges(db), TimeSpan.Zero).GetAsync(CancellationToken.None);
        }

        var graphs = Graphs(memory).Count;
        Assert.True(graphs <= MaxGraphs, $"{graphs} graphs after 5 new documents");

        await using var again = sql.CreateContext();
        Assert.Same(last, await Provider(again, memory, new MethodologyRegistryEdges(again), TimeSpan.Zero).GetAsync(CancellationToken.None));
    }

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private static DependencyGraphProvider Provider(
        EcrDbContext db, IMemoryCache memory, IMethodologyRegistryEdges edges, TimeSpan window)
        => new(
            db, memory, new RealFormulaEngine(), edges,
            new CacheLifetimes(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30), window));

    private static List<string> Graphs(MemoryCache memory)
        => [.. memory.Keys.OfType<string>().Where(k => k.StartsWith("dependency-graph:tv", StringComparison.Ordinal)
                                                       && !k.EndsWith("|last", StringComparison.Ordinal))];

    private async Task<int> AddDraftAsync()
    {
        var now = DateTime.UtcNow;
        await using var db = sql.CreateContext();
        var template = new Template(
            EcrCode.Create($"KG{Guid.NewGuid():N}"[..12].ToUpperInvariant()),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "Kept graphs" }), 1, now);
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        var version = new TemplateVersion(template.Id, "1.0.0.0", 1, now);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        return version.Id;
    }

    /// <summary>A save of the draft, later than every other one in the database: the revision holds the last moment of all drafts.</summary>
    private async Task SaveAsync(int versionId)
    {
        await using var db = sql.CreateContext();
        var last = await db.TemplateVersions.Where(v => v.Status == TemplateVersionStatus.Draft).MaxAsync(v => v.UpdatedAt);
        var at = (last ?? DateTime.UtcNow).AddSeconds(1);
        await db.TemplateVersions.Where(v => v.Id == versionId).ExecuteUpdateAsync(x => x.SetProperty(v => v.UpdatedAt, at));
    }

    /// <summary>Stops the revision read after its questions about versions, drafts and documents.</summary>
    private sealed class WaitingEdges(IMethodologyRegistryEdges inner, TaskCompletionSource waits, Task gate) : IMethodologyRegistryEdges
    {
        public async Task<string> RevisionAsync(CancellationToken ct)
        {
            waits.TrySetResult();
            await gate;
            return await inner.RevisionAsync(ct);
        }

        public Task<IReadOnlyList<MethodologyRegistryReadRow>> ListReadsAsync(CancellationToken ct) => inner.ListReadsAsync(ct);

        public Task<IReadOnlyList<MethodologyBindingRow>> ListBindingsAsync(CancellationToken ct) => inner.ListBindingsAsync(ct);

        public Task<IReadOnlyList<MethodologyResultReadRow>> ListResultReadsAsync(CancellationToken ct) => inner.ListResultReadsAsync(ct);
    }
}
