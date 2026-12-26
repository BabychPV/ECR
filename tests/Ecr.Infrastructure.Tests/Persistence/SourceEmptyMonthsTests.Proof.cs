using System.Reflection;
using Ecr.Infrastructure.Persistence;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class SourceEmptyMonthsTests
{
    [Theory]
    [InlineData(10)]
    [InlineData(61)]
    [InlineData(62)]
    [InlineData(63)]
    [InlineData(64)]
    public async Task Proof_fill(int fill)
    {
        await ArrangeAsync(new Options { H2S = 1m });
        var w = await ArrangeAsync(new Options { H2S = 1m });
        await SaveOwnCheckAsync(w);
        var documents = new List<long> { w.World.Land.DocumentId };
        documents.AddRange(await CopyLandAsync(w, 50));
        await SetSourceAsync(w, 0m);
        var cache = typeof(SourceLinks).GetField("CachedLoads", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var text = "";
        foreach (var warm in new[] { 1, 2 })
        {
            cache.GetType().GetMethod("Clear")!.Invoke(cache, null);
            await using (var db = sql.CreateContext())
            {
                for (var i = 0; i < fill; i++)
                {
                    await SourceLinks.LoadCachedAsync(db, $"fill{i}", CancellationToken.None);
                }
            }

            DocumentSourceIssues.ClearStateCache();
            var seen = new List<string>();
            foreach (var docs in Enumerable.Repeat(documents[..2], warm).Concat([documents[..1], documents[..50], documents]))
            {
                var misses = SourceLinks.CachedLoadMisses;
                var c = await CommandsAsync(w, docs);
                seen.Add($"{docs.Count}:{c.Commands}(links read {SourceLinks.CachedLoadMisses - misses})");
            }

            text += $" warm{warm}[{string.Join(' ', seen)}]";
        }

        Assert.Fail($"PROOF fill={fill}{text}");
    }
}
