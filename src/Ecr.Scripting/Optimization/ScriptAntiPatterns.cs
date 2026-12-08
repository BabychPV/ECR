using Ecr.Expressions.Ast;
using Ecr.Scripting.Parsing;
using Ecr.Scripting.Syntax;

namespace Ecr.Scripting.Optimization;

/// <summary>Коди шаблонів неоптимальності (каталог AC-1).</summary>
public static class ScriptAntiPatternCodes
{
    /// <summary>Та сама умова <c>row.X == …</c> повторена в кількох диз'юнктах <c>where</c>/<c>active when</c>.</summary>
    public const string WhereRepeatedCondition = "where-repeated-condition";

    /// <summary>Ланцюг <c>row.X == a || row.X == b …</c> по одній колонці замість <c>row.X in (a, b, …)</c> (зайві атоми).</summary>
    public const string WhereEqualityChain = "where-equality-chain";

    /// <summary>Константа без жодного посилання.</summary>
    public const string ConstUnused = "const-unused";

    /// <summary>Згенерована безіменна скалярна константа <c>k&lt;n&gt;_…</c> (текст або число) замість літерала.</summary>
    public const string ConstGeneratedScalar = "const-generated-scalar";

    /// <summary>Константа з тим самим значенням і одиницею, що й раніше оголошена (дубль таблиці/числа).</summary>
    public const string ConstDuplicateValue = "const-duplicate-value";

    /// <summary>Той самий нетривіальний підвираз кілька разів в ОДНОМУ операторі (зайві обчислення).</summary>
    public const string RepeatedInStatement = "repeated-subexpression-in-statement";

    /// <summary>Той самий нетривіальний вираз у кількох операторах (обчислюється щоразу заново).</summary>
    public const string RepeatedAcrossStatements = "repeated-expression-across-statements";

    /// <summary>Оператори з однаковим виразом, що відрізняються лише іменем таблиці констант (кандидати у функцію).</summary>
    public const string TemplatedStatements = "templated-statements";

    /// <summary>Арифметика з нульовою константою (<c>k * 0</c>, <c>+ 0 / d</c>) — мертві доданки.</summary>
    public const string ZeroConstantArithmetic = "zero-constant-arithmetic";
}

/// <summary>Підрахунок шаблонів неоптимальності в тексті скрипта (лише аналіз, текст не змінюється).</summary>
public static class ScriptAntiPatterns
{
    /// <summary>Аналізує текст; ключ — код шаблону (<see cref="ScriptAntiPatternCodes"/>), значення — кількість входжень.</summary>
    /// <param name="text">Текст скрипта.</param>
    /// <returns><c>null</c>, якщо текст не розбирається.</returns>
    public static IReadOnlyDictionary<string, int>? Analyze(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var parsed = ScriptParser.Parse(text);
        if (parsed.Aborted || parsed.Diagnostics.Count > 0)
        {
            return null;
        }

        var program = parsed.Program;
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        void Add(string code, int n)
        {
            if (n > 0)
            {
                counts[code] = counts.GetValueOrDefault(code) + n;
            }
        }

        // ── умови вибору рядків ──
        foreach (var rows in program.Items.OfType<RowsSyntax>())
        {
            foreach (var match in new[] { rows.Where, rows.Active })
            {
                if (match is null)
                {
                    continue;
                }

                var atoms = Atoms(match).ToList();
                Add(ScriptAntiPatternCodes.WhereRepeatedCondition, atoms.Count - atoms.Distinct().Count());
                var disjuncts = Disjuncts(match).Select(d => Atoms(d).Distinct().ToList()).ToList();
                if (disjuncts.Count > 1)
                {
                    // Атоми однієї колонки з різними значеннями в різних диз'юнктах: n значень замість одного `in`.
                    var perColumn = disjuncts.SelectMany(d => d).Distinct().GroupBy(a => a.Column);
                    Add(ScriptAntiPatternCodes.WhereEqualityChain, perColumn.Where(g => g.Count() > 1).Sum(g => g.Count() - 1));
                }
            }
        }

        // ── константи ──
        var consts = program.Items.OfType<ConstSyntax>().ToList();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in AllRoots(program))
        {
            names.UnionWith(ScriptSyntax.Names(root));
        }

