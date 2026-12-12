// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/SourceQuerySplit.cs
using Ecr.Application.Integration;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>Висновок аналізатора: чи можна читати власний запит потоку помісячно.</summary>
/// <param name="IsSplittable">Запит ділиться на місяці без втрат.</param>
/// <param name="Reason">Чому ні (коротко, англійською — іде в стан потоку); <c>null</c> — ділиться.</param>
public sealed record QuerySplitVerdict(bool IsSplittable, string? Reason)
{
    /// <summary>Ділиться.</summary>
    public static QuerySplitVerdict Yes { get; } = new(true, null);

    /// <summary>Не ділиться.</summary>
    /// <param name="reason">Причина.</param>
    public static QuerySplitVerdict No(string reason) => new(false, reason);
}

/// <summary>
/// ✎ integ-pi-sync-own-query (план «вікно проєкту» §4 п. 3): консервативний аналізатор власного запиту потоку — чи можна
/// читати його ПОМІСЯЧНО так, щоб місячні читання разом дали рівно ті самі рядки, що одне читання всього інтервалу.
/// </summary>
/// <remarks>
/// <para>
/// Ділимий — лише запит, де це видно з тексту: один або кілька <c>SELECT … FROM &lt;одна таблиця&gt; WHERE …</c>, зʼєднаних
/// <c>UNION [ALL]</c>; у КОЖНІЙ гілці серед умов верхнього рівня (через <c>AND</c>) рівно одна пара
/// <c>&lt;колонка&gt; &gt;= @PeriodStart</c> і <c>&lt;колонка&gt; &lt; @PeriodEnd</c> (у будь-якому порядку й запису:
/// <c>@PeriodStart &lt;= колонка</c>, <c>@PeriodEnd &gt; колонка</c>) на колонці, яку гілка віддає як колонку діапазону потоку
/// (сама колонка або <c>колонка AS діапазон</c>); межі більше ніде не вживаються. Тоді кожен рядок джерела потрапляє рівно в
/// один місяць, і час рядка в результаті лежить у межах свого місяця (на це спирається помісячний синк).
/// </para>
/// <para>
/// ⛔ Сумнів — «не ділиться»: підзапит, <c>JOIN</c>, <c>TOP</c>/<c>DISTINCT</c>, групування й агрегати, віконні функції,
/// <c>OR</c> на верхньому рівні умов, <c>CASE</c>/<c>BETWEEN</c> в умовах, інша колонка чи інший оператор меж. Неділимий запит
/// читається цілими інтервалами проєктів, як раніше, — це завжди правильно, лише важче для джерела.
/// </para>
/// <para>⛔ Жодного імені потоку чи колонки в коді: колонка діапазону — з конфігурації потоку.</para>
/// </remarks>
public static class SourceQuerySplit
{
    private const string PeriodStart = "PeriodStart";

    private const string PeriodEnd = "PeriodEnd";

    /// <summary>Слова, з якими запит не ділиться (поза літералами, іменами в дужках і коментарями).</summary>
    private static readonly HashSet<string> Blocking = new(StringComparer.OrdinalIgnoreCase)
    {
        "TOP", "DISTINCT", "GROUP", "HAVING", "OVER", "OFFSET", "FETCH", "LIMIT", "EXCEPT", "INTERSECT", "MINUS", "JOIN", "APPLY",
        "PIVOT", "UNPIVOT", "WITH",
    };

