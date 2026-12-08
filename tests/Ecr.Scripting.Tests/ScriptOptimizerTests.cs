using Ecr.Domain.Enums;
using Ecr.Scripting.Optimization;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Scripting.Tests;

/// <summary>
/// ✎ ms-script-optimize (AC-2): переписування тексту методології не змінює семантики. Перевіряє правила окремо й
/// умову <c>where</c> вичерпно: на кожному наборі значень колонок (включно з порожнім) спрощена умова дає те саме, що вихідна.
/// </summary>
/// <remarks>
/// Мутації: <see cref="ScriptOptimizerMutation.WhereFactorDropsValue"/> — червоніє
/// <see cref="Спрощення_where_ловить_навмисну_ваду"/>; <see cref="ScriptOptimizerMutation.ConstInlineAltersNumber"/> —
/// <see cref="Вбудована_константа_зберігає_текст_числа"/>.
/// </remarks>
public sealed class ScriptOptimizerTests
{
    private const string Generated = """
        rows from T1
            where (row.S == "RUN" && row.F == "LPG")
               || (row.S == "RUN" && row.F == "DIESEL")
               || (row.S == "RUN" && row.F == "GAS");

        const k1_CategorySelection_ = "Mangistau";
        const k2_Factor_ : one = 1000;
        const k3_Shift_ : one = -0.5;
        const EF_ : one = { LPG: 0.25, DIESEL: 0.5 };

        var Category = row.Region == k1_CategorySelection_ ? "LPG" : "DIESEL";
        output A : t = EF_[Category] * row.V / k2_Factor_ + k3_Shift_;
        output B : t = CONTAINS(row.Name, "x") ? EF_[Category] : 0;
        output C : t = CONTAINS(row.Name, "x") ? 1 : 2;
        """;

    private static readonly string[] Columns = ["A", "B", "C"];

    private static readonly string?[] Values = [null, "", "a", "b", "c"];

    private static readonly HashSet<string> AllRules = [.. ScriptOptimizationRules.All];

    private static ScriptOptimizeResult Optimize(
        string text, NumericMode mode = NumericMode.Legacy, ScriptOptimizerMutation mutation = ScriptOptimizerMutation.None, bool library = false,
        bool allRules = false)
        => ScriptOptimizer.Optimize(text, new ScriptOptimizeOptions(mode, library, allRules ? AllRules : null, mutation));

    private static CompiledScript Compiled(string text, NumericMode mode = NumericMode.Legacy)
    {
        var c = T.Compile(text, mode: mode);
        Assert.True(c.Diagnostics.Count == 0, T.Describe(c));
        return c.Script!;
    }

    private static MatchNode RandomDnf(Random random)
    {
        MatchNode? or = null;
        for (var d = random.Next(1, 5); d > 0; d--)
        {
            MatchNode? and = null;
            foreach (var column in Columns.Where(_ => random.Next(3) > 0))
            {
                MatchNode atom = new MatchEquals(column, new MatchValue.Text(Values[random.Next(2, Values.Length)]!), false);
                and = and is null ? atom : new MatchAnd(and, atom);
            }

            and ??= new MatchEquals("A", new MatchValue.Text("a"), false);
            or = or is null ? and : new MatchOr(or, and);
        }

        return or!;
    }

    /// <summary>Перебір усіх наборів значень трьох колонок (5³) — повна таблиця істинності.</summary>
    private static IEnumerable<Func<string, string?>> Assignments()
    {
        foreach (var a in Values)
        {
            foreach (var b in Values)
            {
                foreach (var c in Values)
                {
                    var map = new Dictionary<string, string?> { ["A"] = a, ["B"] = b, ["C"] = c };
                    yield return column => map.GetValueOrDefault(column);
                }
            }
        }
    }

    private static int Differences(int trees, ScriptOptimizerMutation mutation)
    {
        var random = new Random(20261208);
        var differences = 0;
        var simplified = 0;
        for (var i = 0; i < trees; i++)
        {
            var node = RandomDnf(random);
            var simple = MatchFactoring.Simplify(node, mutation == ScriptOptimizerMutation.WhereFactorDropsValue);
            if (simple is null)
            {
                continue;
            }

            simplified++;
            differences += Assignments().Count(row =>
                MatchEvaluator.Evaluate(node, row, (_, _) => null) != MatchEvaluator.Evaluate(simple, row, (_, _) => null));
        }

        Assert.True(simplified > trees / 10, $"спрощено лише {simplified} з {trees}");
        return differences;
    }

    /// <summary>Спрощена умова <c>where</c> рівна вихідній на всій таблиці істинності 2000 випадкових умов.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Спрощення_where_рівне_вихідній_умові_на_всіх_значеннях()
        => Assert.Equal(0, Differences(2000, ScriptOptimizerMutation.None));

    /// <summary>Доказ, що перевірка вище чутлива: правило, яке губить одне значення, дає розбіжності.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Спрощення_where_ловить_навмисну_ваду()
        => Assert.True(Differences(2000, ScriptOptimizerMutation.WhereFactorDropsValue) > 0);

    /// <summary>Згенерована форма <c>(A &amp;&amp; B1) || (A &amp;&amp; B2)</c> → <c>A &amp;&amp; F in (…)</c>; колонки й записи ті самі.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Повтор_умови_в_where_виноситься_і_список_стає_in()
    {
        var result = Optimize(Generated);

        Assert.Null(result.Refused);
        Assert.Contains("where row.S == \"RUN\"\n       && row.F in (\"LPG\", \"DIESEL\", \"GAS\")", result.Text, StringComparison.Ordinal);
        var before = Compiled(Generated);
        var after = Compiled(result.Text);
        Assert.Equal(before.MatchColumns.Order(StringComparer.Ordinal), after.MatchColumns.Order(StringComparer.Ordinal));
        Assert.Equal(before.Outputs, after.Outputs);
    }

