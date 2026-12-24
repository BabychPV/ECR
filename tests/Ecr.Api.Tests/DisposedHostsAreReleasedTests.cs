using System.Runtime.CompilerServices;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A disposed test host leaves the memory. It did not: about 15 MB per host stayed, and three processes of one part of the API tests
/// grew to 13 GB on a runner of 16 GB (run 51591108511).
/// </summary>
[Collection("SqlServer")]
public sealed class DisposedHostsAreReleasedTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_disposed_host_is_collected()
    {
        // The last host may stay: the log provider of the scheduler is one per process and keeps the latest.
        var hosts = new List<WeakReference>();
        for (var i = 0; i < 4; i++)
        {
            hosts.Add(await RunHostAsync(sql).ConfigureAwait(true));
        }

        var earlier = hosts.Take(3).ToList();
        for (var i = 0; i < 20 && earlier.Exists(h => h.IsAlive); i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.True(earlier.TrueForAll(h => !h.IsAlive), $"{earlier.Count(h => h.IsAlive)} of 3 disposed hosts are still in memory.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> RunHostAsync(SqlServerFixture sql)
    {
        using var app = new EcrApiFactory(sql);
        using var client = app.CreateClient();
        using var response = await client.GetAsync(new Uri("/health/db", UriKind.Relative)).ConfigureAwait(false);
        return new WeakReference(app.Services);
    }
}
