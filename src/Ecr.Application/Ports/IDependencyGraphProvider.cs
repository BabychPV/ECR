// src/Ecr.Application/Ports/IDependencyGraphProvider.cs
using Ecr.Application.DocumentDependencies;

namespace Ecr.Application.Ports;

/// <summary>
/// B179 L1: the document dependency graph at the template level — from what publishing already writes
/// (<c>cfg.FormulaDependency</c> kind 2 + the AST fallback path, <c>cfg.RegistryUse</c> kinds 1/2,
/// <c>cfg.CalculationBinding</c>; ✎ P4: the <c>cfg.DocumentSourceBinding</c> link was removed); no manual list of consumers.
/// </summary>
/// <remarks>
/// Кешується в спільному <c>IMemoryCache</c> під ключем ревізії вхідних даних (прийом D-16 кешу метаданих): публікація
/// шаблону чи методології, зміна прив'язки, зв'язки чи визначення довідника змінюють ревізію — новий ключ, без явної
/// інвалідації й однаково на всіх вузлах. Стеля несвіжості — вікно ревізії (<c>CacheLifetimes.Revision</c>, 5 с).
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
    /// <param name="ct">Токен скасування.</param>
    public Task<DependencyGraphSnapshot> GetFreshAsync(CancellationToken ct);
}