    /// <summary>Згенеровані скалярні константи вбудовуються тим самим текстом числа (масштаб decimal не змінюється).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Вбудована_константа_зберігає_текст_числа()
    {
        var result = Optimize(Generated);

        Assert.DoesNotContain("k1_CategorySelection_", result.Text, StringComparison.Ordinal);
        Assert.Contains("row.Region == \"Mangistau\"", result.Text, StringComparison.Ordinal);
        Assert.Contains("row.V / 1000 + (-0.5)", result.Text, StringComparison.Ordinal);
        Assert.Contains("const EF_ : one", result.Text, StringComparison.Ordinal); // мапи й незгенеровані імена — без змін

        var mutated = Optimize(Generated, mutation: ScriptOptimizerMutation.ConstInlineAltersNumber);
        Assert.DoesNotContain("row.V / 1000 + (-0.5)", mutated.Text, StringComparison.Ordinal);
    }

    /// <summary>Константа в умові <c>reject</c> лишається: текст умови потрапляє в деталі відмови рядка.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Константа_в_reject_не_вбудовується()
    {
        const string text = """
            rows from T1;
            const k1_Limit_ : one = 5;
            reject when row.V > k1_Limit_;
            output A : t = row.V;
            """;

        var result = Optimize(text);

        Assert.Contains("reject when row.V > k1_Limit_;", result.Text, StringComparison.Ordinal);
        Assert.Contains("const k1_Limit_", result.Text, StringComparison.Ordinal);
    }

    /// <summary>Невикористана константа зникає зі скрипту, але не з бібліотеки (її читають імпортери).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Невикористана_константа_прибирається_лише_поза_бібліотекою()
    {
        const string script = "rows from T1;\nconst Unused_ : one = 3;\noutput A : t = row.V;\n";
        const string library = "const Unused_ : one = 3;\n";

        Assert.DoesNotContain("Unused_", Optimize(script).Text, StringComparison.Ordinal);
        Assert.False(Optimize(library, library: true).Changed);
    }

    /// <summary>
    /// Legacy маскує NaN/∞ до 0 на КОЖНОМУ кроці: виносити арифметику в окремий <c>var</c> не можна (маска змінила б результат).
    /// Strict — можна; рядкові/логічні вирази — в обох режимах.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Арифметика_виноситься_лише_в_Strict()
    {
        const string text = """
            rows from T1;
            output A : t = (row.V / row.W + row.X * row.Y) * 2;
            output B : t = (row.V / row.W + row.X * row.Y) * 3;
            """;

        Assert.False(Optimize(text, NumericMode.Legacy, allRules: true).Changed);
        var strict = Optimize(text, NumericMode.Strict, allRules: true);
        Assert.True(strict.Text.Contains("var Shared1_ = row.V / row.W + row.X * row.Y;", StringComparison.Ordinal), strict.Text + "|" + strict.Refused);
        Assert.Contains("output A : t = (Shared1_) * 2;", strict.Text, StringComparison.Ordinal);
    }

    /// <summary>Повторний рядковий вираз (лише явним правилом) виноситься в Legacy; у <c>var</c>, видиме в обох місцях.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Повторний_рядковий_вираз_виноситься_в_Legacy()
    {
        Assert.DoesNotContain("Shared1_", Optimize(Generated).Text, StringComparison.Ordinal); // за замовчуванням правило вимкнене
        var result = Optimize(Generated, allRules: true);

        Assert.Contains("var Shared1_ = CONTAINS(row.Name, \"x\");", result.Text, StringComparison.Ordinal);
        Assert.Contains("output C : t = Shared1_ ? 1 : 2;", result.Text, StringComparison.Ordinal);
        _ = Compiled(result.Text);
    }

    /// <summary>
    /// Вираз, що обчислюється лише в гілці (тернарний, <c>if</c>), не виноситься перед умовою: інакше він рахувався б (і міг
    /// впасти) там, де раніше не рахувався.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Вираз_лише_в_гілці_не_виноситься_перед_умовою()
    {
        const string text = """
            rows from T1;
            output A : t = row.F == "x" ? CONTAINS(StripSpaces(row.Name), "x") : 0;
            output B : t = row.F == "y" ? CONTAINS(StripSpaces(row.Name), "x") : 1;
            """;

        const string unconditional = """
            rows from T1;
            var N = CONTAINS(StripSpaces(row.Name), "x");
            output A : t = row.F == "x" ? CONTAINS(StripSpaces(row.Name), "x") : 0;
            """;

        Assert.False(Optimize(text, NumericMode.Strict, allRules: true).Changed);
        var control = Optimize(unconditional, NumericMode.Strict, allRules: true);
        Assert.True(control.Changed, control.Text + "|" + control.Refused); // контроль: безумовна поява — береться наявний var
    }

    /// <summary>Друге застосування нічого не змінює: оптимізатор доходить до нерухомої точки за один прохід.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Повторна_оптимізація_нічого_не_змінює()
    {
        var once = Optimize(Generated, allRules: true);

        Assert.False(Optimize(once.Text, allRules: true).Changed);
    }

    /// <summary>Текст із помилкою компіляції не переписується.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Текст_з_помилкою_не_переписується()
    {
        var result = Optimize("rows from T1;\nconst k1_X_ = 1;\noutput A : t = row.V + ;\n");

        Assert.False(result.Changed);
        Assert.NotNull(result.Refused);
    }
}
