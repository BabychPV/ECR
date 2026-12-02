using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Scripting;

namespace Ecr.MethodologyScriptMigration.Conversion;

/// <summary>Застосовність одного виходу: звідки взято перелік і що з нього виключено.</summary>
/// <param name="OutputCode">Код виходу.</param>
/// <param name="Line">Рядок оператора в тексті.</param>
/// <param name="Maps">Мапи коефіцієнтів, які вихід індексує категорією (з урахуванням проміжних <c>var</c>).</param>
/// <param name="Clause">Умова <c>when (…)</c>; <c>null</c> — речення не потрібне (виключень немає або мап за категорією немає).</param>
/// <param name="Excluded">Незастосовні категорії (для виходу по речовині — «категорія/речовина») і мапа, якій бракує ключа.</param>
public sealed record OutputApplicability(
    string OutputCode, int Line, IReadOnlyList<string> Maps, string? Clause, IReadOnlyList<(string Item, string MissingIn)> Excluded);

/// <summary>Результат: новий текст і розбір по виходах.</summary>
/// <param name="Text">Текст із реченнями <c>when (…)</c>; без змін, якщо жодне не потрібне.</param>
/// <param name="Outputs">Розбір кожного оператора <c>output</c> за порядком тексту.</param>
public sealed record ApplicabilityResult(string Text, IReadOnlyList<OutputApplicability> Outputs)
{
    /// <summary>Чи додано хоч одне речення.</summary>
    public bool Changed => Outputs.Any(o => o.Clause is not null);
}

/// <summary>
/// ✎ b29 na-not-applicable (варіант 2, рішення людини 02.12): оголошує для кожного виходу скрипта, до яких категорій рядка
/// (для виходу по речовині — до яких пар «категорія × речовина») він застосовний — речення <c>when (…)</c>.
/// </summary>
/// <remarks>
/// <para>
/// Перелік — це категорії (пари), для яких ІСНУЄ ключ у КОЖНІЙ мапі коефіцієнтів, яку вихід індексує змінною
/// <c>Category</c> (напряму чи через <c>var</c>): <c>M[Category]</c> і <c>M[Category][S.code]</c>. Саме відсутній ключ і давав
/// <c>#N/A</c> для пар, яких не рахував і старий рушій. Всесвіт категорій — об'єднання ключів цих мап по всьому скрипту.
/// </para>
/// <para>
/// ⚠ Перелік виводиться з мап НА МОМЕНТ конвертації і тому виключає й справжній пропущений коефіцієнт, якщо такий є. Тому
/// звіт (<see cref="OutputApplicability.Excluded"/>) називає кожне виключення і мапу, якій бракує ключа, — його переглядають
/// до публікації. Після публікації перелік зафіксовано в тексті: відсутній ключ для категорії зі списку (зокрема коефіцієнт,
/// прибраний наступною версією) — знову справжня помилка <c>#N/A</c>.
/// </para>
/// <para>
/// ⛔ Текст змінюється ЛИШЕ вставкою <c> when (…)</c> між одиницею виходу і <c>=</c>; решта байтів — як були. Числа не
/// змінюються: незастосовний вихід, вираз якого все ж дав число, пише його як і раніше (<c>ScriptRowRun.Output</c>).
/// </para>
/// </remarks>
public static partial class ApplicabilityDeclarer
{
    /// <summary>Ім'я змінної категорії рядка, яку генерує конвертер (<c>var Category = …</c>).</summary>
    public const string CategoryVariable = "Category";

    /// <summary>Оголошує застосовність виходів скрипта.</summary>
    /// <param name="text">Текст чинної версії.</param>
    /// <exception cref="InvalidOperationException">Скрипт не компілюється, або новий текст дав нові діагностики.</exception>
    public static ApplicabilityResult Declare(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var before = Compile(text);
        var script = before.Script ?? throw new InvalidOperationException(
            "Скрипт не компілюється: " + string.Join("; ", before.Diagnostics.Select(d => d.Message)));

        var vars = new Dictionary<string, AstNode>(StringComparer.Ordinal);
        var outputs = new List<(OutputStatement Statement, IReadOnlyList<string> Substances)>();
        Walk(script.Statements, vars, outputs, []);

        // Всесвіт категорій: ключі верхнього рівня всіх мап, які будь-який вихід індексує категорією.
        var analysed = outputs
            .Select(o => (o.Statement, o.Substances, Lookups: Lookups(o.Statement.Expr, vars)))
            .ToList();
        var universe = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (_, _, lookups) in analysed)
        {
            foreach (var lookup in lookups.Found)
            {
                if (script.Constants.TryGetValue(lookup.Map, out var map) && map.Map is { } keys)
                {
                    universe.UnionWith(keys.Keys);
                }
            }
        }

        var result = new List<OutputApplicability>();
        var lines = text.Split('\n');
        foreach (var (statement, substances, lookups) in analysed)
        {
            var item = Analyse(script, statement, substances, lookups, universe);
            result.Add(item);
            if (item.Clause is not null)
            {
                lines[statement.Line - 1] = Insert(lines[statement.Line - 1], statement, item.Clause);
            }
        }

