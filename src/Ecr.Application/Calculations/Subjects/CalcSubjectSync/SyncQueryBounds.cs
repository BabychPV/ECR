// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/SyncQueryBounds.cs
using Ecr.Application.Integration;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ integ-pi-sync-own-query-months: чи можна власний запит потоку (<c>SourceQuery</c>) читати помісячно без втрат — тобто
/// кожна подія потрапляє рівно в один місячний шматок, як у типового запиту вʼюхи.
/// </summary>
/// <remarks>
/// <para>
/// Безпечна форма (консервативно; усе інше — «ні», і потік читається цілими інтервалами, як раніше): один <c>SELECT</c> або
/// кілька, зʼєднаних <c>UNION [ALL]</c>; у КОЖНОГО — <c>WHERE</c>, де серед умов верхнього рівня (через <c>AND</c>, без
/// <c>OR</c> на тому ж рівні) є рівно форми <c>[псевдонім.]&lt;колонка діапазону&gt; &gt;= @PeriodStart</c> і
/// <c>[псевдонім.]&lt;колонка діапазону&gt; &lt; @PeriodEnd</c>, а інших появ <c>@PeriodStart</c>/<c>@PeriodEnd</c> немає.
/// </para>
/// <para>
/// «Ні»: межа на іншій колонці часу (<c>EndTime &lt; @PeriodEnd</c>), <c>&lt;=</c>, <c>&gt;</c>, <c>BETWEEN</c>, обернена форма
/// (<c>@PeriodStart &lt;= StartTime</c>), відсутня межа в будь-якій гілці <c>UNION</c>, межа в дужках, після <c>NOT</c>, у
/// <c>ON</c> чи списку колонок; підзапит, <c>GROUP BY</c>/<c>HAVING</c>, <c>TOP</c>/<c>OFFSET</c>/<c>FETCH</c>/<c>LIMIT</c>,
/// віконні функції (<c>OVER</c>), <c>EXCEPT</c>/<c>INTERSECT</c> (результат шматка тоді не є частиною результату цілого);
/// невідомий параметр; колонка діапазону в результаті — вираз чи інша колонка під її іменем (<c>EndTime AS StartTime</c>).
/// </para>
/// <para>
/// Розбір — тим самим сканером, що й адаптер (<see cref="SqlTextScanner"/>): коментарі пропускаються, літерали непрозорі,
/// імена в <c>[…]</c>/<c>"…"</c> порівнюються без дужок і без регістру.
/// </para>
/// </remarks>
public static class SyncQueryBounds
{
    private const string PeriodStart = "PeriodStart";
    private const string PeriodEnd = "PeriodEnd";

    /// <summary>Параметри, які синк передає запиту (<see cref="CalcSubjectSyncHandler.QueryParameters"/>).</summary>
    private static readonly HashSet<string> KnownParameters = new(StringComparer.OrdinalIgnoreCase) { PeriodStart, PeriodEnd, "Modified" };

    /// <summary>Слова, з якими результат шматка не є частиною результату цілого інтервалу.</summary>
    private static readonly HashSet<string> Refused = new(StringComparer.OrdinalIgnoreCase)
    {
        "TOP", "LIMIT", "OFFSET", "FETCH", "OVER", "GROUP", "HAVING", "EXCEPT", "INTERSECT", "MINUS", "WITH", "BETWEEN",
    };

