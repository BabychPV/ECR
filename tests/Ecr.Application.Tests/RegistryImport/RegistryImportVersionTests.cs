// tests/Ecr.Application.Tests/RegistryImport/RegistryImportVersionTests.cs
using Ecr.Application.Errors;
using Ecr.Application.RegistryImport;
using Ecr.TestKit;
using Xunit;
using static Ecr.Application.Tests.RegistryImport.EraGrid;

namespace Ecr.Application.Tests.RegistryImport;

/// <summary>F418: what the check of a file has seen is compared with what is stored when the file is applied.</summary>
[Trait("Card", "F418")]
public sealed class RegistryImportVersionTests
{
    private static readonly string[] Told = ["messageKey", "count", "keys"];

    private static readonly ImportScope Scope = new("permit-1", "Atyrau/Offshore");

    private static InMemoryImportGrid File()
        => new EraGrid()
            .Group("Site")
            .Source(3d, "Source A", "T", [Sub("0333", "H2S", 0.0024d, null, 0.07d)])
            .Source(4d, "Source B", "T", [Sub("0333", "H2S", 1.6e-07d)])
            .Grid;

    private static ExistingParent Stored(string owner, string key, string version)
        => new(owner, null, key, new Dictionary<string, object?>(), [], null, version);

    private static ImportRequest Request(string? baseVersion = null)
        => new(Scope, null, ["permit-2"], null, "HASH", "ERA_TABLE_33", null, null, baseVersion);

    [Theory]
    [InlineData("changed", "0003")]
    [InlineData("deleted", "0003")]
    [InlineData("created", "0009")]
    [InlineData("changedOfAnother", "0004")]
    [InlineData("elsewhere", null)]
    [InlineData("nothing", null)]
    public async Task A_row_that_is_replaced_and_is_not_what_was_seen_is_named(string meanwhile, string? named)
    {
        var target = new FakeRegistryImportTarget();
        target.Stored.AddRange([Stored("permit-1", "0003", "a"), Stored("permit-2", "0004", "b"), Stored("permit-2", "0008", "c")]);
        var service = new RegistryImportService(target, []);
        var seen = (await service.PreviewAsync(File(), BuiltInImportProfiles.EraTable33, Request(), default)).BaseVersion;
        Assert.NotNull(seen);

        switch (meanwhile)
        {
            case "changed": target.Stored[0] = target.Stored[0] with { Version = "a2" }; break;
            case "deleted": target.Stored.RemoveAt(0); break;
            case "created": target.Stored.Add(Stored("permit-1", "0009", "n")); break;
            case "changedOfAnother": target.Stored[1] = target.Stored[1] with { Version = "b2" }; break;
            case "elsewhere": target.Stored[2] = target.Stored[2] with { Version = "c2" }; break;
        }

        var apply = () => service.CommitAsync(File(), BuiltInImportProfiles.EraTable33, Request(seen), default);
        if (named is null)
        {
            await apply();
            return;
        }

        var refused = await Assert.ThrowsAsync<ConcurrencyConflictException>(apply);
        Assert.Equal([RegistryImportKeys.RowsChanged, "1", named], Told.Select(k => refused.Details![k] as string));
        Assert.Empty(target.Applied);

        // Without a version nothing is compared, as before.
        await service.CommitAsync(File(), BuiltInImportProfiles.EraTable33, Request(), default);
    }

    /// <summary>The storage looks again under its lock: the plan knows what it was made from.</summary>
    [Fact]
    public async Task The_plan_compares_again_with_what_is_stored_at_the_moment_of_writing()
    {
        var target = new FakeRegistryImportTarget();
        target.Stored.Add(Stored("permit-1", "0003", "a"));
        await new RegistryImportService(target, []).CommitAsync(File(), BuiltInImportProfiles.EraTable33, Request(), default);
        var plan = Assert.Single(target.Applied);

        plan.RequireSame([Stored("permit-1", "0003", "a")]);
        Assert.Throws<ConcurrencyConflictException>(() => plan.RequireSame([Stored("permit-1", "0003", "a2")]));
    }

    /// <summary>A refusal names the first twenty rows and says how many there are.</summary>
    [Fact]
    public async Task A_refusal_names_twenty_rows_and_counts_all()
    {
        var target = new FakeRegistryImportTarget();
        var service = new RegistryImportService(target, []);
        var seen = (await service.PreviewAsync(File(), BuiltInImportProfiles.EraTable33, Request(), default)).BaseVersion;
        target.Stored.AddRange(Enumerable.Range(100, 25).Select(i => Stored("permit-1", $"{i:0000}", "n")));

        var refused = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => service.CommitAsync(File(), BuiltInImportProfiles.EraTable33, Request(seen), default));

        Assert.Equal("25", refused.Details!["count"]);
        Assert.Equal(string.Join(", ", Enumerable.Range(100, 20).Select(i => $"{i:0000}")) + ", …", refused.Details["keys"]);
    }

    /// <summary>A text this server did not give out counts as "has seen nothing", not as "do not compare".</summary>
    [Fact]
    public async Task A_broken_version_does_not_switch_the_comparison_off()
    {
        var target = new FakeRegistryImportTarget();
        target.Stored.Add(Stored("permit-1", "0003", "a"));

        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => new RegistryImportService(target, [])
            .CommitAsync(File(), BuiltInImportProfiles.EraTable33, Request("not from here!"), default));
    }
}
