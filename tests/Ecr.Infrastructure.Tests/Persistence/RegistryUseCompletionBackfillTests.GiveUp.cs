using Ecr.Infrastructure.Persistence;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>fx-registry-use-retries: a version that can't be read is not tried again at every start for ever.</summary>
public sealed partial class RegistryUseCompletionBackfillTests
{
    /// <summary>Three starts try the version; after them no start queues the work or reads it.</summary>
    [Fact]
    [Trait("Requirement", "fx-registry-use-retries")]
    public async Task Version_that_is_never_read_is_tried_at_three_starts_only()
    {
        var registry = await RegistryAsync("G");
        var version = await MethodologyAsync("G", $"REGCOUNT('{registry.Code}')", document: null);
        var reads = 0;
        Task Fail()
        {
            reads++;
            throw new InvalidOperationException("synthetic");
        }

        for (var start = 1; start <= 3; start++)
        {
            Assert.True(start == 1 || RegistryUseCompletionBackfill.HasWork(await StateAsync(), RegistryUseCompletionBackfill.CurrentRevision));
            Assert.Equal(0, await RunAsync([], [version], Fail));
            Assert.Equal(start, reads);
        }

        Assert.False(
            RegistryUseCompletionBackfill.HasWork(await StateAsync(), RegistryUseCompletionBackfill.CurrentRevision),
            "The fourth start would queue the job again.");
        Assert.Equal(0, await RunAsync([], [version], Fail));
        Assert.Equal(3, reads);
    }
}