    /// <summary>Агрегатні й віконні функції (слово перед дужкою).</summary>
    private static readonly HashSet<string> Aggregates = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "COUNT_BIG", "SUM", "MIN", "MAX", "AVG", "STDEV", "STDEVP", "VAR", "VARP", "STRING_AGG", "ROW_NUMBER", "RANK",
        "DENSE_RANK", "NTILE", "LAG", "LEAD", "FIRST_VALUE", "LAST_VALUE", "FIRST", "LAST", "MEDIAN", "TOTAL",
    };

    /// <summary>Слова, з якими умови гілки не розбираються надійно.</summary>
    private static readonly HashSet<string> BlockingInWhere = new(StringComparer.OrdinalIgnoreCase) { "CASE", "BETWEEN" };

    private enum Kind
    {
        Word,
        Quoted,
        Literal,
        Parameter,
        Number,
        Symbol,
    }

    private readonly record struct Token(Kind Kind, string Text, int Depth)
    {
        public bool IsWord(string word) => Kind == Kind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);

        public bool IsSymbol(string symbol) => Kind == Kind.Symbol && string.Equals(Text, symbol, StringComparison.Ordinal);

        public bool IsName => Kind is Kind.Word or Kind.Quoted;

        public bool IsParameter(string name) => Kind == Kind.Parameter && string.Equals(Text, name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Чи ділиться власний запит потоку на місяці за колонкою діапазону.</summary>
    /// <param name="query">Текст запиту.</param>
    /// <param name="rangeColumn">Колонка діапазону потоку (імʼя колонки РЕЗУЛЬТАТУ запиту).</param>
    public static QuerySplitVerdict Analyze(string? query, string? rangeColumn)
    {
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(rangeColumn))
        {
            return QuerySplitVerdict.No("no query text or range column");
        }

        if (!SqlTextScanner.IsSelectOnly(query))
        {
            return QuerySplitVerdict.No("not a single SELECT statement");
        }

        var tokens = Tokenize(query);
        while (tokens.Count > 0 && tokens[^1].IsSymbol(";"))
        {
            tokens.RemoveAt(tokens.Count - 1);
        }

        if (tokens.Count == 0 || tokens.Any(t => t.Depth < 0))
        {
            return QuerySplitVerdict.No("unbalanced parentheses");
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind != Kind.Word)
            {
                continue;
            }

            if (Blocking.Contains(token.Text))
            {
                return QuerySplitVerdict.No("uses " + token.Text.ToUpperInvariant());
            }

            if (Aggregates.Contains(token.Text) && i + 1 < tokens.Count && tokens[i + 1].IsSymbol("("))
            {
                return QuerySplitVerdict.No("uses the aggregate or window function " + token.Text.ToUpperInvariant());
            }

            if (token.IsWord("SELECT") && token.Depth > 0)
            {
                return QuerySplitVerdict.No("has a subquery");
            }
        }

        var branches = Branches(tokens);
        if (branches is null)
        {
            return QuerySplitVerdict.No("UNION branches are not plain SELECT statements");
        }

        for (var b = 0; b < branches.Count; b++)
        {
            if (Branch(branches[b], rangeColumn.Trim(), last: b == branches.Count - 1) is { } reason)
            {
                return QuerySplitVerdict.No(branches.Count == 1 ? reason : string.Concat("UNION branch ", (b + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), ": ", reason));
            }
        }

        return QuerySplitVerdict.Yes;
    }

    /// <summary>Гілки <c>UNION [ALL]</c> верхнього рівня; <c>null</c> — форма не «SELECT … UNION [ALL] SELECT …».</summary>
    private static List<List<Token>>? Branches(List<Token> tokens)
    {
        var branches = new List<List<Token>> { new() };
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Depth == 0 && token.IsWord("UNION"))
            {
                if (i + 1 < tokens.Count && tokens[i + 1].IsWord("ALL"))
                {
                    i++;
                }

                branches.Add([]);
                continue;
            }

            branches[^1].Add(token);
        }

        return branches.All(b => b.Count > 0 && b[0].IsWord("SELECT") && b.Count(t => t.IsWord("SELECT")) == 1) ? branches : null;
    }

    /// <summary>Перевіряє одну гілку; <c>null</c> — гілка ділима, інакше причина.</summary>
    private static string? Branch(List<Token> branch, string rangeColumn, bool last)
    {
        var from = IndexOfTopWord(branch, "FROM", 1);
        if (from < 0 || IndexOfTopWord(branch, "FROM", from + 1) >= 0)
        {
            return "no single FROM";
        }

        var where = IndexOfTopWord(branch, "WHERE", from + 1);
        if (where < 0 || IndexOfTopWord(branch, "WHERE", where + 1) >= 0)
        {
            return "no WHERE with the period bounds";
        }

        var order = IndexOfTopWord(branch, "ORDER", where + 1);
        if (order >= 0 && !last)
        {
            return "ORDER BY inside a UNION branch";
        }

        if (!IsSingleTable(branch[(from + 1)..where]))
        {
            return "FROM is not a single table or view";
        }

        var (source, selectReason) = SourceColumn(branch[1..from], rangeColumn);
        if (source is null)
        {
            return selectReason;
        }

        var conditions = branch[(where + 1)..(order >= 0 ? order : branch.Count)];
        if (conditions.Count == 0)
        {
            return "no WHERE with the period bounds";
        }

        if (conditions.FirstOrDefault(t => t.Kind == Kind.Word && BlockingInWhere.Contains(t.Text)) is { Text: not null } blocking)
        {
            return "uses " + blocking.Text.ToUpperInvariant() + " in WHERE";
        }

        if (order >= 0 && branch.Skip(order).Any(t => t.Kind == Kind.Parameter))
        {
            return "a parameter in ORDER BY";
        }

        int lower = 0, upper = 0;
        foreach (var conjunct in Conjuncts(conditions))
        {
            if (IsBound(conjunct, source, PeriodStart, ">=", "<="))
            {
                lower++;
            }
            else if (IsBound(conjunct, source, PeriodEnd, "<", ">"))
            {
                upper++;
            }
        }

        if (lower != 1 || upper != 1)
        {
            return string.Concat("no single top-level condition \"", source, " >= @PeriodStart AND ", source, " < @PeriodEnd\"");
        }

        return branch.Count(t => t.IsParameter(PeriodStart)) == 1 && branch.Count(t => t.IsParameter(PeriodEnd)) == 1
            ? null
            : "@PeriodStart or @PeriodEnd is used more than once";
    }

    /// <summary><c>FROM</c> — одна таблиця чи вʼюха: імʼя з частин через крапку і, можливо, псевдонім.</summary>
    private static bool IsSingleTable(List<Token> tokens)
    {
        var i = 0;
        if (i >= tokens.Count || !tokens[i].IsName)
        {
            return false;
        }

        i++;
        while (i + 1 < tokens.Count && tokens[i].IsSymbol(".") && tokens[i + 1].IsName)
        {
            i += 2;
        }

        if (i < tokens.Count && tokens[i].IsWord("AS"))
        {
            i++;
            if (i >= tokens.Count)
            {
                return false;
            }
        }

        if (i < tokens.Count && tokens[i].IsName)
        {
            i++;
        }

        return i == tokens.Count;
    }

    /// <summary>
    /// Колонка джерела, яку гілка віддає як колонку діапазону потоку: <c>діапазон</c>, <c>t.діапазон</c>, <c>колонка AS діапазон</c>
    /// або <c>*</c> (тоді — сама колонка діапазону). Вираз під цим іменем чи два таких елементи — <c>null</c> з причиною.
    /// </summary>
    private static (string? Column, string? Reason) SourceColumn(List<Token> select, string rangeColumn)
    {
        string? source = null;
        var star = false;
        foreach (var item in SplitTop(select, t => t.IsSymbol(",")))
        {
            if (item.Count == 0)
            {
                return (null, "empty select list item");
            }

            if (item[^1].IsSymbol("*") && (item.Count == 1 || (item.Count == 3 && item[0].IsName && item[1].IsSymbol("."))))
            {
                star = true;
                continue;
            }

            // Проста колонка: [t.]колонка [[AS] псевдонім].
            var i = 0;
            string? column = null;
            if (item[i].IsName)
            {
                column = item[i].Text;
                i++;
                if (i + 1 < item.Count && item[i].IsSymbol(".") && item[i + 1].IsName)
                {
                    column = item[i + 1].Text;
                    i += 2;
                }
            }

            string? name = column;
            if (column is not null && i < item.Count)
            {
                if (item[i].IsWord("AS"))
                {
                    i++;
                }

                if (i == item.Count - 1 && item[i].IsName)
                {
                    name = item[i].Text;
                    i++;
                }
            }

            var plain = column is not null && i == item.Count;
            if (plain)
            {
                if (Same(name!, rangeColumn))
                {
                    if (source is not null)
                    {
                        return (null, "the range column is returned twice");
                    }

                    source = column;
                }

                continue;
            }

            // Вираз: псевдонім останнім словом («вираз AS діапазон», «вираз діапазон») або першим («діапазон = вираз»).
            if ((item[^1].IsName && Same(item[^1].Text, rangeColumn))
                || (item.Count > 1 && item[0].IsName && Same(item[0].Text, rangeColumn) && item[1].IsSymbol("=")))
            {
                return (null, "the range column is an expression");
            }
        }

        if (source is not null && star)
        {
            return (null, "the range column is returned twice");
        }

        return source is not null || star ? (source ?? rangeColumn, null) : (null, "the range column is not in the select list");
    }

    /// <summary>
    /// Умови верхнього рівня через <c>AND</c>; група в дужках без <c>OR</c> розгортається. Умова з <c>OR</c> на верхньому рівні
    /// лишається одним цілим (межа всередині неї не рахується).
    /// </summary>
    private static IEnumerable<List<Token>> Conjuncts(List<Token> tokens)
    {
        while (tokens.Count >= 2 && tokens[0].IsSymbol("(") && tokens[^1].IsSymbol(")") && Wraps(tokens))
        {
            tokens = tokens[1..^1];
        }

        if (tokens.Count == 0)
        {
            yield break;
        }

        var depth = tokens.Min(t => t.Depth);
        if (tokens.Any(t => t.Depth == depth && t.IsWord("OR")))
        {
            yield return tokens;
            yield break;
        }

        var parts = SplitTop(tokens, t => t.IsWord("AND"), depth);
        if (parts.Count == 1)
        {
            yield return parts[0];
            yield break;
        }

        foreach (var part in parts)
        {
            foreach (var inner in Conjuncts(part))
            {
                yield return inner;
            }
        }
    }

    /// <summary>Чи перша дужка закривається останньою (уся умова — одна група).</summary>
    private static bool Wraps(List<Token> tokens)
    {
        var outer = tokens[0].Depth;
        for (var i = 1; i < tokens.Count - 1; i++)
        {
            if (tokens[i].Depth <= outer)
            {
                return false;
            }
        }

        return tokens[^1].Depth == outer;
    }

    /// <summary><c>[t.]колонка оп @межа</c> або <c>@межа зворотний_оп [t.]колонка</c>.</summary>
    private static bool IsBound(List<Token> conjunct, string column, string parameter, string op, string reversed)
    {
        bool Column(int start, int count)
            => (count == 1 && conjunct[start].IsName && Same(conjunct[start].Text, column))
               || (count == 3 && conjunct[start].IsName && conjunct[start + 1].IsSymbol(".") && conjunct[start + 2].IsName
                   && Same(conjunct[start + 2].Text, column));

        var n = conjunct.Count;
        if (n is not (3 or 5))
        {
            return false;
        }

        return (Column(0, n - 2) && conjunct[n - 2].IsSymbol(op) && conjunct[n - 1].IsParameter(parameter))
               || (conjunct[0].IsParameter(parameter) && conjunct[1].IsSymbol(reversed) && Column(2, n - 2));
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static int IndexOfTopWord(List<Token> tokens, string word, int start)
    {
        for (var i = start; i < tokens.Count; i++)
        {
            if (tokens[i].Depth == 0 && tokens[i].IsWord(word))
            {
                return i;
            }
        }

        return -1;
    }

    private static List<List<Token>> SplitTop(List<Token> tokens, Func<Token, bool> separator, int? depth = null)
    {
        var level = depth ?? (tokens.Count == 0 ? 0 : tokens.Min(t => t.Depth));
        var parts = new List<List<Token>> { new() };
        foreach (var token in tokens)
        {
            if (token.Depth == level && separator(token))
            {
                parts.Add([]);
            }
            else
            {
                parts[^1].Add(token);
            }
        }

        return parts;
    }

    /// <summary>
    /// Лексеми запиту з глибиною дужок (дужка — на зовнішній глибині); коментарі пропущено, літерали й імена в дужках/лапках —
    /// окремі лексеми (той самий розбір, що <see cref="SqlTextScanner"/>).
    /// </summary>
    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var depth = 0;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            var skip = SqlTextScanner.SkipQuoted(text, i);
            if (skip > i)
            {
                if (c == '\'')
                {
                    tokens.Add(new Token(Kind.Literal, text[i..skip], depth));
                }
                else if (c is '[' or '"')
                {
                    tokens.Add(new Token(Kind.Quoted, text[(i + 1)..Math.Max(i + 1, skip - 1)], depth));
                }

                i = skip;
                continue;
            }

            if (c == '@')
            {
                var end = i + 1;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_'))
                {
                    end++;
                }

                tokens.Add(new Token(Kind.Parameter, text[(i + 1)..end], depth));
                i = end;
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var end = i + 1;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '#' or '$'))
                {
                    end++;
                }

                tokens.Add(new Token(Kind.Word, text[i..end], depth));
                i = end;
                continue;
            }

            if (char.IsDigit(c))
            {
                var end = i + 1;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '.'))
                {
                    end++;
                }

                tokens.Add(new Token(Kind.Number, text[i..end], depth));
                i = end;
                continue;
            }

            if (c == '(')
            {
                tokens.Add(new Token(Kind.Symbol, "(", depth));
                depth++;
                i++;
                continue;
            }

            if (c == ')')
            {
                depth--;
                tokens.Add(new Token(Kind.Symbol, ")", depth));
                i++;
                continue;
            }

            if (i + 1 < text.Length && text.AsSpan(i, 2) is ">=" or "<=" or "<>" or "!=")
            {
                tokens.Add(new Token(Kind.Symbol, text.Substring(i, 2), depth));
                i += 2;
                continue;
            }

            tokens.Add(new Token(Kind.Symbol, c.ToString(), depth));
            i++;
        }

        return tokens;
    }
}
