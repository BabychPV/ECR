// tests/Ecr.Api.Tests/MyPermitTasksApiTests.Partial.cs
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F354: what the number says while the search for everybody has no answer.</summary>
public sealed partial class MyPermitTasksApiTests
{
    /// <summary>
    /// The look at one reader has found one permit and left places of another out, so the shared places are asked. While these are searched for, or after the
    /// search has failed, or when each answer names a document of somebody else by now, the number is not whole and says so; afterwards it is, and says so too.
    /// </summary>
    /// <remarks>Mutation: <c>isPartial: false</c> for no answer (the first two), or for an answer that is not whole (the last).</remarks>
    [Theory]
    [InlineData("held", true)]
    [InlineData("failing", true)]
    [InlineData("of other owners", false)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F354")]
    public async Task A_number_that_is_not_whole_says_so_until_it_is(string shared, bool isCertainShown)
    {
        var kit = await Kit.CreateAsync(sql).ConfigureAwait(true);
        var seen = await kit.PermitAsync("SEEN", 3).ConfigureAwait(true);
        var behind = await kit.PermitAsync("BEHIND", 5).ConfigureAwait(true);
        for (var i = 0; i < Many; i++)
        {
            await kit.UseInRowAsync(behind).ConfigureAwait(true);
        }

        await kit.UseInOtherColumnBeforeAsync(behind).ConfigureAwait(true);
        await kit.UseInOtherColumnBeforeAsync(seen).ConfigureAwait(true);
        var reader = await kit.LimitedUserAsync("column").ConfigureAwait(true);

        var clock = new StoppedClock();
        using var kept = new PermitTaskPlacesCache(clock)
        {
            RepeatAfter = TimeSpan.Zero,
            Patience = shared == "held" ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromMinutes(1),
        };
        DisturbedSearch? search = null;
        using var app = new EcrApiFactory(sql);
        using var disturbed = app.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddSingleton<IPermitTaskPlacesCache>(kept);
            s.AddSingleton<IPermitTaskSearch>(p => search ??= new DisturbedSearch(new PermitTaskSearch(p.GetRequiredService<IServiceScopeFactory>()), shared));
        }));
        using var client = await Kit.SignInAsync(app, reader, disturbed).ConfigureAwait(true);

        var (numbers, isPartial) = await AskAsync().ConfigureAwait(true);
        Assert.True(isPartial);
        Assert.Equal(isCertainShown ? ["SEEN"] : [], numbers);

        search!.Calm();
        kept.Patience = TimeSpan.FromMinutes(1);
        clock.Now += PermitTaskPlacesCache.Grace;
        (numbers, isPartial) = await AskAsync().ConfigureAwait(true);
        Assert.False(isPartial);
        Assert.Equal(["SEEN", "BEHIND"], numbers);

        async Task<(string[] Numbers, bool IsPartial)> AskAsync()
        {
            var body = await client.GetFromJsonAsync<JsonElement>(new Uri(Route + "?counter=true", UriKind.Relative)).ConfigureAwait(false);
            return ([.. body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("number").GetString()!)], body.GetProperty("isPartial").GetBoolean());
        }
    }

    /// <summary>The real search, disturbed until <see cref="Calm"/>.</summary>
    private sealed class DisturbedSearch(IPermitTaskSearch search, string how) : IPermitTaskSearch
    {
        private readonly TaskCompletionSource _calm = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Calm() => _calm.TrySetResult();

        public Task<IReadOnlyList<IReadOnlyList<long>>> SplitAsync(PermitTaskQuestion question, CancellationToken ct) => search.SplitAsync(question, ct);

        public async Task<PermitTaskPart> SearchAsync(PermitTaskQuestion question, IReadOnlyList<long> permits, CancellationToken ct)
        {
            if (how == "held")
            {
                await _calm.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            var isCalm = _calm.Task.IsCompleted;
            if (how == "failing" && !isCalm)
            {
                throw new TimeoutException("too long");
            }

            var part = await search.SearchAsync(question, permits, ct).ConfigureAwait(false);
            return how == "of other owners" && !isCalm
                ? part with { Places = [.. part.Places.Select(p => p with { Kind = p.Kind with { SharedOwnerId = -1 } })] }
                : part;
        }
    }

    private sealed class StoppedClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
