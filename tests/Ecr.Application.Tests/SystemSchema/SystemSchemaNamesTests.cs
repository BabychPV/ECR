// tests/Ecr.Application.Tests/SystemSchema/SystemSchemaNamesTests.cs
using Ecr.Application.Permits.AirLimits;
using Ecr.Application.Registries.Flert;
using Ecr.Application.Registries.Nae;
using Ecr.Application.RegistryImport;
using Ecr.Application.SystemSchema;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.SystemSchema;

/// <summary>
/// ✎ no-hardcode (людина 14.12): фіксовані імена системних структур перенесено з коду в ресурс <c>system-schema.json</c> без
/// зміни поведінки — кожен ключ читається, а значення дорівнюють колишнім літералам коду (наявні бази мають саме ці коди).
/// </summary>
/// <remarks>
/// Мутації (локально, не в коміті): значення <c>gas.case.streamField</c> у JSON → <c>STREAM2</c> — перший тест червоний;
/// ключ <c>flare.streamField</c> перейменовано — червоні обидва (Get кидає).
/// </remarks>
public sealed class SystemSchemaNamesTests
{
    /// <summary>Колишні літерали коду (до no-hardcode) — оракул незмінності.</summary>
    public static TheoryData<string, string> Former => new()
    {
        { "air.permit.sourcesTable", "AIR_SOURCES" },
        { "air.permit.substancesTable", "AIR_SOURCE_SUBSTANCES" },
        { "air.permit.importProfile", "ERA_TABLE_33" },
        { "nae.tree.registry", "NAE_TREE" },
        { "nae.tree.businessKey", "NAE_BUSINESS" },
        { "gas.case.streamField", "STREAM" },
        { "gas.case.sourceAliasesField", "FLERT_ALIASES" },
        { "gas.composition.componentField", "COMPONENT" },
        { "flare.location.unitField", "FLARE_UNIT" },
        { "flare.streamField", "STREAM" },
    };

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [MemberData(nameof(Former))]
    public void Кожен_ключ_читається_і_дорівнює_колишньому_літералу(string key, string former)
        => Assert.Equal(former, SystemSchemaNames.Get(key));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Ресурс_містить_рівно_ці_ключі_а_члени_схем_беруть_значення_з_нього()
    {
        Assert.Equal(
            Former.Select(r => (string)r[0]).Order(StringComparer.Ordinal),
            SystemSchemaNames.All.Keys.Order(StringComparer.Ordinal));

        Assert.Equal("AIR_SOURCES", AirLimitsSchema.SourcesTable);
        Assert.Equal("AIR_SOURCE_SUBSTANCES", AirLimitsSchema.SubstancesTable);
        Assert.Equal("ERA_TABLE_33", AirLimitsSchema.ProfileCode);
        Assert.Equal("ERA_TABLE_33", BuiltInImportProfiles.EraTable33Code);
        Assert.Equal("NAE_TREE", NaeTreeSchema.RegistryCode);
        Assert.Equal("NAE_BUSINESS", NaeTreeSchema.BusinessKeyCode);
        Assert.Equal("STREAM", FlertCompositionSchema.CaseStream);
        Assert.Equal("FLERT_ALIASES", FlertCompositionSchema.CaseFlertAliases);
        Assert.Equal("COMPONENT", FlertCompositionSchema.RowComponent);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    public void Невідомий_ключ_відмова_а_не_порожній_код()
        => Assert.Throws<InvalidOperationException>(() => SystemSchemaNames.Get("no.such.key"));
}
