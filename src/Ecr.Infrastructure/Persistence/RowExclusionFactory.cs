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
    /// <summary>Провайдер над контекстом.</summary>
    /// <param name="db">Контекст бази.</param>
    public static IRowExclusion ForDatabase(EcrDbContext db)
        => new RowExclusionProvider(
            new MethodologyStore(db),
            new RowActivityFilterSource(db),
            new MetadataCache(new MemoryCache(new MemoryCacheOptions()), db),
            new RegistryStore(db),
            new ScriptRuntimeStore(db));
}
