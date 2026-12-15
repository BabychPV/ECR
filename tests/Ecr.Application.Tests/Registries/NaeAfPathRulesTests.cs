// tests/Ecr.Application.Tests/Registries/NaeAfPathRulesTests.cs
using Ecr.Application.Registries.Nae;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>
/// ✎ no-hardcode-sources AC-5: grouping segments of the NAE AF path and the default root are configuration
/// (<c>Nae:AfTree:*</c>), not code — a new token needs no code change.
/// </summary>
public sealed class NaeAfPathRulesTests
{
    private const string Root = @"\\AF\DB\Equipment";

    private static NaeAfElement E(string relative, string? region, string? area)
        => new($@"{Root}\{relative}", relative.Split('\\')[^1], null, null, null, region, area);

    private static NaeAfPathRules Rules(string? skips, string? root = null)
        => NaeAfPathRules.From(key => key == NaeAfPathRules.SkipSegmentsKey ? skips : key == NaeAfPathRules.DefaultRootKey ? root : null);

    private static string[] Sites(NaeTreePlan plan)
        => [.. plan.Nodes.Where(n => n.LevelCode == NaeTreeSchema.LevelSite).Select(n => n.Display["en"])];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void From__empty_configuration_has_no_root_and_skips_only_region_and_area()
    {
        var rules = Rules(null, "  ");

        Assert.Null(rules.DefaultRoot);
        Assert.Equal([NaeAfPathRules.RegionToken, NaeAfPathRules.AreaToken], rules.SkipSegments);
        Assert.Equal(["COAST", "NORTH"], rules.Skips("NORTH", "COAST").Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void From__reads_root_and_tokens_and_substitutes_region_and_area()
    {
        var rules = Rules(" Stacks , {region}-zone ,{AREA}", @" \\AF\DB\Equipment ");

        Assert.Equal(@"\\AF\DB\Equipment", rules.DefaultRoot);
        Assert.Equal(["COAST", "NORTH_ZONE", "STACKS"], rules.Skips("NORTH", "COAST").Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Build__a_new_grouping_token_is_configuration_only()
    {
        var elements = new[] { E(@"North\Stacks\Plant_1\0007", "North", null) };

        var without = NaeAfTreeBuilder.Build(new NaeAfSnapshot(elements, true), Root, Rules(null));
        var with = NaeAfTreeBuilder.Build(new NaeAfSnapshot(elements, true), Root, Rules("{region},{area},stacks"));

        Assert.Equal(["Stacks"], Sites(without));
        Assert.Equal(["Plant_1"], Sites(with));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Build__configured_list_keeps_the_former_built_in_behaviour()
    {
        var plan = NaeAfTreeBuilder.Build(
            new NaeAfSnapshot([E(@"Atyrau_Air\Air\Offshore\Off\Island_A\1085", "Atyrau", "Offshore")], true), Root, AirTestSettings.NaePath);

        Assert.Equal(["Island_A"], Sites(plan));
    }
}
