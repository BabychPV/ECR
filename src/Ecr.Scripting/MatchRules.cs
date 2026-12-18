using Ecr.Scripting.Optimization;

namespace Ecr.Scripting;

/// <summary>Атом правила рядків: <c>row.Колонка == значення</c> (лише позитивна рівність).</summary>
/// <param name="Column">Код колонки, як у тексті скрипта.</param>
/// <param name="Value">Значення: текст або запис довідника.</param>
public sealed record MatchRuleAtom(string Column, MatchValue Value);

/// <summary>Один диз'юнкт умови в нормальній формі: кон'юнкція атомів; порожньо — «усі рядки».</summary>
/// <param name="Atoms">Атоми за порядком першої згадки колонок.</param>
public sealed record MatchRuleTerm(IReadOnlyList<MatchRuleAtom> Atoms);

/// <summary>Умова <c>where</c> речення, розкладена на правила рядків.</summary>
/// <param name="Recognized">
/// Умову повністю виражено термами (кожен рядок, що задовольняє умову, задовольняє рівно якийсь терм, і навпаки).
/// <c>false</c> — у ній є конструкція, якої правила рівностей не виражають (<c>!=</c>, <c>!</c>, <c>null</c>, <c>row.key</c>,
/// забагато комбінацій): тоді <see cref="Terms"/> порожньо, і споживач не має права робити з неї жорстких висновків.
/// </param>
/// <param name="Terms">Терми (диз'юнкція); <c>[[]]</c> — умови немає, рядки всі.</param>
/// <param name="Text">Детермінований текст умови мовою скрипта (<see cref="MatchFactoring.Print"/>); порожньо — умови немає.</param>
public sealed record MatchRuleSet(bool Recognized, IReadOnlyList<MatchRuleTerm> Terms, string Text);

/// <summary>
/// ✎ integ-ms-script-rules: умова <c>where</c> речення <c>rows from</c> → правила рядків у формі колишніх формульних правил
/// (диз'юнкція кон'юнкцій позитивних рівностей) — щоб версія-скрипт давала ті самі підказки, коди правил і застосовність
/// обов'язкових входів, що й правила формульної версії.
/// </summary>
/// <remarks>
/// <para>
/// Перетворення ТОЧНЕ за значенням (<see cref="MatchEvaluator"/>: рівність порядкова, <c>in</c> — та сама рівність):
/// <c>A ∧ (B ∨ C) ≡ (A∧B) ∨ (A∧C)</c>, <c>x in (a, b) ≡ x==a ∨ x==b</c>; терм із двома різними значеннями однієї колонки
/// не збігається ні з чим і випадає; повтор атома чи терма прибирається.
/// </para>
/// <para>
/// ⛔ Будь-що інше (<c>!=</c>, <c>!</c>, <c>== null</c>, <c>row.key</c>) — <see cref="MatchRuleSet.Recognized"/> = <c>false</c>,
/// а не наближення: наближення дало б або хибне «рядок у межах методології» (Block, якого не мало бути), або мовчазне «поза
/// межами». Нерозпізнана умова лишається за точним обчислювачем рядків (<c>ScriptRowActivity</c>) і попередженням.
/// </para>
/// </remarks>
public static class MatchRules
{
    /// <summary>Стеля термів (комбінацій) на умову; більше — нерозпізнана.</summary>
    public const int MaxTerms = 256;

    /// <summary>Розкладає умову.</summary>
    /// <param name="where">Умова <c>where</c>; <c>null</c> — рядки всі.</param>
    public static MatchRuleSet Derive(MatchNode? where)
    {
        if (where is null)
        {
            return new MatchRuleSet(true, [new MatchRuleTerm([])], string.Empty);
        }

        var text = MatchFactoring.Print(where);
        var terms = Terms(where);
        return terms is null
            ? new MatchRuleSet(false, [], text)
            : new MatchRuleSet(true, terms, text);
    }

    private static List<MatchRuleTerm>? Terms(MatchNode node)
    {
        switch (node)
        {
            case MatchEquals { Negated: false } eq when Positive(eq.Column, eq.Value):
                return [new MatchRuleTerm([new MatchRuleAtom(eq.Column, eq.Value)])];
            case MatchIn @in when !MatchColumns.IsSpecial(@in.Column) && @in.Values.All(v => Positive(@in.Column, v)):
                return Distinct([.. @in.Values.Select(v => new MatchRuleTerm([new MatchRuleAtom(@in.Column, v)]))]);
            case MatchOr or:
                {
                    var left = Terms(or.Left);
                    var right = left is null ? null : Terms(or.Right);
                    return right is null ? null : Capped(Distinct([.. left!, .. right]));
                }

            case MatchAnd and:
                {
                    var left = Terms(and.Left);
                    var right = left is null ? null : Terms(and.Right);
                    if (right is null || (long)left!.Count * right.Count > MaxTerms * 4L)
                    {
                        return null;
                    }

                    var product = new List<MatchRuleTerm>();
                    foreach (var l in left)
                    {
                        foreach (var r in right)
                        {
                            if (Conjoin(l, r) is { } term)
                            {
                                product.Add(term);
                            }
                        }
                    }

                    return Capped(Distinct(product));
                }

            default:
                return null;
        }
    }

    private static bool Positive(string column, MatchValue value)
        => !MatchColumns.IsSpecial(column) && value is MatchValue.Text or MatchValue.Entry;

    /// <summary>Кон'юнкція двох термів; <c>null</c> — колонка з двома різними значеннями (не збігається ні з чим).</summary>
    private static MatchRuleTerm? Conjoin(MatchRuleTerm left, MatchRuleTerm right)
    {
        var atoms = new List<MatchRuleAtom>(left.Atoms);
        foreach (var atom in right.Atoms)
        {
            var same = atoms.Find(a => string.Equals(a.Column, atom.Column, StringComparison.OrdinalIgnoreCase));
            if (same is null)
            {
                atoms.Add(atom);
            }
            else if (!Equals(same.Value, atom.Value))
            {
                return null;
            }
        }

        return new MatchRuleTerm(atoms);
    }

    private static List<MatchRuleTerm>? Capped(List<MatchRuleTerm> terms) => terms.Count > MaxTerms ? null : terms;

    private static List<MatchRuleTerm> Distinct(List<MatchRuleTerm> terms)
    {
        var result = new List<MatchRuleTerm>(terms.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var term in terms)
        {
            if (seen.Add(Key(term)))
            {
                result.Add(term);
            }
        }

        return result;
    }

    /// <summary>Ключ терма без урахування порядку атомів (колонка — без регістру, як розв'язує оточення).</summary>
    public static string Key(MatchRuleTerm term)
    {
        ArgumentNullException.ThrowIfNull(term);
        return string.Join(
            '\u001e',
            term.Atoms
                .Select(a => a.Column.ToUpperInvariant() + '\u001f' + a.Value switch
                {
                    MatchValue.Text t => "t:" + t.Value,
                    MatchValue.Entry e => "e:" + e.RegistryCode.ToUpperInvariant() + '\u001f' + e.EntryCode,
                    _ => "n:",
                })
                .Order(StringComparer.Ordinal));
    }
}