    /// <summary>
    /// ✎ integ-pi-sync-own-query: агрегатні функції. Без <c>GROUP BY</c> (його відсіює <see cref="Refused"/>) агрегат дає ОДИН рядок
    /// на читання: цілий інтервал — один рядок, помісячно — по рядку на місяць.
    /// </summary>
    private static readonly HashSet<string> Aggregates = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "COUNT_BIG", "SUM", "AVG", "MIN", "MAX", "STDEV", "STDEVP", "VAR", "VARP", "STRING_AGG", "CHECKSUM_AGG",
        "APPROX_COUNT_DISTINCT", "GROUPING",
    };

    /// <summary>Чи можна читати власний запит помісячно (див. зауваження до типу).</summary>
    /// <param name="query">Текст запиту.</param>
    /// <param name="rangeColumn">Колонка діапазону потоку (час події).</param>
    public static bool IsMonthSplittable(string? query, string? rangeColumn)
    {
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(rangeColumn) || !SqlTextScanner.IsSelectOnly(query))
        {
            return false;
        }

        var tokens = Tokenize(query);
        if (tokens.Count > 0 && tokens[^1].Is(";"))
        {
            tokens.RemoveAt(tokens.Count - 1);
        }

        var depth = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Kind == Kind.Word && Refused.Contains(t.Text))
            {
                return false;
            }

            if (t.Kind == Kind.Param && !KnownParameters.Contains(t.Text))
            {
                return false;
            }

            if (t.Kind == Kind.Word && Aggregates.Contains(t.Text) && i + 1 < tokens.Count && tokens[i + 1].Is("("))
            {
                return false; // агрегат без GROUP BY: один рядок на читання, а не на подію
            }

            if (t.Is("("))
            {
                depth++;
                if (i + 1 < tokens.Count && tokens[i + 1].IsWord("SELECT"))
                {
                    return false; // підзапит
                }
            }
            else if (t.Is(")") && --depth < 0)
            {
                return false;
            }
        }

        if (depth != 0)
        {
            return false;
        }

        var blocks = Blocks(tokens);
        return blocks.Count > 0 && blocks.All(b => IsSafeBlock(b, rangeColumn));
    }

    /// <summary>Гілки <c>UNION [ALL]</c> верхнього рівня.</summary>
    private static List<List<Token>> Blocks(List<Token> tokens)
    {
        var blocks = new List<List<Token>>();
        var current = new List<Token>();
        var depth = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            depth += t.Is("(") ? 1 : t.Is(")") ? -1 : 0;
            if (depth == 0 && t.IsWord("UNION"))
            {
                blocks.Add(current);
                current = [];
                if (i + 1 < tokens.Count && (tokens[i + 1].IsWord("ALL") || tokens[i + 1].IsWord("DISTINCT")))
                {
                    i++;
                }

                continue;
            }

            current.Add(t);
        }

        blocks.Add(current);
        return blocks;
    }

    /// <summary>Гілка: <c>SELECT … FROM … WHERE …[ORDER BY …]</c> з обома межами на колонці діапазону.</summary>
    private static bool IsSafeBlock(List<Token> block, string rangeColumn)
    {
        if (block.Count == 0 || !block[0].IsWord("SELECT"))
        {
            return false;
        }

        int from = -1, where = -1, order = block.Count;
        var depth = 0;
        for (var i = 0; i < block.Count; i++)
        {
            var t = block[i];
            depth += t.Is("(") ? 1 : t.Is(")") ? -1 : 0;
            if (depth != 0)
            {
                continue;
            }

            if (from < 0 && t.IsWord("FROM"))
            {
                from = i;
            }
            else if (from >= 0 && where < 0 && t.IsWord("WHERE"))
            {
                where = i;
            }
            else if (where >= 0 && t.IsWord("ORDER"))
            {
                order = i;
                break;
            }
        }

        if (from < 0 || where < 0 || !IsSafeSelectList(block[1..from], rangeColumn))
        {
            return false;
        }

        // Межі періоду — лише в умові WHERE (до ORDER BY): у списку колонок, ON чи ORDER BY — «ні».
        for (var i = 0; i < block.Count; i++)
        {
            if ((i <= where || i >= order) && IsPeriodParameter(block[i]))
            {
                return false;
            }
        }

        var clause = block[(where + 1)..order];

        // ✎ integ-pi-sync-own-query: CASE в умові — «ні»: його AND не розділяє умови верхнього рівня, і межа всередині
        // «CASE WHEN … StartTime >= @PeriodStart … THEN 0 ELSE 1 END = 1» виглядала б як умова запиту, не будучи нею.
        if (clause.Any(t => t.IsWord("CASE")))
        {
            return false;
        }
        var conjuncts = new List<List<Token>>();
        var conjunct = new List<Token>();
        depth = 0;
        foreach (var t in clause)
        {
            depth += t.Is("(") ? 1 : t.Is(")") ? -1 : 0;
            if (depth == 0 && t.IsWord("OR"))
            {
                return false;
            }

            if (depth == 0 && t.IsWord("AND"))
            {
                conjuncts.Add(conjunct);
                conjunct = [];
                continue;
            }

            conjunct.Add(t);
        }

        conjuncts.Add(conjunct);

        int starts = 0, ends = 0;
        foreach (var c in conjuncts)
        {
            if (!c.Any(IsPeriodParameter))
            {
                continue;
            }

            // Рівно «ланцюжок-імені оператор параметр»: інакше (дужки, NOT, вираз, обернена форма) — «ні».
            if (c.Count < 3 || c[^1].Kind != Kind.Param || !IsColumn(c[..^2], rangeColumn))
            {
                return false;
            }

            var op = c[^2];
            if (string.Equals(c[^1].Text, PeriodStart, StringComparison.OrdinalIgnoreCase) && op.Is(">="))
            {
                starts++;
            }
            else if (string.Equals(c[^1].Text, PeriodEnd, StringComparison.OrdinalIgnoreCase) && op.Is("<"))
            {
                ends++;
            }
            else
            {
                return false;
            }
        }

        return starts > 0 && ends > 0;
    }

    /// <summary>Колонка діапазону в результаті гілки — саме ця колонка джерела, не вираз і не інша колонка під її іменем.</summary>
    private static bool IsSafeSelectList(List<Token> list, string rangeColumn)
    {
        if (list.Count > 0 && (list[0].IsWord("DISTINCT") || list[0].IsWord("ALL")))
        {
            list = list[1..];
        }

        var items = new List<List<Token>>();
        var item = new List<Token>();
        var depth = 0;
        foreach (var t in list)
        {
            depth += t.Is("(") ? 1 : t.Is(")") ? -1 : 0;
            if (depth == 0 && t.Is(","))
            {
                items.Add(item);
                item = [];
                continue;
            }

            item.Add(t);
        }

        items.Add(item);
        foreach (var i in items)
        {
            List<Token> expression;
            Token? alias;
            if (i.Count >= 3 && i[0].IsName && i[1].Is("="))
            {
                // ✎ integ-pi-sync-own-query: форма T-SQL «псевдонім = вираз» (StartTime = EndTime) — той самий псевдонім.
                (expression, alias) = (i[2..], i[0]);
            }
            else if (i.Count >= 3 && i[^2].IsWord("AS") && i[^1].IsName)
            {
                (expression, alias) = (i[..^2], i[^1]);
            }
            else if (i.Count >= 2 && i[^1].IsName && !i[^2].Is("."))
            {
                (expression, alias) = (i[..^1], i[^1]);
            }
            else
            {
                (expression, alias) = (i, null);
            }

            var named = alias is { } a ? a.Matches(rangeColumn) : IsColumn(expression, rangeColumn);
            if (named && !IsColumn(expression, rangeColumn))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary><c>[a.][b.]колонка</c>, остання частина — <paramref name="column"/>.</summary>
    private static bool IsColumn(List<Token> chain, string column)
    {
        if (chain.Count == 0 || chain.Count % 2 == 0)
        {
            return false;
        }

        for (var i = 0; i < chain.Count; i++)
        {
            if (i % 2 == 0 ? !chain[i].IsName : !chain[i].Is("."))
            {
                return false;
            }
        }

        return chain[^1].Matches(column);
    }

    private static bool IsPeriodParameter(Token t)
        => t.Kind == Kind.Param
           && (string.Equals(t.Text, PeriodStart, StringComparison.OrdinalIgnoreCase)
               || string.Equals(t.Text, PeriodEnd, StringComparison.OrdinalIgnoreCase));

    /// <summary>Лексеми поза коментарями: слова, імена в дужках/лапках, параметри, літерали (непрозорі), символи.</summary>
    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            var skip = SqlTextScanner.SkipQuoted(text, i);
            if (skip > i)
            {
                if (c == '\'')
                {
                    tokens.Add(new Token(Kind.Literal, text[i..skip]));
                }
                else if (c is '[' or '"')
                {
                    var close = c == '[' ? "]" : "\"";
                    tokens.Add(new Token(Kind.Quoted, text[(i + 1)..(skip - 1)].Replace(close + close, close, StringComparison.Ordinal)));
                }

                i = skip; // коментар — як пробіл
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '@' || char.IsLetterOrDigit(c) || c is '_' or '#' or '$')
            {
                var end = i + 1;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '#' or '$' or '@'))
                {
                    end++;
                }

                tokens.Add(c == '@' ? new Token(Kind.Param, text[(i + 1)..end]) : new Token(Kind.Word, text[i..end]));
                i = end;
                continue;
            }

            var two = i + 1 < text.Length ? text.Substring(i, 2) : string.Empty;
            if (two is ">=" or "<=" or "<>" or "!=" or "!<" or "!>")
            {
                tokens.Add(new Token(Kind.Symbol, two));
                i += 2;
                continue;
            }

            tokens.Add(new Token(Kind.Symbol, c.ToString()));
            i++;
        }

        return tokens;
    }

    private enum Kind
    {
        Word,
        Quoted,
        Param,
        Literal,
        Symbol,
    }

    private readonly record struct Token(Kind Kind, string Text)
    {
        /// <summary>Ім'я (слово чи ім'я в дужках/лапках).</summary>
        public bool IsName => Kind is Kind.Word or Kind.Quoted;

        public bool Is(string symbol) => Kind == Kind.Symbol && string.Equals(Text, symbol, StringComparison.Ordinal);

        public bool IsWord(string word) => Kind == Kind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);

        public bool Matches(string column) => IsName && string.Equals(Text, column.Trim().TrimStart('[').TrimEnd(']'), StringComparison.OrdinalIgnoreCase);
    }
}
