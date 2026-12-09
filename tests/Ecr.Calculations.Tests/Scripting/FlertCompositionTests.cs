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
/// <remarks>Рядки — справжні рядки витягу 2026-03; у старій системі Fuel_Type завжди 1, тож паритет B2 не бачить.</remarks>
public sealed class FlertCompositionTests
{
    private const string Fixture = "flert-parity-2026-03.json.gz";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "B2")]
    public async Task CONT_FG__тип_палива_2_читає_склад_FG_Makat_а_не_FG_Internal()
    {
        var data = WithMakatH2SDoubled(FlertParityTests.Load(Fixture));

        var internalGas = await RunFirstRowAsync(data, fuelType: "1");
        var makat = await RunFirstRowAsync(data, fuelType: "2");

        // Сірка FG_Makat — удвічі більша за FG_Internal: SO2 (і H2S) рядка мають зрости, а не лишитися складом FG_Internal.
        Assert.True(makat["EC_SO2_tonn"] > internalGas["EC_SO2_tonn"] * 1.5m, $"SO2: internal {internalGas["EC_SO2_tonn"]}, makat {makat["EC_SO2_tonn"]}");
        if (internalGas["EC_H2S_tonn"] > 0)
        {
            Assert.True(makat["EC_H2S_tonn"] > internalGas["EC_H2S_tonn"] * 1.5m, $"H2S: internal {internalGas["EC_H2S_tonn"]}, makat {makat["EC_H2S_tonn"]}");
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "B2")]
    public async Task INT_FG__склад_завжди_FG_Internal__дефект_D1_лишається()
    {
        var data = WithMakatH2SDoubled(FlertParityTests.Load(Fixture));
        var subject = FlertMethodologies.Subjects.Single(s => s.Code == "FLERT_INT_FG");
        var original = data.Subjects.Single(s => s.Code == subject.Code);

        var (outputs, _) = await FlertParityTests.RunAsync(subject, original, data);
        var compared = 0;
        foreach (var output in outputs.Where(o => o.Values.Count > 0))
        {
            foreach (var value in output.Values)
            {
                if (original.Expected[output.SourceRowKey!].TryGetValue(value.OutputCode, out var legacy) && Math.Abs(legacy) > 0.000001m)
                {
                    compared++;
                    Assert.True(Math.Abs(value.Value - legacy) / Math.Abs(legacy) < 0.000001m, $"{output.SourceRowKey} {value.OutputCode}");
                }
            }
        }

        Assert.True(compared > 0);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-2")]
    public async Task CONT_FG__невідомий_тип_палива_відхиляє_лише_свій_рядок()
    {
        var data = FlertParityTests.Load(Fixture);
        var subject = FlertMethodologies.Subjects.Single(s => s.Code == "FLERT_CONT_FG");
        var part = data.Subjects.Single(s => s.Code == subject.Code);
        var fuel = Column(part, "FuelType");
        var rows = part.Rows.Select((r, i) => i == 0 ? Replace(r, fuel, "5") : r).ToList();

        var (outputs, rejected) = await FlertParityTests.RunAsync(subject, part with { Rows = rows }, data);

        Assert.Equal(1, rejected);
        Assert.Equal(part.Rows.Count - 1, outputs.Count(o => o.Values.Count > 0));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-2")]
    public async Task FG__місяць_без_HSE400_відхиляє_рядки__не_нулі()
    {
        var data = FlertParityTests.Load(Fixture) with { Hse400 = null };
        foreach (var code in new[] { "FLERT_INT_FG", "FLERT_INT_FG_N2", "FLERT_CONT_FG" })
        {
            var subject = FlertMethodologies.Subjects.Single(s => s.Code == code);
            var part = data.Subjects.Single(s => s.Code == code);

            var (outputs, rejected) = await FlertParityTests.RunAsync(subject, part, data);

            Assert.Equal(part.Rows.Count, rejected);
            Assert.All(outputs, o => Assert.Empty(o.Values));
        }
    }

    private static async Task<IReadOnlyDictionary<string, decimal>> RunFirstRowAsync(FlertParityTests.FixtureData data, string fuelType)
    {
        var subject = FlertMethodologies.Subjects.Single(s => s.Code == "FLERT_CONT_FG");
        var part = data.Subjects.Single(s => s.Code == subject.Code);
        var total = Column(part, "Total");
        var row = part.Rows.First(r => decimal.Parse(r[total]!, NumberStyles.Float, CultureInfo.InvariantCulture) > 0);

        var (outputs, rejected) = await FlertParityTests.RunAsync(
            subject, part with { Rows = [Replace(row, Column(part, "FuelType"), fuelType)] }, data);

        Assert.Equal(0, rejected);
        return Assert.Single(outputs).Values.ToDictionary(v => v.OutputCode, v => v.Value, StringComparer.Ordinal);
    }

    /// <summary>FG_Makat = склад FG_Internal місяця, але H2S і загальна сірка удвічі більші (меркаптанів у FG_Makat HSE400 немає).</summary>
    private static FlertParityTests.FixtureData WithMakatH2SDoubled(FlertParityTests.FixtureData data)
    {
        var values = data.Hse400!.Where(v => v.Table != "FG_Makat").ToList();
        values.AddRange(data.Hse400!
            .Where(v => v.Table == "FG_Internal")
            .Select(v => new SourceDocumentValue(v.Month, "FG_Makat", v.Row, v.Row is "F_H2S_mass" or "F_TotalSulphurContent" ? v.Value * 2 : v.Value)));
        Assert.Contains(values, v => v.Table == "FG_Makat" && v.Row == "F_TotalSulphurContent" && v.Value > 0);
        return data with { Hse400 = values };
    }

    private static int Column(FlertParityTests.FixtureSubject part, string name)
    {
        var index = part.Columns.ToList().IndexOf(name);
        Assert.True(index >= 0, name);
        return index;
    }

    private static IReadOnlyList<string?> Replace(IReadOnlyList<string?> row, int index, string value)
        => [.. row.Select((v, i) => i == index ? value : v)];
}
