// tests/Ecr.Calculations.Tests/Scripting/FlertCompositionTests.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.MethodologyScriptMigration.Flaring;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ integ-flert-methodologies (DESIGN-pi-composition-methodology §7 B2, рішення людини 09.12): у ПОСТІЙНОМУ факелі паливного
/// газу (FLERT_CONT_FG) склад береться з таблиці HSE400 типу палива рядка (стара система завжди читала FG_Internal); у
/// разових (INT_FG) дефект D1 лишається. Невідомий тип палива чи місяць без HSE400 — рядок відхилено, прогін іде далі.
/// </summary>
/// <remarks>
/// Скрипти — вигаданий каталог <c>tools/flert/example</c>, згенерований тим самим генератором, що й реальний (вибір таблиці HSE400
/// за типом палива пише генератор, не формули); входи вигадані (рішення людини 10.12). Кожна таблиця HSE400 має свою загальну сірку (1…6) і ту саму
/// густину, тож SO2 рядка пропорційний сірці саме тієї таблиці, яку вибрав тип палива. FuelType 7/8 (LPG) — припущення
/// генератора (7 → LPG_HMB, 8 → LPG_Internal): доказів у старій системі немає (у legacy Fuel_Type завжди 1), див. картку.
/// </remarks>
public sealed class FlertCompositionTests
{
    private const string Month = "2026-03";

    /// <summary>Таблиця HSE400 → загальна сірка (різна для кожної таблиці).</summary>
    private static readonly Dictionary<string, decimal> Sulphur = new(StringComparer.Ordinal)
    {
        ["FG_Internal"] = 1m,
        ["FG_Makat"] = 2m,
        ["FG_HMB"] = 3m,
        ["FG_Export"] = 4m,
        ["LPG_HMB"] = 5m,
        ["LPG_Internal"] = 6m,
    };

    private static readonly string[] Indicators =
    [
        "F_MolecularWeight", "F_Density20", "F_H2S_mass", "F_EMercaptan_mass", "F_nPMercaptan_mass", "F_nBMercaptan_mass",
        "F_MMercaptan_mass", "F_TotalSulphurContent",
    ];

