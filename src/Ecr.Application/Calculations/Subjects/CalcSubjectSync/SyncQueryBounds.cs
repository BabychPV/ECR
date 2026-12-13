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
        return blocks.Count > 0 && blocks.All(b => IsSafeBlock(b, rangeColumn)) && SamePosition(blocks, rangeColumn);
    }

    /// <summary>
    /// ✎ integ-pi-sync-live-load: гілки <c>UNION ALL</c> безпечного запиту (<see cref="IsMonthSplittable"/>) — щоб читати їх ПО ОДНІЙ
    /// (AF виконує гілки одного запиту паралельними запитами до своєї бази; live b67 — 4 одночасні важкі запити на PIFD).
    /// Текст гілки — підрядок оригіналу без <c>ORDER BY</c> і <c>;</c>; результати гілок разом (у тому ж порядку, з іменами колонок
    /// першої) — рівно результат цілого запиту: семантика <c>UNION ALL</c> позиційна, а порядок рядків синк не використовує.
    /// </summary>
    /// <returns>Гілки; <c>null</c> — запит не безпечний, одна гілка, або хоч одне зʼєднання — <c>UNION</c> без <c>ALL</c>
    /// (зняття дублікатів між гілками конкатенація не повторює).</returns>
    /// <param name="query">Текст запиту.</param>
    /// <param name="rangeColumn">Колонка діапазону потоку.</param>
    public static IReadOnlyList<string>? UnionAllBranches(string? query, string? rangeColumn)
    {
        if (!IsMonthSplittable(query, rangeColumn))
        {
            return null;
        }

        var tokens = Tokenize(query!);
        if (tokens.Count > 0 && tokens[^1].Is(";"))
        {
            tokens.RemoveAt(tokens.Count - 1);
        }

        var spans = new List<(int From, int To)>();
        var start = 0;
        var depth = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            depth += tokens[i].Is("(") ? 1 : tokens[i].Is(")") ? -1 : 0;
            if (depth != 0 || !tokens[i].IsWord("UNION"))
            {
                continue;
            }

            if (i + 1 >= tokens.Count || !tokens[i + 1].IsWord("ALL"))
            {
                return null;
            }

            spans.Add((start, i));
            start = i + 2;
            i++;
        }

        spans.Add((start, tokens.Count));
        if (spans.Count < 2)
        {
            return null;
        }

        var branches = new List<string>(spans.Count);
        foreach (var (from, to) in spans)
        {
            var end = to;
            depth = 0;
            for (var i = from; i < to; i++)
            {
                depth += tokens[i].Is("(") ? 1 : tokens[i].Is(")") ? -1 : 0;
                if (depth == 0 && tokens[i].IsWord("ORDER"))
                {
                    end = i;
                    break;
                }
            }

            branches.Add(query![tokens[from].Start..tokens[end - 1].End]);
        }

        return branches;
    }

    /// <summary>
    /// ✎ integ-pi-sync-live-load (огляд #1149 MED): у результаті <c>UNION</c> колонка діапазону — за ПОЗИЦІЄЮ першої гілки; у кожній
    /// іншій гілці на цій позиції має стояти саме колонка діапазону (інакше під її іменем прийде інша колонка, а фільтр — за
    /// колонкою діапазону). <c>*</c> у запиті з кількома гілками позицію не дає — «ні».
    /// </summary>
    private static bool SamePosition(List<List<Token>> blocks, string rangeColumn)
    {
        if (blocks.Count < 2)
        {
            return true;
        }

        var lists = blocks.Select(SelectItems).ToList();
        if (lists.Any(l => l.Any(i => i.Count > 0 && i[^1].Is("*"))) || lists.Any(l => l.Count != lists[0].Count))
        {
            return false;
        }

        var position = lists[0].FindIndex(i => Named(i, rangeColumn));
        return position >= 0 && lists.All(l => IsColumn(Expression(l[position]), rangeColumn));
    }

    /// <summary>Елементи списку колонок гілки (між <c>SELECT [DISTINCT|ALL]</c> і <c>FROM</c> верхнього рівня).</summary>
    private static List<List<Token>> SelectItems(List<Token> block)
    {
        var depth = 0;
        var from = block.Count;
        for (var i = 0; i < block.Count; i++)
        {
            depth += block[i].Is("(") ? 1 : block[i].Is(")") ? -1 : 0;
            if (depth == 0 && block[i].IsWord("FROM"))
            {
                from = i;
                break;
            }
        }

        var list = block[1..from];
        if (list.Count > 0 && (list[0].IsWord("DISTINCT") || list[0].IsWord("ALL")))
        {
            list = list[1..];
        }

        var items = new List<List<Token>>();
        var item = new List<Token>();
        depth = 0;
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
        return items;
    }

    /// <summary>Вираз елемента списку без псевдоніма.</summary>
    private static List<Token> Expression(List<Token> item)
        => IsEqualsAlias(item) ? item[2..]
            : item.Count >= 3 && item[^2].IsWord("AS") && item[^1].IsName ? item[..^2]
            : item.Count >= 2 && item[^1].IsName && !item[^2].Is(".") ? item[..^1]
            : item;

    /// <summary>Форма T-SQL «псевдонім = вираз» елемента списку колонок.</summary>
    private static bool IsEqualsAlias(List<Token> item) => item.Count >= 3 && item[0].IsName && item[1].Is("=");

    /// <summary>Чи має елемент результату ім'я колонки діапазону (псевдонім або сама колонка).</summary>
    private static bool Named(List<Token> item, string rangeColumn)
    {
        if (IsEqualsAlias(item))
        {
            return item[0].Matches(rangeColumn);
        }

        var expression = Expression(item);
        return expression.Count < item.Count ? item[^1].Matches(rangeColumn) : IsColumn(item, rangeColumn);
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
            // ✎ integ-pi-sync-live-load (огляд #1149 MED): CASE … END — вкладений рівень, як дужки: AND/OR усередині не верхні.
            depth += t.Is("(") || t.IsWord("CASE") ? 1 : t.Is(")") || t.IsWord("END") ? -1 : 0;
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
        var qualifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

            qualifiers.Add(Qualifier(c[..^2]));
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

        if (starts == 0 || ends == 0)
        {
            return false;
        }

        // ✎ integ-pi-sync-live-load (огляд #1149 MED): кілька джерел у FROM (JOIN, кома) — межі й колонка діапазону результату з
        // ОДНОГО джерела: «SELECT a.StartTime … WHERE b.StartTime» — фільтр не за тією колонкою, що в результаті.
        var sources = block[(from + 1)..where];
        depth = 0;
        var joined = false;
        foreach (var t in sources)
        {
            depth += t.Is("(") ? 1 : t.Is(")") ? -1 : 0;
            joined |= depth == 0 && (t.IsWord("JOIN") || t.Is(","));
        }

        if (!joined)
        {
            return true;
        }

        var item = SelectItems(block).Find(i => Named(i, rangeColumn));
        return item is not null && qualifiers.Count == 1 && qualifiers.First().Length > 0
               && string.Equals(Qualifier(Expression(item)), qualifiers.First(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Кваліфікатор ланцюжка <c>[a.][b.]колонка</c> (без колонки, без дужок, через крапку); порожній — без нього.</summary>
    private static string Qualifier(List<Token> chain)
        => string.Join('.', chain.SkipLast(1).Where(t => t.IsName).Select(t => t.Text));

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
            // ✎ integ-pi-sync-live-load (огляд #1149 MED): «=» верхнього рівня поза формою «псевдонім = вираз» (її розбирає гілка
            // нижче, integ-pi-sync-own-query) — ім'я не там, де його шукає розбір, тож «ні».
            var level = 0;
            for (var k = IsEqualsAlias(i) ? 2 : 0; k < i.Count; k++)
            {
                var t = i[k];
                level += t.Is("(") || t.IsWord("CASE") ? 1 : t.Is(")") || t.IsWord("END") ? -1 : 0;
                if (level == 0 && t.Is("="))
                {
                    return false;
                }
            }

            List<Token> expression;
            Token? alias;
            if (IsEqualsAlias(i))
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
                    tokens.Add(new Token(Kind.Literal, text[i..skip], i, skip));
                }
                else if (c is '[' or '"')
                {
                    var close = c == '[' ? "]" : "\"";
                    tokens.Add(new Token(Kind.Quoted, text[(i + 1)..(skip - 1)].Replace(close + close, close, StringComparison.Ordinal), i, skip));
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

                tokens.Add(c == '@' ? new Token(Kind.Param, text[(i + 1)..end], i, end) : new Token(Kind.Word, text[i..end], i, end));
                i = end;
                continue;
            }

            var two = i + 1 < text.Length ? text.Substring(i, 2) : string.Empty;
            if (two is ">=" or "<=" or "<>" or "!=" or "!<" or "!>")
            {
                tokens.Add(new Token(Kind.Symbol, two, i, i + 2));
                i += 2;
                continue;
            }

            tokens.Add(new Token(Kind.Symbol, c.ToString(), i, i + 1));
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

    private readonly record struct Token(Kind Kind, string Text, int Start, int End)
    {
        /// <summary>Ім'я (слово чи ім'я в дужках/лапках).</summary>
        public bool IsName => Kind is Kind.Word or Kind.Quoted;

        public bool Is(string symbol) => Kind == Kind.Symbol && string.Equals(Text, symbol, StringComparison.Ordinal);

        public bool IsWord(string word) => Kind == Kind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);

        public bool Matches(string column) => IsName && string.Equals(Text, column.Trim().TrimStart('[').TrimEnd(']'), StringComparison.OrdinalIgnoreCase);
    }
}
