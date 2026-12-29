using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Internal;

namespace Ecr.Api.Tests;

/// <summary>
/// An application whose time-based caches do not expire during a measurement, so ONE measurement of the command count is
/// exact, and which can drop them on demand for the cold case.
/// </summary>
/// <remarks>
/// ⚠ Why: the test template is a DRAFT, and <c>MetadataCache</c> keeps a draft snapshot only for the revision window (5 s,
/// Y6-01). On a loaded machine an Apply outlives it, and the next request rebuilds the snapshot: 9 commands of the request
/// plus 9 or 10 <c>cfg.*</c> reads - the 18 and 19 measured on 22.12. The idle timeout setting (30 s) added the odd tenth
/// command. The windows are widened here; nothing is filtered out of the count.
/// </remarks>
internal static class PinnedCaches
{
    /// <summary>Longer than any test.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(30);

    /// <summary>The application with 30-minute windows.</summary>
    /// <param name="sql">Database.</param>
    /// <param name="stampCacheSeconds">Session stamp cache; 0 - the two session reads are part of every request.</param>
    /// <returns>The application.</returns>
    public static EcrApiFactory Create(SqlServerFixture sql, int stampCacheSeconds = 0) => new(sql, stampCacheSeconds, Window)
    {
        ExtraServices = services =>
        {
            services.AddSingleton<IClock>(new StoppedClock(DateTime.UtcNow));
            Keep(services);
        },
    };

    /// <summary>
    /// What the process keeps for some time does not run out, and the clock of the host goes on: for a test that writes, runs jobs or reads times.
    /// </summary>
    /// <param name="services">Services of the host.</param>
    /// <remarks>
    /// The entries of the memory cache (30 s for the versions of the methodologies) are kept by its own clock, the defaults of the project
    /// window (60 s) and the idle timeout (30 s) by the host's. None of these windows can be configured.
    /// </remarks>
    public static void Keep(IServiceCollection services)
    {
        var now = DateTime.UtcNow;
        services.Configure<MemoryCacheOptions>(o => o.Clock = new StoppedCacheClock(now));
        services.AddSingleton<IProjectWindowDefaults>(sp => new ProjectWindowDefaults(
            sp.GetRequiredService<IServiceScopeFactory>(), new StoppedClock(now)));
        services.AddSingleton<IIdleTimeoutPolicy>(sp => new IdleTimeoutPolicy(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IConfiguration>(),
            new StoppedClock(now)));
    }

    /// <summary>Drops every in-process cache: the next request is the first one after a restart.</summary>
    /// <param name="app">Application.</param>
    public static void Drop(EcrApiFactory app)
    {
        ((MemoryCache)app.Services.GetRequiredService<IMemoryCache>()).Clear();
        app.Services.GetRequiredService<IIdleTimeoutPolicy>().Invalidate();
    }

    /// <summary>The policy's own 30 s window never ends on a clock that stands still; <c>Invalidate</c> still ends it.</summary>
    private sealed class StoppedClock(DateTime now) : IClock
    {
        public DateTime UtcNow { get; } = now;
    }

    private sealed class StoppedCacheClock(DateTime now) : ISystemClock
    {
        public DateTimeOffset UtcNow { get; } = new(DateTime.SpecifyKind(now, DateTimeKind.Utc));
    }
}