    [Theory]
    [InlineData(2, "FG_Makat")]
    [InlineData(3, "FG_HMB")]
    [InlineData(4, "FG_Export")]
    [InlineData(7, "LPG_HMB")]
    [InlineData(8, "LPG_Internal")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "B2")]
    public async Task CONT_FG__тип_палива_читає_склад_своєї_таблиці_HSE400(int fuelType, string table)
    {
        var data = Data(Hse400());

        var internalGas = await ContFgAsync(data, fuelType: 1);
        var typed = await ContFgAsync(data, fuelType);

        // Густина однакова — SO2 відноситься рівно як сірка таблиць: тип палива читає СВОЮ таблицю, не FG_Internal.
        Assert.True(internalGas["EC_SO2_tonn"] > 0);
        Assert.Equal(Sulphur[table] / Sulphur["FG_Internal"], Math.Round(typed["EC_SO2_tonn"] / internalGas["EC_SO2_tonn"], 9));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "B2")]
    public async Task CONT_FG__FG_Makat_і_FG_Export_без_меркаптанів_у_HSE400__меркаптани_нуль(int fuelType)
    {
        var typed = await ContFgAsync(Data(Hse400()), fuelType);

        Assert.Equal(0m, typed["EC_C5H8S_tonn"]);
        Assert.Equal(0m, typed["EC_C4H10S_tonn"]);
        Assert.Equal(0m, typed["EC_CH4S_tonn"]);
        Assert.True(typed["EC_C2H6S_tonn"] > 0);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "B2")]
    public async Task INT_FG__склад_завжди_FG_Internal__дефект_D1_лишається()
    {
        var baseline = await IntFgAsync(Data(Hse400()));
        var otherTablesChanged = await IntFgAsync(Data(Hse400(scale: t => t == "FG_Internal" ? 1m : 10m)));
        var internalChanged = await IntFgAsync(Data(Hse400(scale: t => t == "FG_Internal" ? 2m : 1m)));

        Assert.Equal(baseline["EC_SO2_tonn"], otherTablesChanged["EC_SO2_tonn"]);
        Assert.Equal(2m, Math.Round(internalChanged["EC_SO2_tonn"] / baseline["EC_SO2_tonn"], 9));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-2")]
    public async Task CONT_FG__невідомий_тип_палива_відхиляє_лише_свій_рядок()
    {
        var part = ContFgPart(1, 5, 2);

        var (outputs, rejected) = await FlertParityTests.RunAsync(FlertCatalogs.Example, Subject("FLERT_CONT_FG"), part, Data(Hse400(), part));

        Assert.Equal(1, rejected);
        Assert.Equal(["SYN-1;NorthHpPurge", "SYN-3;NorthHpPurge"], outputs.Where(o => o.Values.Count > 0).Select(o => o.SourceRowKey).Order(StringComparer.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-2")]
    public async Task FG__місяць_без_HSE400_відхиляє_рядки__не_нулі()
    {
        foreach (var part in new[] { ContFgPart(1, 2), IntFgPart("Fuel gas"), IntFgPart("Nitrogen") })
        {
            var (outputs, rejected) = await FlertParityTests.RunAsync(FlertCatalogs.Example, Subject(part.Code), part, Data(null, part));

            Assert.Equal(part.Rows.Count, rejected);
            Assert.All(outputs, o => Assert.Empty(o.Values));
        }
    }

    // ─── Синтетичні входи ─────────────────────────────────────────────────────

    private static async Task<IReadOnlyDictionary<string, decimal>> ContFgAsync(FlertParityTests.FixtureData data, int fuelType)
    {
        var part = ContFgPart(fuelType);
        var (outputs, rejected) = await FlertParityTests.RunAsync(FlertCatalogs.Example, Subject("FLERT_CONT_FG"), part, data with { Subjects = [part] });

        Assert.Equal(0, rejected);
        return Assert.Single(outputs).Values.ToDictionary(v => v.OutputCode, v => v.Value, StringComparer.Ordinal);
    }

    private static async Task<IReadOnlyDictionary<string, decimal>> IntFgAsync(FlertParityTests.FixtureData data)
    {
        var part = IntFgPart("Fuel gas");
        var (outputs, rejected) = await FlertParityTests.RunAsync(FlertCatalogs.Example, Subject("FLERT_INT_FG"), part, data with { Subjects = [part] });

        Assert.Equal(0, rejected);
        return Assert.Single(outputs).Values.ToDictionary(v => v.OutputCode, v => v.Value, StringComparer.Ordinal);
    }

    private static FlertSubject Subject(string code) => FlertCatalogs.Example.Subjects.Single(s => s.Code == code);

    /// <summary>Рядки CONT_FG: один на тип палива, ключі SYN-1…; об'єм 1000 за добу, вигаданий факел, продування.</summary>
    private static FlertParityTests.FixtureSubject ContFgPart(params int[] fuelTypes)
        => Part(
            "FLERT_CONT_FG",
            [.. fuelTypes.Select((t, i) => new Dictionary<string, string?>
            {
                ["EFID"] = $"SYN-{i + 1}",
                ["StartTime"] = "2026-03-09T00:00:00",
                ["DataForJoin"] = "NorthHpPurge",
                ["Category"] = "North - HP Flare",
                ["FlareUnitMode"] = "1",
                ["IsPilot"] = "0",
                ["FuelType"] = t.ToString(CultureInfo.InvariantCulture),
                ["Duration"] = "86400",
                ["Total"] = "1000",
            })]);

    /// <summary>Подія INT_FG (паливний газ або азот): доба, 500 одиниць об'єму, вигаданий LP-факел.</summary>
    private static FlertParityTests.FixtureSubject IntFgPart(string fluid)
        => Part(
            fluid == "Nitrogen" ? "FLERT_INT_FG_N2" : "FLERT_INT_FG",
            [new Dictionary<string, string?>
            {
                ["EFID"] = "SYN-1",
                ["StartTime"] = "2026-03-14T00:00:00",
                ["EndTime"] = "2026-03-15T00:00:00",
                ["Category"] = "South - LP Flare",
                ["CategoryFlare"] = "X2",
                ["Duration"] = "86400",
                ["Total"] = "500",
                ["Fluid"] = fluid,
                ["Stream"] = fluid == "Nitrogen" ? "Nitrogen" : "Line 1",
                ["FlareUnitMode"] = "2",
                ["IsPilot"] = "0",
            }]);

    private static FlertParityTests.FixtureSubject Part(string code, IReadOnlyList<Dictionary<string, string?>> rows)
    {
        var columns = Subject(code).Columns;
        var types = columns
            .Select(c => c is "StartTime" or "EndTime"
                ? "d"
                : decimal.TryParse(rows[0][c], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? "n" : "s")
            .ToList();
        return new FlertParityTests.FixtureSubject(
            code, columns, types, [.. rows.Select(r => (IReadOnlyList<string?>)[.. columns.Select(c => r[c])])],
            new Dictionary<string, IReadOnlyDictionary<string, decimal>>(StringComparer.Ordinal));
    }

    /// <summary>
    /// HSE400 місяця: кожна таблиця — молекулярна маса 18, густина 0.7, меркаптани 0.01, H2S і загальна сірка = сірка таблиці
    /// (× <paramref name="scale"/>). FG_Makat і FG_Export — без рядків меркаптанів n-P/n-B/M, як шаблон HSE400 (генератор пише 0).
    /// </summary>
    private static List<SourceDocumentValue> Hse400(Func<string, decimal>? scale = null)
    {
        var values = new List<SourceDocumentValue>();
        foreach (var (table, sulphur) in Sulphur)
        {
            var k = scale?.Invoke(table) ?? 1m;
            foreach (var row in Indicators)
            {
                if (table is "FG_Makat" or "FG_Export" && row is "F_nPMercaptan_mass" or "F_nBMercaptan_mass" or "F_MMercaptan_mass")
                {
                    continue;
                }

                var value = row switch
                {
                    "F_MolecularWeight" => 18m,
                    "F_Density20" => 0.7m,
                    "F_H2S_mass" or "F_TotalSulphurContent" => sulphur * k,
                    _ => 0.01m,
                };
                // Аркуш FG_Makat шаблону HSE400 пише густину з підкресленням (F_Density_20) — генератор читає саме її.
                var name = table == "FG_Makat" && row == "F_Density20" ? "F_Density_20" : row;
                values.Add(new SourceDocumentValue(3, table, name, value));
            }
        }

        return values;
    }

    private static FlertParityTests.FixtureData Data(IReadOnlyList<SourceDocumentValue>? hse400, params FlertParityTests.FixtureSubject[] parts)
        => new(Month, parts, hse400, []);
}
