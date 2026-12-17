// tests/Ecr.TestKit/AirTestSettings.cs
using Ecr.Application.Permits.AirLimits;
using Ecr.Application.Registries.Nae;

namespace Ecr.TestKit;

/// <summary>
/// ✎ no-hardcode-sources AC-5: registry codes of the air permit and the NAE tree for tests — the same values as section
/// <c>SystemRegistries</c> of <c>appsettings.json</c> (the product has no defaults in code any more).
/// </summary>
public static class AirTestSettings
{
    /// <summary>Region registry (<c>air.region</c>).</summary>
    public const string RegionRegistry = "LAND_REGION";

    /// <summary>Substance registry (<c>air.substance</c>).</summary>
    public const string SubstanceRegistry = "LAND_AIR_SUBSTANCE";

    /// <summary>Area registry (<c>air.area</c>), also the code provisioning creates it with.</summary>
    public const string AreaRegistry = "AIR_AREA";

    /// <summary>Air permit settings as configured.</summary>
    public static AirLimitsSettings Air { get; } =
        new(NaeTreeSchema.RegistryCode, SubstanceRegistry, RegionRegistry, AreaRegistry, AreaRegistry);

    /// <summary>Grouping segments of the NAE AF path — the value of <c>Nae:AfTree:SkipSegments</c> in <c>appsettings.json</c>.</summary>
    public const string NaeSkipSegments = "AIR,{region},{region}_AIR,ONSHORE,OFFSHORE,ON,OFF,{area}";

    /// <summary>NAE AF path rules as configured (no default root).</summary>
    public static NaeAfPathRules NaePath { get; } =
        NaeAfPathRules.From(key => key == NaeAfPathRules.SkipSegmentsKey ? NaeSkipSegments : null);

    /// <summary>NAE tree settings as configured.</summary>
    public static NaeTreeSettings Nae { get; } = new(NaeTreeSchema.RegistryCode, RegionRegistry);
}
