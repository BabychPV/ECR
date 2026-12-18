using Xunit;

namespace Ecr.Scripting.Tests;

/// <summary>
/// ✎ integ-ms-script-rules (людина: «правильніше блокувати лише тоді, коли гілка справді виконується для рядка, а інакше нічого
/// не вимагати»): умова гілок поля (<see cref="ScriptBranchGuards"/>) обчислюється над значеннями рядка (<see cref="BranchGuard"/>)
/// — синтетична методологія, створена в тесті (AC-U), без жодного коду реальної методології.
/// </summary>
/// <remarks>
/// Мутація (локально): у <c>RowGuards.Evaluate</c> вважати кожну гілку виконуваною (<c>return Executes</c> одразу) — червоні всі
/// тести з <c>Skipped</c> / <c>ConditionMissing</c>.
/// </remarks>
public sealed class ScriptBranchGuardsTests
{
    private static readonly string[] Columns = ["K", "P", "A", "B", "F", "G", "Q"];

    private static int Id(string code) => Array.FindIndex(Columns, c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)) + 1;

    private static GuardColumnKind Kind(string code) => code.ToUpperInvariant() switch
    {
        "P" or "Q" => GuardColumnKind.Number,
        "F" => GuardColumnKind.Registry,
        _ => GuardColumnKind.Text,
    };

    private static ScriptGuardSet Guards(string body, Func<string, string, long?>? entry = null)
    {
        var c = T.WithRows(body);
        Assert.True(c.Diagnostics.Count == 0, T.Describe(c));
        return ScriptBranchGuards.Of(c.Script!, entry);
    }

    private static BranchGuardResult Eval(ScriptGuardSet set, string field, params (string Code, string? Value)[] row)
    {
        var table = BranchGuard.Parse(set.Conditions);
        Assert.NotNull(table);
        var bound = table!.Bind(code => Id(code) > 0 ? (Id(code), Kind(code)) : null);
        var values = row.ToDictionary(r => Id(r.Code), r => r.Value);
        var paths = BranchGuard.ParsePaths(set.Fields[field]);
        Assert.NotNull(paths);
        return bound.ForRow(id => values.GetValueOrDefault(id) is not null, id => values.GetValueOrDefault(id)).Evaluate(paths!);
    }

    [Fact]
    public void Поле_гілки_if_потрібне_лише_рядку_де_гілка_виконується()
    {
        var set = Guards("if (row.K == \"Gas\") {\n  output O : t = row.A;\n} else {\n  output O : t = row.B;\n}");
        Assert.Equal(BranchGuardOutcome.Executes, Eval(set, "A", ("K", "Gas")).Outcome);
        Assert.Equal(BranchGuardOutcome.Skipped, Eval(set, "A", ("K", "Oil")).Outcome);
        Assert.Equal(BranchGuardOutcome.Skipped, Eval(set, "B", ("K", "Gas")).Outcome);
        Assert.Equal(BranchGuardOutcome.Executes, Eval(set, "B", ("K", "Oil")).Outcome);
    }

    [Fact]
    public void Порожнє_поле_умови_вимагає_саме_його_не_мовчки()
    {
        var set = Guards("if (row.K == \"Gas\") {\n  output O : t = row.A;\n} else {\n  output O : t = 0;\n}");
        var result = Eval(set, "A", ("K", null));
        Assert.Equal(BranchGuardOutcome.ConditionMissing, result.Outcome);
        Assert.Equal([Id("K")], result.MissingColumns);
    }

    [Fact]
    public void Вкладені_гілки_потребують_усіх_умов()
    {
        var set = Guards(
            "if (row.K == \"Gas\") {\n  if (row.P > 10) {\n    output O : t = row.A;\n  } else {\n    output O : t = 0;\n  }\n} else {\n  output O : t = 0;\n}");
        Assert.Equal(BranchGuardOutcome.Executes, Eval(set, "A", ("K", "Gas"), ("P", "12")).Outcome);
        Assert.Equal(BranchGuardOutcome.Skipped, Eval(set, "A", ("K", "Gas"), ("P", "5")).Outcome);
        Assert.Equal(BranchGuardOutcome.Skipped, Eval(set, "A", ("K", "Oil"), ("P", null)).Outcome);
        var missing = Eval(set, "A", ("K", "Gas"), ("P", null));
        Assert.Equal(BranchGuardOutcome.ConditionMissing, missing.Outcome);
        Assert.Equal([Id("P")], missing.MissingColumns);
    }

    [Fact]
    public void Після_reject_поле_потрібне_лише_невідкинутому_рядку()
    {
        var set = Guards("reject when row.K == \"x\";\noutput O : t = row.A;");
        Assert.Equal(BranchGuardOutcome.Skipped, Eval(set, "A", ("K", "x")).Outcome);
        Assert.Equal(BranchGuardOutcome.Executes, Eval(set, "A", ("K", "y")).Outcome);
    }

    [Fact]
    public void Змінна_і_константа_в_умові_вбудовуються_тернарний_оператор_обчислюється()
    {
        var set = Guards("const lim : one = 5;\nvar c = row.P < lim ? \"lo\" : \"hi\";\noutput O : t = c == \"hi\" ? row.A : 0;");
        Assert.Equal(BranchGuardOutcome.Executes, Eval(set, "A", ("P", "7")).Outcome);
        Assert.Equal(BranchGuardOutcome.Skipped, Eval(set, "A", ("P", "3")).Outcome);
    }

    [Fact]
    public void Логічні_і_або_та_in_як_у_рушії()
    {
        var set = Guards("output O : t = row.K in (\"a\", \"b\") && row.G != \"z\" ? row.A : 0;");
        Assert.Equal(BranchGuardOutcome.Executes, Eval(set, "A", ("K", "b"), ("G", "y")).Outcome);
        Assert.Equal(BranchGuardOutcome.Skipped, Eval(set, "A", ("K", "b"), ("G", "z")).Outcome);
        Assert.Equal(BranchGuardOutcome.Skipped, Eval(set, "A", ("K", "c"), ("G", null)).Outcome);
    }

    [Fact]
    public void Запис_довідника_розвязано_в_Id_на_збереженні()
    {
        var set = Guards("output O : t = row.F == entry(\"REG\", \"X\") ? row.A : 0;", (registry, code) => registry == "REG" && code == "X" ? 42 : null);
        Assert.Equal(BranchGuardOutcome.Executes, Eval(set, "A", ("F", "42")).Outcome);
        Assert.Equal(BranchGuardOutcome.Skipped, Eval(set, "A", ("F", "43")).Outcome);
    }

    [Fact]
    public void Запис_довідника_якого_немає_умову_не_розпізнано()
    {
        var set = Guards("output O : t = row.F == entry(\"REG\", \"X\") ? row.A : 0;", (_, _) => null);
        Assert.Equal(BranchGuardOutcome.Unrecognized, Eval(set, "A", ("F", "42")).Outcome);
    }

    [Fact]
    public void Умова_через_мапу_констант_не_розпізнана_лише_попередження()
    {
        var set = Guards("const m : one = {\n  a: 1,\n  b: 2,\n};\noutput O : t = m[row.K] > 1 ? row.A : 0;");
        Assert.Equal(BranchGuardOutcome.Unrecognized, Eval(set, "A", ("K", "b")).Outcome);
    }

    [Fact]
    public void Поле_на_кожному_шляху_умови_не_має()
    {
        var set = Guards("output O : t = row.K == \"Gas\" ? row.A : row.A + 1;");
        Assert.False(set.Fields.ContainsKey("K"));
        Assert.Equal(BranchGuardOutcome.Executes, Eval(set, "A", ("K", "Oil")).Outcome);
    }

    [Fact]
    public void Поле_через_key_має_умову_не_розпізнано_як_доти()
    {
        var set = Guards("output O : t = key(row.F) == \"x\" ? 1 : 0;");
        Assert.True(set.Fields.TryGetValue("F", out var guard));
        var paths = BranchGuard.ParsePaths(guard);
        Assert.True(paths is null || paths.All(p => p is null), guard);
    }

    [Fact]
    public void Розбір_кешується_за_текстом()
    {
        var set = Guards("reject when row.K == \"x\";\noutput O : t = row.A;");
        Assert.Same(BranchGuard.Parse(set.Conditions), BranchGuard.Parse(set.Conditions));
        Assert.Same(BranchGuard.ParsePaths(set.Fields["A"]), BranchGuard.ParsePaths(set.Fields["A"]));
    }

    [Fact]
    public void Кожна_умова_обчислюється_раз_на_рядок()
    {
        var set = Guards("reject when row.K == \"x\";\noutput O : t = row.A + row.B;");
        var bound = BranchGuard.Parse(set.Conditions)!.Bind(code => (Id(code), Kind(code)));
        var reads = 0;
        var row = bound.ForRow(_ => true, id => { reads++; return id == Id("K") ? "y" : "1"; });
        Assert.Equal(BranchGuardOutcome.Executes, row.Evaluate(BranchGuard.ParsePaths(set.Fields["A"])!).Outcome);
        Assert.Equal(BranchGuardOutcome.Executes, row.Evaluate(BranchGuard.ParsePaths(set.Fields["B"])!).Outcome);
        Assert.Equal(1, reads);
    }

    [Fact]
    public void Змінна_з_тим_самим_іменем_у_сусідніх_блоках_вбудовується_зі_своєї_області()
    {
        // ✎ L-огляд #1315: var t у then/else — дві різні змінні; умова «t > 5» у кожній гілці — своя.
        var set = Guards(
            "if (row.K == \"x\") {\n  var t = row.P;\n  if (t > 5) {\n    output O : t = row.A;\n  } else {\n    output O : t = 0;\n  }\n"
            + "} else {\n  var t = row.Q;\n  if (t > 5) {\n    output O : t = row.B;\n  } else {\n    output O : t = 0;\n  }\n}");
        Assert.Equal(BranchGuardOutcome.Executes, Eval(set, "A", ("K", "x"), ("P", "6"), ("Q", "1")).Outcome);
        Assert.Equal(BranchGuardOutcome.Skipped, Eval(set, "A", ("K", "x"), ("P", "3"), ("Q", "9")).Outcome);
        Assert.Equal(BranchGuardOutcome.Skipped, Eval(set, "A", ("K", "y"), ("P", "9"), ("Q", "9")).Outcome);
        Assert.Equal(BranchGuardOutcome.Executes, Eval(set, "B", ("K", "y"), ("P", "1"), ("Q", "6")).Outcome);
        Assert.Equal(BranchGuardOutcome.Skipped, Eval(set, "B", ("K", "y"), ("P", "9"), ("Q", "3")).Outcome);
    }
}
