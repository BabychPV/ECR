// src/Ecr.Infrastructure/DocumentDependencies/KeptDependencyGraphs.cs
using System.Runtime.CompilerServices;
using Ecr.Application.DocumentDependencies;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.DocumentDependencies;

/// <summary>Graph revision: full (the graph key), structural - without documents and periods - and the state of the drafts alone.</summary>
/// <param name="Full">The whole revision.</param>
/// <param name="Structure">The revision without documents and periods.</param>
/// <param name="Drafts">Number of drafts and the moment of the last save of one.</param>
internal sealed record GraphRevision(string Full, string Structure, string Drafts);

/// <summary>
/// Which graphs one memory cache keeps. The lifetime alone does not bound them: the revision has the moment of the last save of a draft,
/// so every save starts a graph under a key of its own that nobody asks for after the next save. Kept are the graphs of the last state of
/// the drafts, at most <see cref="MaxGraphs"/>.
/// </summary>
/// <remarks>
/// Only keys are held here; the graphs stay in the cache with their lifetimes. A revision read takes a <see cref="Ask"/> number before its
/// queries: a read that began earlier and ended later neither brings the older revision back nor puts its graph beside the newer one.
/// A fresh read may be inside a transaction that will be rolled back: its graph is kept, but does not push out the present one.
/// </remarks>
internal sealed class KeptDependencyGraphs(IMemoryCache memory)
{
    /// <summary>
    /// The present graph, the one built inside a publication that is not committed yet, and the one before it, which a request
    /// that began before the change may still ask for.
    /// </summary>
    internal const int MaxGraphs = 3;

    /// <summary>Key of the revision remembered for <c>CacheLifetimes.Revision</c>.</summary>
    internal const string RevisionKey = "dependency-graph:rev";

    private static readonly ConditionalWeakTable<IMemoryCache, KeptDependencyGraphs> ByCache = new();

    private readonly object _gate = new();
    private readonly List<Kept> _kept = [];
    private long _asked;
    private long _presentSince;
    private long _forgottenAt;
    private GraphRevision? _present;

    /// <summary>The register of a cache; it lives as long as the cache does.</summary>
    /// <param name="memory">Cache.</param>
    public static KeptDependencyGraphs Of(IMemoryCache memory) => ByCache.GetValue(memory, static m => new KeptDependencyGraphs(m));

    /// <summary>Cache key of the graph of a revision.</summary>
    /// <param name="revision">Full revision.</param>
    public static string KeyOf(string revision) => "dependency-graph:" + revision;

    /// <summary>Cache key of the last good copy of a graph.</summary>
    /// <param name="key">Key of the graph.</param>
    public static string StaleKey(string key) => key + "|last";

    /// <summary>The number of a revision read, taken before its first query.</summary>
    public long Ask() => Interlocked.Increment(ref _asked);

    /// <summary>A revision has been read: it becomes the present one unless a read that began later has already answered.</summary>
    /// <param name="number">Number of the read (<see cref="Ask"/>).</param>
    /// <param name="revision">What it read.</param>
    /// <param name="window">How long the revision is remembered; zero - not at all.</param>
    public void Present(long number, GraphRevision revision, TimeSpan window)
    {
        lock (_gate)
        {
            if (number < _presentSince)
            {
                return;
            }

            _presentSince = number;
            if (_present?.Drafts is { } drafts && drafts != revision.Drafts)
            {
                Drop(k => k.Revision.Drafts != revision.Drafts);
            }

            _present = revision;
            if (window > TimeSpan.Zero && number > _forgottenAt)
            {
                memory.Set(RevisionKey, revision, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = window });
            }
        }
    }

    /// <summary>The remembered revision is out of date, and so is the answer of every read that began before this one.</summary>
    /// <param name="number">Number of the fresh read.</param>
    public void ForgetRevision(long number)
    {
        lock (_gate)
        {
            _forgottenAt = Math.Max(_forgottenAt, number);
            memory.Remove(RevisionKey);
        }
    }

    /// <summary>Puts a built graph into the cache, unless the drafts have been saved since its revision was read.</summary>
    /// <param name="revision">Revision of the graph.</param>
    /// <param name="fresh">Built for a fresh read: its revision may be that of a transaction still open.</param>
    /// <param name="graph">The graph.</param>
    /// <param name="inputsKey">Key of its inputs; <c>null</c> - they are read every time.</param>
    /// <param name="inputs">Its inputs.</param>
    /// <param name="until">Until when graph and inputs are valid.</param>
    /// <param name="staleLifetime">How long the last good copy lives.</param>
    public void Keep(
        GraphRevision revision, bool fresh, DependencyGraphSnapshot graph, string? inputsKey, DependencyGraphInputs inputs,
        DateTimeOffset until, TimeSpan staleLifetime)
    {
        lock (_gate)
        {
            if (!fresh && _present is not null && _present.Drafts != revision.Drafts)
            {
                return;
            }

            var key = KeyOf(revision.Full);
            _kept.RemoveAll(k => k.Revision.Full == revision.Full);
            _kept.Add(new Kept(revision, inputsKey));
            memory.Set(key, graph, new MemoryCacheEntryOptions { AbsoluteExpiration = until });
            memory.Set(StaleKey(key), graph, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = staleLifetime });
            if (inputsKey is not null)
            {
                (DependencyGraphInputs Inputs, DateTimeOffset Until)? entry = (inputs, until);
                memory.Set(inputsKey, entry, new MemoryCacheEntryOptions { AbsoluteExpiration = until });
            }

            if (_kept.Count > MaxGraphs)
            {
                var oldest = _kept.First(k => k.Revision.Full != _present?.Full);
                Drop(k => ReferenceEquals(k, oldest));
            }
        }
    }

    private void Drop(Predicate<Kept> which)
    {
        var dropped = _kept.FindAll(which);
        _kept.RemoveAll(which);
        foreach (var graph in dropped)
        {
            var key = KeyOf(graph.Revision.Full);
            memory.Remove(key);
            memory.Remove(StaleKey(key));
            if (graph.InputsKey is not null && !_kept.Exists(k => k.InputsKey == graph.InputsKey))
            {
                memory.Remove(graph.InputsKey);
            }
        }
    }

    private sealed record Kept(GraphRevision Revision, string? InputsKey);
}