        var declared = string.Join('\n', lines);
        if (result.Any(o => o.Clause is not null))
        {
            var after = Compile(declared);
            if (after.Script is null || after.Diagnostics.Count > before.Diagnostics.Count)
            {
                throw new InvalidOperationException(
                    "Текст із реченнями when не компілюється: " + string.Join("; ", after.Diagnostics.Select(d => d.Message)));
            }

            if (!string.Equals(Strip(declared), text, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Новий текст відрізняється від чинного не лише реченнями when.");
            }
        }

        return new ApplicabilityResult(declared, result);
    }

    /// <summary>Прибирає всі вставлені речення <c> when (…)</c> — для перевірки «змінено лише це».</summary>
    /// <param name="text">Текст із реченнями.</param>
    public static string Strip(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var match = OutputHead().Match(lines[i]);
            if (!match.Success)
            {
                continue;
            }

            var start = match.Index + match.Length;
            if (string.CompareOrdinal(lines[i], start, " when (", 0, 7) != 0)
            {
                continue;
            }

            var end = ClauseEnd(lines[i], start + 6);
            lines[i] = lines[i][..start] + lines[i][(end + 1)..];
        }

        return string.Join('\n', lines);
    }

    private static ScriptCompilation Compile(string text)
        => ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Legacy, IsLibrary: false));

    private static void Walk(
        IReadOnlyList<ScriptStatement> statements,
        Dictionary<string, AstNode> vars,
        List<(OutputStatement, IReadOnlyList<string>)> outputs,
        IReadOnlyList<string> substances)
    {
        foreach (var statement in statements)
        {
            switch (statement)
            {
                case VarStatement v:
                    vars[v.Name] = v.Expr;
                    break;
                case OutputStatement o:
                    if (o.Applies is not null)
                    {
                        throw new InvalidOperationException($"Вихід {o.Code} уже має речення when.");
                    }

                    outputs.Add((o, substances));
                    break;
                case IfStatement i:
                    Walk(i.Then.Statements, vars, outputs, substances);
                    if (i.Else is { } otherwise)
                    {
                        Walk(otherwise.Statements, vars, outputs, substances);
                    }

                    break;
                case ForeachSubstanceStatement f:
                    Walk(f.Body.Statements, vars, outputs, f.Codes);
                    break;
                default:
                    break;
            }
        }
    }

    private sealed record Lookup(string Map, bool BySubstance);

    private sealed record LookupSet(List<Lookup> Found, bool Opaque);

    /// <summary>
    /// Мапи, які вираз індексує категорією; <c>Opaque</c> — є індексація категорією незнайомої форми (тоді речення не
    /// пишеться: краще без оголошення, ніж хибне).
    /// </summary>
    private static LookupSet Lookups(AstNode expression, Dictionary<string, AstNode> vars)
    {
        var set = new LookupSet([], false);
        var opaque = false;
        Collect(expression, vars, new HashSet<string>(StringComparer.Ordinal), set.Found, ref opaque);
        return set with { Found = [.. set.Found.Distinct()], Opaque = opaque };
    }

    private static void Collect(
        AstNode node, Dictionary<string, AstNode> vars, HashSet<string> visiting, List<Lookup> found, ref bool opaque)
    {
        switch (node)
        {
            case FunctionNode { Name: "$lookup" } f when f.Arguments.Count >= 2 && f.Arguments[0] is LiteralNode { Value: string map }:
                if (IsCategory(f.Arguments[1]))
                {
                    if (f.Arguments.Count == 2)
                    {
                        found.Add(new Lookup(map, false));
                    }
                    else if (f.Arguments.Count == 3 && f.Arguments[2] is SymbolReferenceNode { Kind: SymbolKind.Formula } s
                             && s.Name.EndsWith(".code", StringComparison.Ordinal))
                    {
                        found.Add(new Lookup(map, true));
                    }
                    else
                    {
                        opaque = true;
                    }
                }
                else if (f.Arguments.Skip(2).Any(IsCategory))
                {
                    opaque = true;
                }

                foreach (var argument in f.Arguments.Skip(1))
                {
                    Collect(argument, vars, visiting, found, ref opaque);
                }

                break;
            case FunctionNode f:
                foreach (var argument in f.Arguments)
                {
                    Collect(argument, vars, visiting, found, ref opaque);
                }

                break;
            case BinaryNode b:
                Collect(b.Left, vars, visiting, found, ref opaque);
                Collect(b.Right, vars, visiting, found, ref opaque);
                break;
            case UnaryNode u:
                Collect(u.Operand, vars, visiting, found, ref opaque);
                break;
            case ConditionalNode c:
                Collect(c.Condition, vars, visiting, found, ref opaque);
                Collect(c.WhenTrue, vars, visiting, found, ref opaque);
                Collect(c.WhenFalse, vars, visiting, found, ref opaque);
                break;
            case SymbolReferenceNode { Kind: SymbolKind.Formula } symbol
                when symbol.Name != CategoryVariable && vars.TryGetValue(symbol.Name, out var body) && visiting.Add(symbol.Name):
                Collect(body, vars, visiting, found, ref opaque);
                visiting.Remove(symbol.Name);
                break;
            default:
                break;
        }
    }

    private static bool IsCategory(AstNode node)
        => node is SymbolReferenceNode { Kind: SymbolKind.Formula, Name: CategoryVariable };

    private static OutputApplicability Analyse(
        CompiledScript script,
        OutputStatement statement,
        IReadOnlyList<string> substances,
        LookupSet lookups,
        SortedSet<string> universe)
    {
        var maps = lookups.Found.Select(l => l.Map).Distinct(StringComparer.Ordinal).ToList();
        if (lookups.Opaque || lookups.Found.Count == 0
            || lookups.Found.Any(l => !script.Constants.TryGetValue(l.Map, out var c) || c.Map is null))
        {
            return new OutputApplicability(statement.Code, statement.Line, maps, null, []);
        }

        var excluded = new List<(string, string)>();
        var applicable = new SortedDictionary<string, SortedSet<string>?>(StringComparer.Ordinal);
        var perSubstance = lookups.Found.Any(l => l.BySubstance);
        foreach (var category in universe)
        {
            var missing = lookups.Found.FirstOrDefault(l => !script.Constants[l.Map].Map!.ContainsKey(category));
            if (missing is not null)
            {
                excluded.Add((category, missing.Map));
                continue;
            }

            if (!perSubstance)
            {
                applicable[category] = null;
                continue;
            }

            var codes = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var code in substances)
            {
                var gap = lookups.Found.FirstOrDefault(l => l.BySubstance
                    && script.Constants[l.Map].Map![category].Map?.ContainsKey(code) != true);
                if (gap is null)
                {
                    codes.Add(code);
                }
                else
                {
                    excluded.Add((category + "/" + code, gap.Map));
                }
            }

            if (codes.Count > 0)
            {
                applicable[category] = codes;
            }
        }

        if (excluded.Count == 0)
        {
            return new OutputApplicability(statement.Code, statement.Line, maps, null, []);
        }

        return new OutputApplicability(
            statement.Code, statement.Line, maps, Clause(applicable, statement.SubstanceVar, substances), excluded);
    }

    private static string Clause(
        SortedDictionary<string, SortedSet<string>?> applicable, string? substanceVar, IReadOnlyList<string> substances)
    {
        if (applicable.Count == 0)
        {
            return "false";
        }

        // Категорії з однаковим набором речовин — однією групою, у порядку першої категорії групи.
        var groups = applicable
            .GroupBy(p => p.Value is null ? string.Empty : string.Join('\u0001', p.Value), StringComparer.Ordinal)
            .Select(g => (Categories: g.Select(p => p.Key).ToList(), Codes: g.First().Value))
            .ToList();
        var parts = new List<string>();
        foreach (var (categories, codes) in groups)
        {
            var categoryTest = CategoryVariable + " in (" + string.Join(", ", categories.Select(Quote)) + ")";
            if (codes is null || substanceVar is null || codes.Count == substances.Distinct(StringComparer.Ordinal).Count())
            {
                parts.Add(categoryTest);
            }
            else
            {
                parts.Add("(" + categoryTest + " && " + substanceVar + ".code in (" + string.Join(", ", codes.Select(Quote)) + "))");
            }
        }

        return parts.Count == 1 ? Unwrap(parts[0]) : string.Join(" || ", parts);
    }

    private static string Unwrap(string part)
        => part.StartsWith('(') && part.EndsWith(')') ? part[1..^1] : part;

    private static string Quote(string value)
        => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string Insert(string line, OutputStatement statement, string clause)
    {
        var match = OutputHead().Match(line);
        if (!match.Success || !string.Equals(match.Groups["code"].Value, statement.Code, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"Рядок {statement.Line}: не знайдено голову оператора output {statement.Code}."));
        }

        var at = match.Index + match.Length;
        return new StringBuilder(line).Insert(at, " when (" + clause + ")").ToString();
    }

    /// <summary>Кінець речення: закривна дужка, парна до <paramref name="open"/>, поза рядковими літералами.</summary>
    private static int ClauseEnd(string line, int open)
    {
        var depth = 0;
        var quoted = false;
        for (var i = open; i < line.Length; i++)
        {
            var ch = line[i];
            if (quoted)
            {
                if (ch == '\\')
                {
                    i++;
                }
                else if (ch == '"')
                {
                    quoted = false;
                }

                continue;
            }

            switch (ch)
            {
                case '"':
                    quoted = true;
                    break;
                case '(':
                    depth++;
                    break;
                case ')':
                    depth--;
                    if (depth == 0)
                    {
                        return i;
                    }

                    break;
                default:
                    break;
            }
        }

        throw new InvalidOperationException("Незакрите речення when.");
    }

    [GeneratedRegex(@"\boutput\s+(?<code>[A-Za-z_][A-Za-z0-9_]*)(\s+per\s+[A-Za-z_][A-Za-z0-9_]*)?\s*:\s*[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex OutputHead();
}
