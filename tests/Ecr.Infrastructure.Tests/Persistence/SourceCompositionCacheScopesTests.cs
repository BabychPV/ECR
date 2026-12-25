// tests/Ecr.Infrastructure.Tests/Persistence/SourceCompositionCacheScopesTests.cs
using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>The cache of source compositions is full: one scope leaves, the one nobody asked for the longest. The others are not read again.</summary>
public sealed class SourceCompositionCacheScopesTests
{
    private const string State = "state";

    /// <remarks>Mutation: put <c>_entries.Clear()</c> back - red, all scopes are gone; drop the newest or any scope - red as well.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F40")]
    public void One_scope_too_many_pushes_out_only_the_one_that_was_not_used_the_longest()
    {
        var cache = new SourceDocumentCompositionCache();
        for (var i = 0; i < SourceDocumentCompositionCache.MaxScopes; i++)
        {
            cache.Set(Scope(i), State, default);
        }

        // The oldest one is used again, so the second is the one that leaves.
        Assert.True(cache.TryGet(Scope(0), State, out _));
        cache.Set(Scope(SourceDocumentCompositionCache.MaxScopes), State, default);

        var kept = Enumerable.Range(0, SourceDocumentCompositionCache.MaxScopes + 1).Where(i => cache.TryGet(Scope(i), State, out _)).ToList();
        Assert.Equal(Enumerable.Range(0, SourceDocumentCompositionCache.MaxScopes + 1).Where(i => i != 1), kept);
    }

    /// <summary>However many scopes come, no more than the limit stay.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Finding", "F40")]
    public void The_number_of_scopes_stays_at_the_limit()
    {
        const int many = 10 * SourceDocumentCompositionCache.MaxScopes;
        var cache = new SourceDocumentCompositionCache();
        Parallel.For(0, many, i => cache.Set(Scope(i), State, default));

        var kept = Enumerable.Range(0, many).Count(i => cache.TryGet(Scope(i), State, out _));
        Assert.True(kept is > 0 and <= SourceDocumentCompositionCache.MaxScopes, $"{kept} scopes are kept");
    }

    private static string Scope(int number) => string.Create(CultureInfo.InvariantCulture, $"scope {number}");
}
