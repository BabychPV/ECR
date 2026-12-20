// src/Ecr.Application/Ports/IDependencyGraphProvider.cs
using Ecr.Application.DocumentDependencies;

namespace Ecr.Application.Ports;

/// <summary>
/// B179 L1: the document dependency graph at the template level — from what publishing already writes
/// (<c>cfg.FormulaDependency</c> kind 2 + the AST fallback path, <c>cfg.RegistryUse</c> kinds 1/2,
/// <c>cfg.CalculationBinding</c>; ✎ P4: the <c>cfg.DocumentSourceBinding</c> link was removed); no manual list of consumers.
/// </summary>
/// <remarks>
/// Cached in the shared <c>IMemoryCache</c> under the revision key of the input data (technique D-16 of the metadata cache): publishing a
/// template or methodology, changing a binding, link or registry definition changes the revision — a new key, without explicit
/// invalidation and equally on all nodes. The staleness ceiling is the revision window (<c>CacheLifetimes.Revision</c>, 5 s).
/// </remarks>
public interface IDependencyGraphProvider
{
    /// <summary>Current graph.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<DependencyGraphSnapshot> GetAsync(CancellationToken ct);

    /// <summary>
    /// Graph by a revision read from the database RIGHT NOW (without the revision memoization window): for checks inside a transaction that
    /// has just written edges (MS x B179: refusing the publication of a methodology that closed a cycle) — an ordinary <see cref="GetAsync"/>
    /// within 5 s would return the graph from before the write.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<DependencyGraphSnapshot> GetFreshAsync(CancellationToken ct);
}
