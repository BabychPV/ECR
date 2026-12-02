using Ecr.Domain.Enums;
using Ecr.Scripting;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ b29 na-not-applicable (варіант 2, рішення людини 02.12): речення застосовності виходу <c>when (…)</c>. Для категорії
/// (пари «категорія × речовина») поза переліком вихід порожній і НЕ дає проблеми; для категорії з переліку відсутній ключ мапи
/// коефіцієнтів — і далі <c>#N/A</c> (StepError); число, яке вираз дав і для незастосовної категорії, лишається (паритет).
/// </summary>
/// <remarks>
/// Мутація (локально, не комітити): у <c>ScriptRowRun.AppliesTo</c> повертати <c>Applicability.Applies</c> для <c>false</c>
/// (перевірку застосовності знято) — червоніють <c>Незастосовна_категорія…</c> і <c>Пара_категорія_речовина…</c>: повертається
/// StepError <c>#N/A</c>.
/// </remarks>
public sealed class ScriptOutputApplicabilityTests
{
    private const string Maps = """
        rows from T1;
        const EF = { Kerosene: 2, Fuel: 3 };
        var Category = row.S;

        """;

    private static ScriptStand Stand(string body)
    {
        var stand = new ScriptStand(Maps + body, NumericMode.Strict);
        stand.AddTable("T1").Column("S", CellDataType.String).Column("A");
        stand.Main
            .Row("Diesel", ("S", "Diesel"), ("A", 10m))
            .Row("DieselZero", ("S", "Diesel"), ("A", 0m))
            .Row("Kerosene", ("S", "Kerosene"), ("A", 10m));
        return stand;
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "na-not-applicable-AC-2")]
    public async Task Незастосовна_категорія_вихід_порожній_і_без_проблеми()
    {
        var stand = Stand("""
            output Y : kg when (Category in ("Kerosene", "Fuel")) = EF[Category] * row.A;
            output Z : kg = row.A;
            """);

        var (diesel, values) = await stand.RunAsync("Diesel");
        var (kerosene, _) = await stand.RunAsync("Kerosene");

        Assert.Null(diesel.StepError);
        Assert.Null(ScriptStand.Value(diesel, "Y"));
        Assert.Equal(10m, ScriptStand.Value(diesel, "Z"));
        Assert.Contains(values, v => v.Name == "Y" && v.ValueType == "Null");
        Assert.Equal(20m, ScriptStand.Value(kerosene, "Y"));
        Assert.Null(kerosene.StepError);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "na-not-applicable-AC-2")]
    public async Task Без_речення_when_той_самий_вихід_дає_NA()
    {
        // Контроль: без оголошення застосовності відсутній ключ — помилка формули, як і до b29.
        var stand = Stand("output Y : kg = EF[Category] * row.A;");

        var (diesel, _) = await stand.RunAsync("Diesel");

        Assert.Equal("#N/A", diesel.StepError!.ErrorCode);
        Assert.Equal("Y", diesel.StepError.StepCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "na-not-applicable-AC-3")]
    public async Task Категорія_з_переліку_без_коефіцієнта_лишається_помилкою_NA()
    {
        // Diesel оголошено застосовною, але в EF коефіцієнта для неї немає — справжня помилка, а не «не застосовується».
        var stand = Stand("output Y : kg when (Category in (\"Kerosene\", \"Diesel\")) = EF[Category] * row.A;");

        var (diesel, _) = await stand.RunAsync("Diesel");

        Assert.Empty(diesel.Values);
        Assert.Equal("#N/A", diesel.StepError!.ErrorCode);
        Assert.Equal("Y", diesel.StepError.StepCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "na-not-applicable-AC-4")]
    public async Task Число_незастосовного_виходу_не_зникає()
    {
        // Коротке замикання `A == 0 ? 0 : …` давало 0 і для Diesel — значення лишається тим самим (паритет).
        var stand = Stand("output Y : kg when (Category in (\"Kerosene\")) = row.A == 0 ? 0 : EF[Category] * row.A;");

        var (zero, _) = await stand.RunAsync("DieselZero");
        var (diesel, _) = await stand.RunAsync("Diesel");

        Assert.Equal(0m, ScriptStand.Value(zero, "Y"));
        Assert.Null(zero.StepError);
        Assert.Null(ScriptStand.Value(diesel, "Y"));
        Assert.Null(diesel.StepError);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "na-not-applicable-AC-3")]
    public async Task Помилка_самої_умови_when_дає_проблему()
    {
        // Невідомо, чи вихід застосовний (#N/A в умові) — вихід без результату з причиною, а не тиха порожнеча.
        var stand = Stand("output Y : kg when (EF[Category] > 1) = row.A;");

        var (diesel, _) = await stand.RunAsync("Diesel");

        Assert.Empty(diesel.Values);
        Assert.Equal("#N/A", diesel.StepError!.ErrorCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "na-not-applicable-AC-2")]
    public async Task Пара_категорія_речовина_поза_переліком_без_проблеми()
    {
        // Як ECW_C11_13 LTD-A16: категорія 6670 має коефіцієнти лише для 333 і 2754; 1078 — не застосовується.
        var stand = new ScriptStand(
                """
                rows from T1;
                const MF = { "6670": { 333: 0.0028, 2754: 0.9972 } };
                var Category = row.S;
                foreach substance S in ("333", "1078", "2754") {
                    output Q per S : kg when (Category in ("6670") && S.code in ("2754", "333")) = MF[Category][S.code] * row.A;
                }
                """,
                NumericMode.Strict)
            .WithSubstances(("333", 9001), ("1078", 9002), ("2754", 9003));
        stand.AddTable("T1").Column("S", CellDataType.String).Column("A");
        stand.Main.Row("R1", ("S", "6670"), ("A", 1000m));

        var (output, _) = await stand.RunAsync("R1");

        Assert.Null(output.StepError);
        Assert.Equal(2.8m, ScriptStand.Value(output, "Q", 9001));
        Assert.Null(ScriptStand.Value(output, "Q", 9002));
        Assert.Equal(997.2m, ScriptStand.Value(output, "Q", 9003));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    [Trait("Requirement", "na-not-applicable-AC-2")]
    public void Речення_when_вимагає_дужок()
    {
        var bad = ScriptCompiler.Compile(
            "rows from T1;\noutput Y : kg when row.A > 0 = row.A;", new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false));
        var good = ScriptCompiler.Compile(
            "rows from T1;\noutput Y : kg when (row.A > 0) = row.A;", new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false));

        Assert.Null(bad.Script);
        Assert.True(good.IsSuccess, string.Join("; ", good.Diagnostics.Select(d => d.Message)));
        var output = Assert.IsType<OutputStatement>(Assert.Single(good.Script!.Statements));
        Assert.Equal("row.A > 0", output.AppliesText);
    }
}
