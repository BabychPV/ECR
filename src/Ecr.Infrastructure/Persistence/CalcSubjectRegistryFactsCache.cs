// src/Ecr.Infrastructure/Persistence/CalcSubjectRegistryFactsCache.cs
using System.Collections.Concurrent;
using Ecr.Application.Calculations.Subjects;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ огляд #1111 №2: записи довідників для штампів входів розрахунків-суб'єктів — один раз на зміну довідника, спільно для
/// всіх суб'єктів, проходу, прогону й сторінки періодів (одиничний екземпляр на процес).
/// </summary>
/// <remarks>
/// Ключ — токен довідника (<see cref="CalcSubjectStore"/>): кількість і сума моментів системної історії ЗНАЧЕНЬ довідника та
/// ВСІХ записів довідників (батьки й записи ключа можуть лежати в іншому довіднику). Сума, а не максимум: момент — початок
/// транзакції, і пізніший коміт ранішої транзакції максимум не зрушив би; сума міняється з кожною правкою, вставкою чи
/// видаленням. Перевірка токена — два агреговані запити без вікон і без <c>OUTER APPLY</c> на запис.
/// </remarks>
public sealed class CalcSubjectRegistryFactsCache
{
    private readonly ConcurrentDictionary<int, (string Token, IReadOnlyList<CalcSubjectRegistryEntryFact> Facts)> _byRegistry = new();

    private long _loads;

    /// <summary>Скільки разів записи довідника читались з бази (тести: другий прохід без змін — 0).</summary>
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
