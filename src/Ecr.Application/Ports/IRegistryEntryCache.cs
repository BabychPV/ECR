// src/Ecr.Application/Ports/IRegistryEntryCache.cs

using Ecr.Domain.Entities.Dictionaries;

namespace Ecr.Application.Ports;

/// <summary>
/// Cache of the resolved entry lists of registries. The key carries the data revision, so a changed registry is never served
/// from it; the cache is bounded by the number of rows it holds.
/// </summary>
/// <remarks>
/// ⚠ A port of its own, not <c>IMemoryCache</c> in the handler: the application must not depend on
/// <c>Microsoft.Extensions.Caching</c>, and an architecture test checks that. Narrow on purpose - exactly one thing is cached.
/// </remarks>
public interface IRegistryEntryCache
{
    /// <summary>Gives the kept list or builds and keeps a new one.</summary>
    /// <param name="key">What the list is of.</param>
    /// <param name="factory">Builds the list when the cache does not have it.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<RegistryEntry>> GetOrAddAsync(
        RegistryEntryListKey key,
        Func<CancellationToken, Task<IReadOnlyList<RegistryEntry>>> factory,
        CancellationToken ct);
}

/// <summary>Key of a resolved entry list.</summary>
/// <param name="Scope">The registry together with the others the list depends on, without their revisions.</param>
/// <param name="Revision">
/// The data revisions of everything in <paramref name="Scope"/> added up. Each of them only grows, so a greater number is a
/// later state, and the lists of the smaller ones are of no use to anybody.
/// </param>
/// <param name="Slice">Which list of that state: the date or window, the parent entry.</param>
public sealed record RegistryEntryListKey(string Scope, long Revision, string Slice);
