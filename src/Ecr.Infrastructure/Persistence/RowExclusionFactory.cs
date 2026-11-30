// src/Ecr.Infrastructure/Persistence/RowExclusionFactory.cs
using Ecr.Application.Calculations.RowExclusion;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ R3 F1: <see cref="IRowExclusion"/> над одним контекстом бази — для задач інфраструктури, що будують свої перевірки без
/// контейнера (нагляд R4 <c>CalculationConsistencyChecks</c>). Той самий провайдер, що й у контейнері, лише з власним
/// коротким кешем знімків версій шаблону.
/// </summary>
internal static class RowExclusionFactory
{
    /// <summary>Провайдер над контекстом разом із його кешем знімків — звільняє кеш (✎ R3 F2, AC-14).</summary>
    /// <param name="db">Контекст бази.</param>
    public static Owned ForDatabase(EcrDbContext db)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        return new Owned(
            new RowExclusionProvider(
                new MethodologyStore(db),
                new RowActivityFilterSource(db),
                new MetadataCache(cache, db),
                new RegistryStore(db),
                new ScriptRuntimeStore(db)),
            cache);
    }

    /// <summary>Провайдер і кеш, яким він володіє.</summary>
    /// <param name="Provider">Провайдер.</param>
    /// <param name="Cache">Кеш знімків (звільняється разом із власником).</param>
    internal sealed record Owned(IRowExclusion Provider, MemoryCache Cache) : IDisposable
    {
        /// <inheritdoc />
        public void Dispose() => Cache.Dispose();
    }
}
