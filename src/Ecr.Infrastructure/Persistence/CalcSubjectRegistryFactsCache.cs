// src/Ecr.Infrastructure/Persistence/CalcSubjectRegistryFactsCache.cs
using System.Collections.Concurrent;
using Ecr.Application.Calculations.Subjects;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ review #1111 no. 2: registry entries for the input stamps of calculation subjects - once per registry change, shared across
/// all subjects, the sweep, the run and the periods page (one instance per process).
/// </summary>
/// <remarks>
/// The key is the registry token (<see cref="CalcSubjectStore"/>): the count and the sum of system-history moments of the registry VALUES and
/// ALL registry entries (parents and key entries may lie in another registry). A sum, not a maximum: the moment is the start of the
/// transaction, and a later commit of an earlier transaction would not move a maximum; the sum changes with every edit, insert or
/// delete. The token check is two aggregated queries without windows and without <c>OUTER APPLY</c> per entry.
/// </remarks>
public sealed class CalcSubjectRegistryFactsCache
{
    private readonly ConcurrentDictionary<int, (string Token, IReadOnlyList<CalcSubjectRegistryEntryFact> Facts)> _byRegistry = new();

    private long _loads;

    /// <summary>How many times the registry entries were read from the database (tests: a second pass without changes - 0).</summary>
    public long Loads => Interlocked.Read(ref _loads);

    internal bool TryGet(int registryId, string token, out IReadOnlyList<CalcSubjectRegistryEntryFact> facts)
    {
        if (_byRegistry.TryGetValue(registryId, out var cached) && string.Equals(cached.Token, token, StringComparison.Ordinal))
        {
            facts = cached.Facts;
            return true;
        }

        facts = [];
        return false;
    }

    internal void Put(int registryId, string token, IReadOnlyList<CalcSubjectRegistryEntryFact> facts)
    {
        Interlocked.Increment(ref _loads);
        _byRegistry[registryId] = (token, facts);
    }
}
