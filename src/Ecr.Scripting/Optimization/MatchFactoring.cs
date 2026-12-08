using System.Text;

namespace Ecr.Scripting.Optimization;

/// <summary>
/// Спрощення умови вибору рядків (<c>where</c>/<c>active when</c>) без зміни її значення для БУДЬ-ЯКОГО рядка.
/// </summary>
/// <remarks>
/// Форма, яку дає генератор: <c>(A ∧ B₁) ∨ (A ∧ B₂) ∨ …</c>, де атоми — <c>row.Колонка == значення</c>. Правила (булева алгебра,
/// <see cref="MatchEvaluator"/> — чиста двозначна функція рядка):
/// <list type="number">
/// <item>спільні кон'юнкти всіх диз'юнктів виносяться: <c>(A∧B₁)∨(A∧B₂) ≡ A∧(B₁∨B₂)</c>;</item>
/// <item>повтор диз'юнкта прибирається: <c>A ∨ A ≡ A</c>. Поглинання <c>A ∨ (A∧B) ≡ A</c> НЕ робиться: воно рівне за
/// значенням, але прибирає з тексту колонки й записи <c>B</c>;</item>
/// <item>залишки, що утворюють ДЕКАРТІВ добуток значень по колонках, стають кон'юнкцією <c>in</c>:
/// <c>∨ᵢⱼ (x==aᵢ ∧ y==bⱼ) ≡ x in (a…) ∧ y in (b…)</c>; одна колонка — <c>x in (…)</c>
/// (<c>MatchIn</c> — те саме <c>Equal</c>, що й <c>==</c>).</item>
/// </list>
/// ⛔ Не чіпає умов із <c>row.key</c> (<c>ScriptRowActivity.ExcludedByKey</c> дивиться на кон'юнкти верхнього рівня),
/// із запереченням чи вкладеним <c>||</c>: там структура несе зміст, а не лише значення.
/// Множина колонок (<c>MatchColumns</c> → <c>ColumnsOf</c>, <c>ExcludedEmpty</c>/<c>ExcludedInactive</c>, <c>ColumnIds</c> виключення)
/// і записів довідників (<c>RegistryEntries</c>) лишається тією самою: кожен атом входу є у виході (змінюється лише порядок).
/// </remarks>
public static class MatchFactoring
{
    /// <summary>Атом умови: колонка й значення (лише рівність).</summary>
    private readonly record struct Atom(string Column, MatchValue Value);

    /// <summary>Спрощує умову; <c>null</c> — спрощувати нічого (або форма не підтримана).</summary>
    /// <param name="node">Умова.</param>
    /// <param name="dropValueMutation">
    /// ⚠ Лише для тесту, що перевірка паритету ловить зламане правило: <c>in</c> втрачає останнє значення.
    /// </param>
    public static MatchNode? Simplify(MatchNode node, bool dropValueMutation = false)
    {
        ArgumentNullException.ThrowIfNull(node);
        var disjuncts = Disjuncts(node).ToList();
        var rows = new List<List<Atom>>(disjuncts.Count);
        foreach (var d in disjuncts)
        {
            var atoms = new List<Atom>();
            foreach (var c in Conjuncts(d))
            {
                if (c is not MatchEquals { Negated: false } eq || MatchColumns.IsSpecial(eq.Column))
                {
                    return null;
                }

                // Повтор атома в диз'юнкті (A ∧ A) — нічого не змінює; дві різні рівності на одній колонці — форма не наша.
                if (atoms.Any(a => a.Column == eq.Column))
                {
                    if (atoms.Contains(new Atom(eq.Column, eq.Value)))
                    {
                        continue;
                    }

                    return null;
                }

                atoms.Add(new Atom(eq.Column, eq.Value));
            }

            rows.Add(atoms);
        }

        // Порядок атомів першого диз'юнкта — порядок у виході (той самий порядок першої згадки колонок).
        var first = rows[0];
        var common = first.Where(a => rows.TrueForAll(r => r.Contains(a))).ToList();
        var residuals = rows
            .Select(r => r.Where(a => !common.Contains(a)).ToList())
            .ToList();

        // Дублікати диз'юнктів — та сама умова.
        var distinct = new List<List<Atom>>();
        foreach (var r in residuals)
        {
            if (!distinct.Exists(x => x.Count == r.Count && x.TrueForAll(r.Contains)))
            {
                distinct.Add(r);
            }
        }

        MatchNode? result;
        if (distinct.Exists(r => r.Count == 0))
        {
            // A ∨ (A ∧ B) ≡ A за значенням, але B зникла б із тексту: колонки B випали б з MatchColumns (ColumnsOf, ExcludedEmpty,
            // ColumnIds виключення), записи — з RegistryEntries. Тож поглинання — лише коли залишків немає зовсім (повтор диз'юнкта).
            if (distinct.Count > 1)
            {
                return null;
            }

            result = Conjoin(common.Select(Eq));
        }
        else if (Product(distinct) is { } columns)
        {
            var parts = new List<MatchNode>();
            foreach (var atom in first)
            {
                if (common.Contains(atom))
                {
                    parts.Add(Eq(atom));
                }
                else
                {
                    var values = columns[atom.Column];
                    if (dropValueMutation && values.Count > 1)
                    {
                        values = values.Take(values.Count - 1).ToList();
                    }

                    parts.Add(values.Count == 1 ? Eq(new Atom(atom.Column, values[0])) : new MatchIn(atom.Column, values));
                }
            }

            result = Conjoin(parts);
        }
        else if (common.Count > 0)
        {
            var parts = common.Select(MatchNode (a) => Eq(a)).ToList();
            parts.Add(Disjoin(distinct.Select(r => Conjoin(r.Select(Eq))!)));
            result = Conjoin(parts);
        }
        else
        {
            return null;
        }

        return result is not null && Print(result) != Print(node) ? result : null;
    }

