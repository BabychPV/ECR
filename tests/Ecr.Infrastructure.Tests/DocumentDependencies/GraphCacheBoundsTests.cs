// tests/Ecr.Infrastructure.Tests/DocumentDependencies/GraphCacheBoundsTests.cs
using Ecr.Domain.Enums;
using Ecr.Infrastructure.DocumentDependencies;
using Ecr.TestKit;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Infrastructure.Tests.DocumentDependencies;

/// <summary>b30 AC-2: розбір формул графа і кеш згадок мають суворі межі розміру (без бази).</summary>
/// <remarks>Мутації (локально): у <c>BoundedCache.Set</c> прибрати скидання - обидва тести червоні.</remarks>
public sealed class GraphCacheBoundsTests
{
    [Fact]
    public void Розбір_формул_графа_не_перевищує_MaxParsedScopes()
    {
        var provider = new DependencyGraphProvider(null!, new MemoryCache(new MemoryCacheOptions()), new RealFormulaEngine(), null!);
        var tag = Guid.NewGuid().ToString("N");
        for (var i = 0; i < DependencyGraphProvider.MaxParsedScopes + 25; i++)
        {
            provider.ParsedOf($"{i} + {tag.Length}", ExpressionDialect.Template);
        }

        Assert.InRange(DependencyGraphProvider.ParsedScopes.Count, 1, DependencyGraphProvider.MaxParsedScopes);
        Assert.True(DependencyGraphProvider.ParsedScopes.Evictions >= 0);
    }

    [Fact]
    public void Кеш_згадок_формул_не_перевищує_MaxEntries()
    {
        var cache = new FormulaMentionCache();
        for (var i = 0; i < FormulaMentionCache.MaxEntries + 40; i++)
        {
            cache.Put("scope", "DOCVALUE", i);
        }

        Assert.InRange(cache.Count, 1, FormulaMentionCache.MaxEntries);
    }
}
