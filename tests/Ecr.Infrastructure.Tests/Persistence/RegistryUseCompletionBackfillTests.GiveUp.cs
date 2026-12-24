using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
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

    /// <summary>The message names the version, the reason, the effect and the way out; it does not promise another try.</summary>
    [Fact]
    [Trait("Requirement", "fx-registry-use-retries")]
    public async Task Version_given_up_is_named_with_its_reason_and_what_to_do()
    {
        var registry = await RegistryAsync("G");
        var version = await MethodologyAsync("NAMED", $"REGCOUNT('{registry.Code}')", document: null);
        var log = await GiveUpAsync(version);

        var line = Assert.Single(log.Lines, l => l.Contains("does not try them again", StringComparison.Ordinal));
        Assert.Contains($"MC{_tag}NAMED", line, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException: synthetic", line, StringComparison.Ordinal);
        Assert.Contains("recalculate", line, StringComparison.Ordinal);
        Assert.Contains(StateKey, line, StringComparison.Ordinal);

        // Two tries were left after the first one and one after the second: the last one promises nothing.
        Assert.Equal(2, log.Lines.Count(l => l.Contains("The next start tries them again", StringComparison.Ordinal)));
        Assert.Equal(1, (await StateAsync()).Unread);
    }

    /// <summary>Another build has another reader: it tries again, and a version it reads leaves the list.</summary>
    [Fact]
    [Trait("Requirement", "fx-registry-use-retries")]
    public async Task Another_build_tries_again_what_was_given_up()
    {
        var registry = await RegistryAsync("G");
        var version = await MethodologyAsync("G", $"REGCOUNT('{registry.Code}')", document: null);
        await GiveUpAsync(version);

        Assert.True(RegistryUseCompletionBackfill.HasWork(await StateAsync(), RegistryUseCompletionBackfill.CurrentRevision, "next build"));
        await using var db = _builder.CreateContext();
        Assert.Equal(1, await Backfill(db, [], [version], build: "next build").RunAsync(CancellationToken.None));

        var part = (await StateAsync()).Methodologies;
        Assert.Equal((0, 0, 0), (part.Failed.Count, part.GivenUp.Count, part.Tries.Count));
        Assert.Equal(registry.Id, Assert.Single(await UsesAsync(0, version)).Registry);
    }

    /// <summary>A state saved before the limit has only the failed ids: they get all their tries.</summary>
    [Fact]
    [Trait("Requirement", "fx-registry-use-retries")]
    public async Task State_saved_before_the_limit_is_read()
    {
        var registry = await RegistryAsync("G");
        var version = await MethodologyAsync("G", $"REGCOUNT('{registry.Code}')", document: null);
        var saved = "{\"Revision\":" + RegistryUseCompletionBackfill.CurrentRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + ",\"Done\":true,\"Templates\":{\"LastId\":0,\"Failed\":[]},\"Methodologies\":{\"LastId\":"
                    + version.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"Failed\":["
                    + version.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]},\"Libraries\":{\"LastId\":0,\"Failed\":[]}}";
        await using (var db = _builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"INSERT INTO sys_ecr.SystemSetting ([Key], Value, ModifiedAt) VALUES ({StateKey}, {saved}, SYSUTCDATETIME())");
        }

        Assert.Equal(0, await RunAsync([], [version], () => throw new InvalidOperationException("synthetic")));
        Assert.Equal(1, (await StateAsync()).Methodologies.Tries[version]);
        Assert.Equal(1, await RunAsync([], [version]));
        Assert.Equal(0, (await StateAsync()).Unread);
    }

    private async Task<ListLogger> GiveUpAsync(int version)
    {
        var log = new ListLogger();
        for (var start = 1; start <= RegistryUseCompletionBackfill.MaxTries; start++)
        {
            await using var db = _builder.CreateContext();
            await Backfill(db, [], [version], () => throw new InvalidOperationException("synthetic"), logger: log)
                .RunAsync(CancellationToken.None);
        }

        return log;
    }
}