    /// <summary>Друк умови мовою скрипта (верхній рівень: кон'юнкти через <c>&amp;&amp;</c>, кожен з нового рядка).</summary>
    /// <param name="node">Умова.</param>
    /// <param name="continuation">Відступ продовження (перед <c>&amp;&amp;</c>/<c>||</c>).</param>
    public static string Print(MatchNode node, string continuation = " ")
    {
        ArgumentNullException.ThrowIfNull(node);
        var sb = new StringBuilder();
        var conjuncts = Conjuncts(node).ToList();
        for (var i = 0; i < conjuncts.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(continuation).Append("&& ");
            }

            sb.Append(PrintOperand(conjuncts[i], conjuncts.Count > 1));
        }

        return sb.ToString();
    }

    private static string PrintOperand(MatchNode node, bool inConjunction)
        => node switch
        {
            MatchEquals eq => "row." + ColumnText(eq.Column) + (eq.Negated ? " != " : " == ") + ValueText(eq.Value),
            MatchIn i => "row." + ColumnText(i.Column) + " in (" + string.Join(", ", i.Values.Select(ValueText)) + ")",
            MatchNot n => "!(" + PrintOperand(n.Operand, false) + ")",
            MatchAnd a => (inConjunction ? "(" : string.Empty) + PrintOperand(a.Left, true) + " && " + PrintOperand(a.Right, true) + (inConjunction ? ")" : string.Empty),
            MatchOr o => "(" + string.Join(" || ", Disjuncts(o).Select(d => PrintOperand(d, true))) + ")",
            _ => throw new InvalidOperationException("Unknown match node."),
        };

    private static string ColumnText(string column) => MatchColumns.IsSpecial(column) ? "key" : column;

    private static string ValueText(MatchValue value)
        => value switch
        {
            MatchValue.Text t => ScriptSyntax.StringLiteral(t.Value),
            MatchValue.Entry e => "entry(" + ScriptSyntax.StringLiteral(e.RegistryCode) + ", " + ScriptSyntax.StringLiteral(e.EntryCode) + ")",
            _ => "null",
        };

    private static MatchEquals Eq(Atom atom) => new MatchEquals(atom.Column, atom.Value, false);

    private static MatchNode? Conjoin(IEnumerable<MatchNode> parts)
    {
        MatchNode? result = null;
        foreach (var p in parts)
        {
            result = result is null ? p : new MatchAnd(result, p);
        }

        return result;
    }

    private static MatchNode Disjoin(IEnumerable<MatchNode> parts)
    {
        MatchNode? result = null;
        foreach (var p in parts)
        {
            result = result is null ? p : new MatchOr(result, p);
        }

        return result!;
    }

    /// <summary>
    /// Якщо залишки — рівно декартів добуток значень по колонках (усі з тим самим набором колонок), значення кожної колонки
    /// в порядку першої появи; інакше <c>null</c>.
    /// </summary>
    private static Dictionary<string, List<MatchValue>>? Product(List<List<Atom>> residuals)
    {
        var columns = residuals[0].Select(a => a.Column).ToList();
        if (columns.Count == 0 || !residuals.TrueForAll(r => r.Count == columns.Count && r.TrueForAll(a => columns.Contains(a.Column))))
        {
            return null;
        }

        var values = columns.ToDictionary(c => c, _ => new List<MatchValue>(), StringComparer.Ordinal);
        foreach (var r in residuals)
        {
            foreach (var a in r)
            {
                if (!values[a.Column].Contains(a.Value))
                {
                    values[a.Column].Add(a.Value);
                }
            }
        }

        long product = 1;
        foreach (var c in columns)
        {
            product *= values[c].Count;
        }

        // Різні залишки (уже без дублів) з однаковим набором колонок: рівно добуток ⇔ їх стільки, скільки комбінацій.
        return product == residuals.Count ? values : null;
    }

    private static IEnumerable<MatchNode> Disjuncts(MatchNode node)
        => node is MatchOr o ? Disjuncts(o.Left).Concat(Disjuncts(o.Right)) : [node];

    private static IEnumerable<MatchNode> Conjuncts(MatchNode node)
        => node is MatchAnd a ? Conjuncts(a.Left).Concat(Conjuncts(a.Right)) : [node];
}
