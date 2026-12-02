using Ecr.Application.Calculations.RowExclusion;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Scripting;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// ✎ B27-UX (script-row-key AC-1): <c>row.key</c> у <c>where</c> / <c>active when</c> — ключ рядка (службові рядки на кшталт
/// <c>S3_9</c>), решта умов — як були.
/// </summary>
/// <remarks>
/// Мутації (локально, не комітити): (1) у <c>ScriptRowActivity.Classify</c> прибрати підміну <c>columnText</c> для службової
/// колонки — <c>Службовий_рядок_за_ключем_вважається_активним</c> червоніє; (2) у <c>ScriptParser.ParseMatchAtom</c> прибрати гілку
/// <c>IsKw("key")</c> — усі парсинг-тести червоніють; (3) у <c>MatchColumns.IsSpecial</c> повернути <c>false</c> — колонка
/// <c>row.key</c> шукається як колонка таблиці (порожня) і червоніють два тести активності.
/// </remarks>
public sealed class ScriptRowKeyActivityTests
{
    private const string Water = """
        rows from T7b_00
            where row.key != "S3_9"
            active when row.key == "S3_9" || row.Land_Status == "RUNNING";
        output O : t = 1;
        """;

    private static IReadOnlyList<RowsClause> Clauses(string text)
    {
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, false)).Script;
        Assert.NotNull(compiled);
        return ScriptRowActivity.ClausesFor(compiled!, "T7b_00", null);
    }

    private static Func<string, string?> Status(string? status)
        => column => string.Equals(column, "Land_Status", StringComparison.OrdinalIgnoreCase) ? status : null;

    private static string? NoEntry(string registry, string code) => null;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Умова_row_key_розбирається_без_діагностик_і_не_є_колонкою_таблиці()
    {
        var compiled = ScriptCompiler.Compile(Water, new ScriptCompileOptions(NumericMode.Strict, false));

        Assert.True(compiled.IsSuccess, string.Join("; ", compiled.Diagnostics.Select(d => d.Code + ": " + d.Message)));
        Assert.DoesNotContain(compiled.Script!.MatchColumns, MatchColumns.IsSpecial);
        Assert.Contains("Land_Status", compiled.Script.MatchColumns);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Службовий_рядок_за_ключем_вважається_активним_навіть_без_статусу_але_не_рахується()
    {
        var clauses = Clauses(Water);

        // S3_9 зі статусом не RUNNING: раніше — ExcludedInactive (шум «рядок неактивний»); тепер активний, але where його не бере.
        Assert.Equal(
            RowExclusionOutcome.NotMatched,
            ScriptRowActivity.Classify(clauses, Status("NOTRUNNING"), NoEntry, "S3_9"));
        Assert.Equal(
            RowExclusionOutcome.NotMatched,
            ScriptRowActivity.Classify(clauses, Status(null), NoEntry, "S3_9"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Звичайні_рядки_поводяться_як_раніше()
    {
        var clauses = Clauses(Water);

        Assert.Equal(RowExclusionOutcome.Included, ScriptRowActivity.Classify(clauses, Status("RUNNING"), NoEntry, "T1"));
        Assert.Equal(RowExclusionOutcome.ExcludedInactive, ScriptRowActivity.Classify(clauses, Status("NOTRUNNING"), NoEntry, "T1"));
        Assert.Equal(RowExclusionOutcome.ExcludedEmpty, ScriptRowActivity.Classify(clauses, Status(null), NoEntry, "T1"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Ключ_у_in_і_без_ключа_рядка_умова_хибна()
    {
        var clauses = Clauses("""
            rows from T7b_00 where row.key in ("A", "B");
            output O : t = 1;
            """);

        Assert.Equal(RowExclusionOutcome.Included, ScriptRowActivity.Classify(clauses, Status(null), NoEntry, "B"));
        Assert.Equal(RowExclusionOutcome.NotMatched, ScriptRowActivity.Classify(clauses, Status(null), NoEntry, "C"));
        Assert.Equal(RowExclusionOutcome.NotMatched, ScriptRowActivity.Classify(clauses, Status(null), NoEntry, rowKey: null));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Колонка_з_кодом_key_без_row_key_лишається_звичайною_колонкою()
    {
        // `row.Key1` — звичайна колонка (службове слово лише `key`); умова не бачить ключа рядка.
        var clauses = Clauses("""
            rows from T7b_00 where row.Key1 == "S3_9";
            output O : t = 1;
            """);

        Assert.Equal(RowExclusionOutcome.NotMatched, ScriptRowActivity.Classify(clauses, Status(null), NoEntry, "S3_9"));
    }

    /// <summary>
    /// ✎ integ-water-v3 (AC-1): виключення за ключем — лише кон'юнкт `where`, що згадує тільки <c>row.key</c> і хибний для рядка.
    /// Мутація: у <c>ScriptRowActivity.ExcludedByKey</c> повернути <c>false</c> — червоніє перша перевірка.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Виключення_за_ключем_лише_для_кон_юнкта_на_ключ()
    {
        var water = Clauses(Water);
        Assert.True(ScriptRowActivity.ExcludedByKey(water, Status(null), NoEntry, "S3_9"));
        Assert.True(ScriptRowActivity.ExcludedByKey(water, Status("NOTRUNNING"), NoEntry, "S3_9"));
        Assert.False(ScriptRowActivity.ExcludedByKey(water, Status("RUNNING"), NoEntry, "T1"));

        var anded = Clauses("""
            rows from T7b_00 where row.key != "S3_9" && row.Land_Status == "RUNNING";
            output O : t = 1;
            """);
        Assert.True(ScriptRowActivity.ExcludedByKey(anded, Status("RUNNING"), NoEntry, "S3_9"));
        Assert.False(ScriptRowActivity.ExcludedByKey(anded, Status("NOTRUNNING"), NoEntry, "T1"));

        var mixed = Clauses("""
            rows from T7b_00 where row.key != "S3_9" || row.Land_Status == "RUNNING";
            output O : t = 1;
            """);
        Assert.False(ScriptRowActivity.ExcludedByKey(mixed, Status(null), NoEntry, "S3_9"));

        var columnOnly = Clauses("""
            rows from T7b_00 where row.Land_Status == "RUNNING";
            output O : t = 1;
            """);
        Assert.False(ScriptRowActivity.ExcludedByKey(columnOnly, Status(null), NoEntry, "S3_9"));
    }

    /// <summary>
    /// ✎ R3 (HIGH): кілька речень на таблицю (<c>T</c> і <c>Шаблон.T</c>) — «за ключем» лише якщо КОЖНЕ речення, де рядок
    /// активний, відкидає його за ключем. Мутація: ранній <c>return true</c> на першому такому реченні — червоніє перша перевірка.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    public void Кілька_речень_за_ключем_лише_коли_всі_активні_відкидають_за_ключем()
    {
        static IReadOnlyList<RowsClause> Two(string text)
        {
            var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, false)).Script;
            Assert.NotNull(compiled);
            var clauses = ScriptRowActivity.ClausesFor(compiled!, "T7b_00", "LAND");
            Assert.Equal(2, clauses.Count);
            return clauses;
        }

        var whitelist = Two("""
            rows from T7b_00 where row.key == "S3_9";
            rows from LAND.T7b_00 where row.Land_Status == "RUNNING";
            output O : t = 1;
            """);
        Assert.False(ScriptRowActivity.ExcludedByKey(whitelist, Status("NOTRUNNING"), NoEntry, "X"));

        var bothByKey = Two("""
            rows from T7b_00 where row.key != "S3_9" && row.Land_Status == "RUNNING";
            rows from LAND.T7b_00 where row.key != "S3_9";
            output O : t = 1;
            """);
        Assert.True(ScriptRowActivity.ExcludedByKey(bothByKey, Status(null), NoEntry, "S3_9"));

        // Речення, де рядок неактивний, не рахується: лишається одне активне, і воно відкидає за ключем.
        var inactiveSecond = Two("""
            rows from T7b_00 where row.key != "S3_9";
            rows from LAND.T7b_00 where row.Land_Status == "RUNNING" active when row.Land_Status == "RUNNING";
            output O : t = 1;
            """);
        Assert.True(ScriptRowActivity.ExcludedByKey(inactiveSecond, Status(null), NoEntry, "S3_9"));
    }
}