        Add(ScriptAntiPatternCodes.ConstUnused, consts.Count(c => !names.Contains(c.Name)));
        Add(ScriptAntiPatternCodes.ConstGeneratedScalar, consts.Count(c => c.Value is ConstScalarSyntax && IsGenerated(c.Name)));
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in consts)
        {
            if (!values.Add((c.Unit?.Code ?? string.Empty) + "=" + ValueKey(c.Value)))
            {
                Add(ScriptAntiPatternCodes.ConstDuplicateValue, 1);
            }
        }

        var zeroConsts = consts
            .Where(c => c.Value is ConstScalarSyntax { IsNumber: true, Value: decimal d } && d == 0m)
            .Select(c => c.Name)
            .ToHashSet(StringComparer.Ordinal);

        // ── вирази ──
        var statements = Statements(program.Items.OfType<StatementSyntax>()).ToList();
        var acrossStatements = new Dictionary<string, int>(StringComparer.Ordinal);
        var templates = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var statement in statements)
        {
            var roots = ScriptSyntax.Roots(statement).Select(r => r.Node).ToList();
            var keys = new Dictionary<string, (int Count, int Size)>(StringComparer.Ordinal);
            foreach (var node in roots.SelectMany(r => ScriptSyntax.Descendants(r)).Select(s => s.Node).Where(Worth))
            {
                var key = ScriptSyntax.Key(node);
                var size = ScriptSyntax.Size(node);
                keys[key] = (keys.GetValueOrDefault(key).Count + 1, size);
            }

            // Лише максимальні повтори: підвираз, що повторюється тільки всередині більшого повтору, не рахується вдруге.
            var repeated = keys.Where(k => k.Value.Count > 1).OrderByDescending(k => k.Value.Size).ToList();
            var counted = new List<string>();
            foreach (var (key, (count, _)) in repeated)
            {
                if (counted.Exists(big => big.Contains(key, StringComparison.Ordinal) && keys[big].Count >= count))
                {
                    continue;
                }

                counted.Add(key);
                Add(ScriptAntiPatternCodes.RepeatedInStatement, count - 1);
            }

            foreach (var key in keys.Keys)
            {
                acrossStatements[key] = acrossStatements.GetValueOrDefault(key) + 1;
            }

            if (statement is VarSyntax or OutputSyntax && roots.Count > 0)
            {
                var init = statement is VarSyntax v ? v.Init : ((OutputSyntax)statement).Init;
                if (ScriptSyntax.Size(init) >= 7)
                {
                    var shape = ScriptSyntax.Key(Shape(init, consts));
                    templates[shape] = templates.GetValueOrDefault(shape) + 1;
                }
            }

            foreach (var node in roots.SelectMany(ScriptSyntax.AllNodes))
            {
                if (node is BinaryExpr { Op: BinaryOperator.Multiply or BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Divide } b
                    && (IsZero(b.Left, zeroConsts) || IsZero(b.Right, zeroConsts)))
                {
                    Add(ScriptAntiPatternCodes.ZeroConstantArithmetic, 1);
                }
            }
        }

        // Повтор між операторами — лише максимальні ключі (вкладені в уже пораховані не дублюються).
        var across = acrossStatements.Where(p => p.Value > 1).OrderByDescending(p => p.Key.Length).ToList();
        var countedAcross = new List<string>();
        foreach (var (key, n) in across)
        {
            if (countedAcross.Exists(big => big.Contains(key, StringComparison.Ordinal) && acrossStatements[big] >= n))
            {
                continue;
            }

            countedAcross.Add(key);
            Add(ScriptAntiPatternCodes.RepeatedAcrossStatements, n - 1);
        }

        Add(ScriptAntiPatternCodes.TemplatedStatements, templates.Values.Where(n => n > 1).Sum(n => n - 1));
        return counts;
    }

    private readonly record struct Atom(string Column, string Value);

    private static IEnumerable<Atom> Atoms(MatchNode node)
        => node switch
        {
            MatchAnd a => Atoms(a.Left).Concat(Atoms(a.Right)),
            MatchOr o => Atoms(o.Left).Concat(Atoms(o.Right)),
            MatchNot n => Atoms(n.Operand),
            MatchEquals e => [new Atom(e.Column, (e.Negated ? "!" : "=") + e.Value)],
            MatchIn i => i.Values.Select(v => new Atom(i.Column, "=" + v)),
            _ => [],
        };

    private static IEnumerable<MatchNode> Disjuncts(MatchNode node)
        => node is MatchOr o ? Disjuncts(o.Left).Concat(Disjuncts(o.Right)) : [node];

    private static IEnumerable<StatementSyntax> Statements(IEnumerable<StatementSyntax> statements)
    {
        foreach (var s in statements)
        {
            yield return s;
            foreach (var block in ScriptSyntax.Blocks(s))
            {
                foreach (var inner in Statements(block.Statements))
                {
                    yield return inner;
                }
            }
        }
    }

    private static IEnumerable<Expr> AllRoots(ProgramSyntax program)
        => program.Items.SelectMany(item => item switch
        {
            FunctionSyntax f => [f.Body],
            RegistryAsOfSyntax r => [r.Date],
            StatementSyntax s => ScriptSyntax.SubtreeRoots(s),
            _ => Enumerable.Empty<Expr>(),
        });

    private static bool IsGenerated(string name)
        => name.Length > 2 && name[0] == 'k' && char.IsAsciiDigit(name[1]) && name.Contains('_', StringComparison.Ordinal);

    private static bool Worth(Expr e)
        => e is not (NameExpr or RowExpr or KeyExpr or EntryExpr or NumberExpr or StringExpr or BoolExpr or NullExpr or PeriodExpr or HeaderExpr)
           && (ScriptSyntax.Size(e) >= 7 || (ScriptSyntax.Size(e) >= 3 && ScriptSyntax.AllNodes(e).Any(n => n is CallExpr or LibCallExpr or AggregateExpr)));

    private static bool IsZero(Expr e, HashSet<string> zeroConsts)
        => e is NumberExpr { Value: 0m } || (e is NameExpr n && zeroConsts.Contains(n.Name));

    private static string ValueKey(ConstValueSyntax value)
        => value switch
        {
            ConstScalarSyntax s => (s.IsNumber ? "N:" : "S:") + Convert.ToString(s.Value, System.Globalization.CultureInfo.InvariantCulture),
            ConstMapSyntax m => "{" + string.Join(",", m.Entries.Select(e => e.Key + ":" + ValueKey(e.Value))) + "}",
            _ => "?",
        };

    /// <summary>Вираз, у якому імена констант-мап замінено на одне ім'я: оператори з однаковою «формою» — шаблонні.</summary>
    private static Expr Shape(Expr e, List<ConstSyntax> consts)
    {
        var maps = consts.Where(c => c.Value is ConstMapSyntax).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        return Rewrite(e);

        Expr Rewrite(Expr x) => x switch
        {
            NameExpr n when maps.Contains(n.Name) => n with { Name = "$map" },
            IndexExpr ix => ix with { Target = Rewrite(ix.Target), Keys = [.. ix.Keys.Select(Rewrite)] },
            BinaryExpr b => b with { Left = Rewrite(b.Left), Right = Rewrite(b.Right) },
            UnaryExpr u => u with { Operand = Rewrite(u.Operand) },
            TernaryExpr t => t with { Cond = Rewrite(t.Cond), WhenTrue = Rewrite(t.WhenTrue), WhenFalse = Rewrite(t.WhenFalse) },
            CallExpr c => c with { Args = [.. c.Args.Select(Rewrite)] },
            InExpr i => i with { Value = Rewrite(i.Value), Items = [.. i.Items.Select(Rewrite)] },
            _ => x,
        };
    }
}
