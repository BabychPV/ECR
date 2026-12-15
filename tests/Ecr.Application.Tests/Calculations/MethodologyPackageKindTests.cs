// tests/Ecr.Application.Tests/Calculations/MethodologyPackageKindTests.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// no-hardcode PR6c: природа нової методології (<c>Bespoke</c> чи <c>DataDriven</c>) береться з маніфесту пакета
/// (<c>kind</c>), а не зі списку кодів у планувальнику. Коди методологій у тестах вигадані.
/// </summary>
/// <remarks>
/// ⛔ Мутації: ігнорувати <c>kind</c> (завжди DataDriven) — <see cref="Природа_з_маніфесту_стає_природою_нової_методології"/>
/// червоний; не перевіряти значення — <see cref="Невідома_природа_блокує_пакет"/> червоний.
/// </remarks>
public sealed class MethodologyPackageKindTests
{
    private static readonly TimeZoneInfo Atyrau = TimeZoneInfo.FindSystemTimeZoneById("Asia/Atyrau");

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static MethodologyPackageDto Package(string code, string? kindJson, string library = "LibX")
    {
        var kind = kindJson is null ? string.Empty : $",\"kind\":{kindJson}";
        var json = $$"""
            {"format":"ecr-methodology-package","version":1,"library":"{{library}}","methodologies":[
              {"name":"{{code}}"{{kind}},"versions":[{"version":"V1","constants":[],"formulas":[
                {"name":"F","version":"1","arguments":"","text":"1","startDate":"2023-12-31T19:00:00Z",
                 "endDate":"9999-02-19T19:00:00Z","isAvailable":true,"report":""}
              ]}]}],"blockers":[]}
            """;

        return JsonSerializer.Deserialize<MethodologyPackageDto>(json, Web)!;
    }

    private static UnitCatalogSnapshot Units()
        => new(
            new Dictionary<string, UnitRef>(StringComparer.Ordinal) { ["one"] = new UnitRef(7, "one", 7) },
            new Dictionary<string, int>(StringComparer.Ordinal));

    private static MethodologyImportPlan Plan(
        MethodologyPackageDto package, IReadOnlyDictionary<string, ExistingMethodology>? existing = null)
        => MethodologyPackagePlanner.Plan(
            package,
            existing ?? new Dictionary<string, ExistingMethodology>(StringComparer.OrdinalIgnoreCase),
            Units(),
            Atyrau);

    [Theory]
    [InlineData("MOD_A", "\"Bespoke\"", MethodologyKind.Bespoke)]
    [InlineData("MOD_B", "\"bespoke\"", MethodologyKind.Bespoke)]
    [InlineData("MOD_C", "\"DataDriven\"", MethodologyKind.DataDriven)]
    [InlineData("MOD_D", "null", MethodologyKind.DataDriven)]
    [InlineData("MOD_E", "\"\"", MethodologyKind.DataDriven)]
    [InlineData("MOD_F", null, MethodologyKind.DataDriven)]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public void Природа_з_маніфесту_стає_природою_нової_методології(string code, string? kindJson, MethodologyKind expected)
    {
        var plan = Plan(Package(code, kindJson));

        Assert.Empty(plan.Blockers);
        Assert.Equal(expected, plan.Methodologies.Single().Kind);
    }

    [Theory]
    [InlineData("HSE400")]
    [InlineData("Flert")]
    [InlineData("Thermaloxidizer")]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public void Код_методології_без_kind_не_робить_її_Bespoke(string code)
    {
        // Колишній список кодів у планувальнику: тепер код нічого не вирішує, лише маніфест.
        Assert.Equal(MethodologyKind.DataDriven, Plan(Package(code, null)).Methodologies.Single().Kind);
    }

    [Theory]
    [InlineData("\"Library\"")]
    [InlineData("\"Bogus\"")]
    [InlineData("\"1\"")]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public void Невідома_природа_блокує_пакет(string kindJson)
    {
        var plan = Plan(Package("MOD_X", kindJson));

        var blocker = Assert.Single(plan.Blockers);
        Assert.Equal("invalidMethodologyKind", blocker.Kind);
        Assert.Equal("MOD_X", blocker.Methodology);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public void Бібліотека_пакета_лишається_Library_навіть_з_kind()
    {
        var plan = Plan(Package("LibX", "\"Bespoke\""));

        Assert.Equal(MethodologyKind.Library, plan.Methodologies.Single().Kind);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public void Наявна_методологія_природи_з_маніфесту_не_змінює()
    {
        var existing = new Dictionary<string, ExistingMethodology>(StringComparer.OrdinalIgnoreCase)
        {
            ["MOD_Y"] = new ExistingMethodology(3, "MOD_Y", MethodologyKind.DataDriven, []),
        };

        var plan = Plan(Package("MOD_Y", "\"Bespoke\""), existing);

        Assert.Equal(MethodologyKind.DataDriven, plan.Methodologies.Single().Kind);
    }
}
