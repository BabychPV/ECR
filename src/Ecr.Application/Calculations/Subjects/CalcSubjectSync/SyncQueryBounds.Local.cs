// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/SyncQueryBounds.Local.cs
using System.Globalization;
using Ecr.Application.Ports;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <content>
/// ✎ integ-pi-read-architecture (DESIGN §2): локальне виконання гілок ділимого власного запиту над ОДНИМ читанням кожної таблиці
/// (<see cref="CompileLocal"/>).
/// </content>
public static partial class SyncQueryBounds
{
    /// <summary>
    /// ✎ integ-pi-read-architecture: план локального виконання власного запиту — кожна різна таблиця гілок читається ОДИН раз (лише
    /// межі діапазону, потрібні колонки), а проєкція й решта умов <c>WHERE</c> кожної гілки рахуються в ECR. Стара система так і
    /// читала (FlareDailyReport_V — один запит на всі 14 колонок, розгортання — у SQL), а синк ECR читав ту саму вʼюху 4–12 разів
    /// на місяць, по разу на гілку.
    /// </summary>
    /// <returns><c>null</c> — запит не ділимий або має конструкцію поза підтримуваною підмножиною (тоді гілки читаються джерелом, як
    /// раніше). Підмножина: колонки (без кваліфікатора), літерали рядка й числа, <c>CASE WHEN … THEN … [ELSE …] END</c>,
    /// <c>CAST(… AS Int16|Int32|Int64|Single|Double|String)</c>, <c>INSTR(рядок, підрядок[, початок[, входження]])</c>, порівняння,
    /// <c>IS [NOT] NULL</c>, <c>AND</c>/<c>OR</c>/<c>NOT</c>, дужки; семантика RTQP — рядки без регістру, NULL тризначний
    /// (перевірено на live 17.12: <c>INSTR(N'Sour gas', N'sour', 1, 1) = 1</c>, <c>N'Nitrogen' = N'NITROGEN'</c>, ціле — Int32).</returns>
    /// <param name="query">Власний запит потоку.</param>
    /// <param name="rangeColumn">Колонка діапазону.</param>
    public static LocalUnionPlan? CompileLocal(string? query, string? rangeColumn)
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

        // Лише UNION ALL (без зняття дублікатів) між гілками.
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].IsWord("UNION") && (i + 1 >= tokens.Count || !tokens[i + 1].IsWord("ALL")))
            {
                return null;
            }
        }

        var branches = new List<LocalBranch>();
        try
        {
            foreach (var block in Blocks(tokens))
            {
                branches.Add(CompileBranch(block, query!));
            }
        }
        catch (NotSupportedException)
        {
            return null;
        }

        var names = branches[0].Names;
        return branches.Any(b => b.Names.Count != names.Count) ? null : new LocalUnionPlan(branches, names);
    }

    private static LocalBranch CompileBranch(List<Token> block, string query)
    {
        int from = -1, where = -1, end = block.Count, depth = 0;
        for (var i = 0; i < block.Count; i++)
        {
            depth += block[i].Is("(") ? 1 : block[i].Is(")") ? -1 : 0;
            if (depth != 0)
            {
                continue;
            }

            if (from < 0 && block[i].IsWord("FROM"))
            {
                from = i;
            }
            else if (from >= 0 && where < 0 && block[i].IsWord("WHERE"))
            {
                where = i;
            }
            else if (where >= 0 && block[i].IsWord("ORDER"))
            {
                end = i;
                break;
            }
        }

        if (from < 0 || where <= from + 1 || !IsNameChain(block[(from + 1)..where]))
        {
            throw new NotSupportedException("table");
        }

        var table = block[(from + 1)..where];
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        var projections = new List<LocalExpr>();
        var list = block[1..from];
        if (list.Count == 0 || list[0].IsWord("DISTINCT") || list[0].IsWord("TOP"))
        {
            throw new NotSupportedException("select list");
        }

        foreach (var item in SelectItems(block))
        {
            if (item.Count == 0 || item[^1].Is("*") || IsEqualsAlias(item))
            {
                throw new NotSupportedException("item");
            }

            var expression = Expression(item);
            names.Add(expression.Count < item.Count ? item[^1].Text
                : expression.Count == 1 && expression[0].IsName ? expression[0].Text
                : throw new NotSupportedException("unnamed expression"));
            projections.Add(new LocalParser(expression, columns).Parse());
        }

        // Умови WHERE верхнього рівня через AND; пари меж діапазону вже дає читання таблиці — решта рахується тут.
        var conditions = new List<LocalExpr>();
        foreach (var conjunct in Conjuncts(block[(where + 1)..end]))
        {
            if (conjunct.Any(t => t.Kind == Kind.Param))
            {
                if (conjunct.Count == 3 && conjunct[0].IsName && IsPeriodParameter(conjunct[2]))
                {
                    columns.Add(conjunct[0].Text);
                    continue;
                }

                throw new NotSupportedException("parameter");
            }

            conditions.Add(new LocalParser(conjunct, columns).Parse());
        }

        return new LocalBranch(query[table[0].Start..table[^1].End], names, projections, conditions, columns);
    }

    private static List<List<Token>> Conjuncts(List<Token> where)
    {
        var parts = new List<List<Token>>();
        var current = new List<Token>();
        var depth = 0;
        var inCase = 0;
        foreach (var t in where)
        {
            depth += t.Is("(") ? 1 : t.Is(")") ? -1 : 0;
            inCase += t.IsWord("CASE") ? 1 : t.IsWord("END") ? -1 : 0;
            if (depth == 0 && inCase == 0 && t.IsWord("AND") && !Between(current))
            {
                parts.Add(current);
                current = [];
                continue;
            }

            current.Add(t);
        }

        parts.Add(current);
        return parts;

        static bool Between(List<Token> part) => part.Any(t => t.IsWord("BETWEEN"));
    }

    /// <summary>Рекурсивний розбір підмножини виразів RTQP у дерево обчислення.</summary>
    private sealed class LocalParser(List<Token> tokens, HashSet<string> columns)
    {
        private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
        {
            "AND", "OR", "NOT", "IS", "NULL", "CASE", "WHEN", "THEN", "ELSE", "END", "AS", "CAST", "INSTR", "LIKE", "IN", "BETWEEN",
            "SELECT", "FROM", "WHERE", "EXISTS",
        };

        private int at;

        public LocalExpr Parse()
        {
            var expression = Or();
            if (at != tokens.Count)
            {
                throw new NotSupportedException("trailing tokens");
            }

            return expression;
        }

        private Token? Peek => at < tokens.Count ? tokens[at] : null;

        private bool TakeWord(string word)
        {
            if (Peek is { } t && t.IsWord(word))
            {
                at++;
                return true;
            }

            return false;
        }

        private bool TakeSymbol(string symbol)
        {
            if (Peek is { } t && t.Is(symbol))
            {
                at++;
                return true;
            }

            return false;
        }

        private void Expect(string symbolOrWord)
        {
            if (!TakeSymbol(symbolOrWord) && !TakeWord(symbolOrWord))
            {
                throw new NotSupportedException(symbolOrWord);
            }
        }

        private LocalExpr Or()
        {
            var left = And();
            while (TakeWord("OR"))
            {
                var l = left;
                var r = And();
                left = row => LocalValues.Or(LocalValues.Truth(l(row)), LocalValues.Truth(r(row)));
            }

            return left;
        }

        private LocalExpr And()
        {
            var left = Not();
            while (TakeWord("AND"))
            {
                var l = left;
                var r = Not();
                left = row => LocalValues.And(LocalValues.Truth(l(row)), LocalValues.Truth(r(row)));
            }

            return left;
        }

        private LocalExpr Not()
        {
            if (TakeWord("NOT"))
            {
                var inner = Not();
                return row => LocalValues.Truth(inner(row)) is { } b ? !b : null;
            }

            return Predicate();
        }

        private LocalExpr Predicate()
        {
            var left = Additive();
            if (TakeWord("IS"))
            {
                var negate = TakeWord("NOT");
                Expect("NULL");
                return row => (left(row) is null) != negate;
            }

            foreach (var op in (string[])["=", "<>", "!=", "<=", ">=", "<", ">"])
            {
                if (TakeSymbol(op))
                {
                    var right = Additive();
                    return row => LocalValues.Compare(left(row), right(row), op);
                }
            }

            return left;
        }

        private LocalExpr Additive()
        {
            if (TakeSymbol("-"))
            {
                var inner = Primary();
                return row => LocalValues.Negate(inner(row));
            }

            var value = Primary();
            if (Peek is { } t && (t.Is("+") || t.Is("-") || t.Is("*") || t.Is("/") || t.Is("%") || t.IsWord("LIKE") || t.IsWord("IN") || t.IsWord("BETWEEN")))
            {
                throw new NotSupportedException("operator " + t.Text);
            }

            return value;
        }

        private LocalExpr Primary()
        {
            var t = Peek ?? throw new NotSupportedException("end of expression");
            if (TakeSymbol("("))
            {
                var inner = Or();
                Expect(")");
                return inner;
            }

            if (t.Kind == Kind.Literal)
            {
                at++;
                var text = LiteralText(t);
                return _ => text;
            }

            if (t.IsWord("N") && at + 1 < tokens.Count && tokens[at + 1].Kind == Kind.Literal && tokens[at + 1].Start == t.End)
            {
                at += 2;
                var text = LiteralText(tokens[at - 1]);
                return _ => text;
            }

            if (t.Kind == Kind.Word && char.IsDigit(t.Text[0]))
            {
                return Number();
            }

            if (TakeWord("NULL"))
            {
                return _ => null;
            }

            if (TakeWord("CASE"))
            {
                return Case();
            }

            if (TakeWord("CAST"))
            {
                Expect("(");
                var inner = Or();
                Expect("AS");
                var type = Peek is { IsName: true } name ? name.Text : throw new NotSupportedException("cast type");
                at++;
                Expect(")");
                var convert = LocalValues.Cast(type);
                return row => convert(inner(row));
            }

            if (TakeWord("INSTR"))
            {
                Expect("(");
                var args = new List<LocalExpr> { Or() };
                while (TakeSymbol(","))
                {
                    args.Add(Or());
                }

                Expect(")");
                if (args.Count is < 2 or > 4)
                {
                    throw new NotSupportedException("INSTR arity");
                }

                return row => LocalValues.Instr([.. args.Select(a => a(row))]);
            }

            if (t.IsName && !(t.Kind == Kind.Word && Keywords.Contains(t.Text)))
            {
                at++;
                if (Peek is { } next && (next.Is("(") || next.Is(".")))
                {
                    throw new NotSupportedException("function or qualified name " + t.Text);
                }

                var column = t.Text;
                columns.Add(column);
                return row => row.Get(column);
            }

            throw new NotSupportedException("token " + t.Text);
        }

        private LocalExpr Number()
        {
            var text = tokens[at].Text;
            at++;
            if (Peek is { } dot && dot.Is(".") && at + 1 < tokens.Count && tokens[at + 1].Kind == Kind.Word && char.IsDigit(tokens[at + 1].Text[0]))
            {
                text += "." + tokens[at + 1].Text;
                at += 2;
                var d = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
                return _ => d;
            }

            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var i))
            {
                return _ => i;
            }

            if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var l))
            {
                return _ => l;
            }

            throw new NotSupportedException("number " + text);
        }

        private LocalExpr Case()
        {
            var arms = new List<(LocalExpr When, LocalExpr Then)>();
            while (TakeWord("WHEN"))
            {
                var when = Or();
                Expect("THEN");
                arms.Add((when, Or()));
            }

            if (arms.Count == 0)
            {
                throw new NotSupportedException("simple CASE");
            }

            LocalExpr otherwise = _ => null;
            if (TakeWord("ELSE"))
            {
                otherwise = Or();
            }

            Expect("END");
            return row =>
            {
                foreach (var (when, then) in arms)
                {
                    if (LocalValues.Truth(when(row)) == true)
                    {
                        return then(row);
                    }
                }

                return otherwise(row);
            };
        }

        private static string LiteralText(Token t) => t.Text[1..^1].Replace("''", "'", StringComparison.Ordinal);
    }
}

/// <summary>Вираз гілки над рядком таблиці.</summary>
/// <param name="row">Рядок.</param>
public delegate object? LocalExpr(LocalRow row);

/// <summary>Рядок таблиці для обчислення виразу: значення за іменем колонки (без регістру).</summary>
public sealed class LocalRow
{
    private readonly IReadOnlyDictionary<string, int> index;
    private IReadOnlyList<object?> values = [];

    /// <summary>Рядок над колонками таблиці.</summary>
    /// <param name="index">Позиція колонки за іменем.</param>
    public LocalRow(IReadOnlyDictionary<string, int> index) => this.index = index;

    /// <summary>Поточні значення.</summary>
    /// <param name="row">Значення рядка.</param>
    public LocalRow At(IReadOnlyList<object?> row)
    {
        values = row;
        return this;
    }

    /// <summary>Значення колонки.</summary>
    /// <param name="column">Колонка.</param>
    public object? Get(string column) => values[index[column]];
}

/// <summary>Гілка запиту для локального виконання.</summary>
/// <param name="Table">Таблиця (текст із запиту).</param>
/// <param name="Names">Імена колонок результату гілки.</param>
/// <param name="Projections">Вирази колонок.</param>
/// <param name="Conditions">Умови <c>WHERE</c> без меж діапазону.</param>
/// <param name="Columns">Колонки таблиці, яких гілка торкається.</param>
public sealed record LocalBranch(
    string Table, IReadOnlyList<string> Names, IReadOnlyList<LocalExpr> Projections, IReadOnlyList<LocalExpr> Conditions, IReadOnlySet<string> Columns);

/// <summary>
/// ✎ integ-pi-read-architecture: план локального виконання власного запиту (<see cref="SyncQueryBounds.CompileLocal"/>).
/// </summary>
public sealed class LocalUnionPlan
{
    private readonly IReadOnlyList<LocalBranch> branches;

    internal LocalUnionPlan(IReadOnlyList<LocalBranch> branches, IReadOnlyList<string> names)
    {
        this.branches = branches;
        Names = names;
        Tables = [.. branches.Select(b => b.Table).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Імена колонок результату (першої гілки — семантика UNION).</summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>Різні таблиці гілок (кожна читається один раз).</summary>
    public IReadOnlyList<string> Tables { get; }

    /// <summary>Гілок у запиті.</summary>
    public int BranchCount => branches.Count;

    /// <summary>Гілок над таблицею.</summary>
    /// <param name="table">Таблиця.</param>
    public int BranchesOver(string table)
        => branches.Count(b => string.Equals(b.Table, table, StringComparison.OrdinalIgnoreCase));

    /// <summary>Колонки таблиці, потрібні всім гілкам над нею (відсортовані — один текст читання для однакових наборів).</summary>
    /// <param name="table">Таблиця.</param>
    public IReadOnlyList<string> ColumnsOf(string table)
        => [.. branches.Where(b => string.Equals(b.Table, table, StringComparison.OrdinalIgnoreCase))
            .SelectMany(b => b.Columns).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Результат запиту над прочитаними таблицями: гілки по черзі (як конкатенація читань гілок), рядки кожної — у порядку таблиці.
    /// </summary>
    /// <returns><c>null</c> — у прочитаній таблиці немає потрібної колонки чи значення поза підтримуваними типами: гілки читаються
    /// джерелом.</returns>
    /// <param name="tables">Прочитані таблиці за текстом таблиці.</param>
    /// <param name="maxRows">Стеля рядків результату.</param>
    public ExternalTable? Evaluate(IReadOnlyDictionary<string, ExternalTable> tables, int maxRows)
    {
        ArgumentNullException.ThrowIfNull(tables);
        var rows = new List<IReadOnlyList<object?>>();
        var truncated = false;
        try
        {
            foreach (var branch in branches)
            {
                var source = tables.First(t => string.Equals(t.Key, branch.Table, StringComparison.OrdinalIgnoreCase)).Value;
                truncated |= source.Truncated;
                var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < source.Columns.Count; i++)
                {
                    index.TryAdd(source.Columns[i], i);
                }

                if (branch.Columns.Any(c => !index.ContainsKey(c)))
                {
                    return null;
                }

                var row = new LocalRow(index);
                foreach (var values in source.Rows)
                {
                    row.At(values);
                    if (branch.Conditions.All(c => LocalValues.Truth(c(row)) == true))
                    {
                        rows.Add([.. branch.Projections.Select(p => p(row))]);
                    }
                }
            }
        }
        catch (NotSupportedException)
        {
            return null;
        }

        if (rows.Count > maxRows)
        {
            return new ExternalTable(Names, rows[..maxRows], true);
        }

        return new ExternalTable(Names, rows, truncated);
    }
}

/// <summary>Семантика значень RTQP для локального виконання.</summary>
internal static class LocalValues
{
    public static bool? Truth(object? value) => value switch
    {
        null => null,
        bool b => b,
        _ => throw new NotSupportedException("non-boolean condition"),
    };

    public static bool? And(bool? left, bool? right)
        => left == false || right == false ? false : left is null || right is null ? null : true;

    public static bool? Or(bool? left, bool? right)
        => left == true || right == true ? true : left is null || right is null ? null : false;

    public static object? Negate(object? value) => value switch
    {
        null => null,
        int i => -i,
        long l => -l,
        double d => -d,
        float f => -f,
        decimal m => -m,
        _ => throw new NotSupportedException("negate"),
    };

    public static bool? Compare(object? left, object? right, string op)
    {
        if (left is null || right is null)
        {
            return null;
        }

        int order;
        if (IsNumber(left) && IsNumber(right))
        {
            order = Convert.ToDouble(left, CultureInfo.InvariantCulture).CompareTo(Convert.ToDouble(right, CultureInfo.InvariantCulture));
        }
        else if (left is string ls && right is string rs)
        {
            order = string.Compare(ls, rs, StringComparison.OrdinalIgnoreCase);
        }
        else if (left is DateTime lt && right is DateTime rt)
        {
            order = lt.ToUniversalTime().CompareTo(rt.ToUniversalTime());
        }
        else if (left is Guid lg && right is Guid rg)
        {
            order = lg.CompareTo(rg);
        }
        else
        {
            throw new NotSupportedException("comparison of " + left.GetType().Name + " and " + right.GetType().Name);
        }

        return op switch
        {
            "=" => order == 0,
            "<>" or "!=" => order != 0,
            "<" => order < 0,
            "<=" => order <= 0,
            ">" => order > 0,
            ">=" => order >= 0,
            _ => throw new NotSupportedException(op),
        };
    }

    public static object? Instr(IReadOnlyList<object?> args)
    {
        if (args.Any(a => a is null))
        {
            return null;
        }

        if (args[0] is not string text || args[1] is not string part)
        {
            throw new NotSupportedException("INSTR arguments");
        }

        var start = args.Count > 2 ? ToInt(args[2]) : 1;
        var occurrence = args.Count > 3 ? ToInt(args[3]) : 1;
        if (start < 1 || occurrence < 1)
        {
            throw new NotSupportedException("INSTR start/occurrence");
        }

        var from = start - 1;
        for (var n = 0; from <= text.Length; n++)
        {
            var found = text.IndexOf(part, from, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                return 0;
            }

            if (n + 1 == occurrence)
            {
                return found + 1;
            }

            from = found + 1;
        }

        return 0;
    }

    public static Func<object?, object?> Cast(string type) => type.ToUpperInvariant() switch
    {
        "INT32" or "INT" => v => v is null ? null : checked((int)Whole(v)),
        "INT16" or "SMALLINT" => v => v is null ? null : checked((short)Whole(v)),
        "INT64" or "BIGINT" => v => v is null ? null : Whole(v),
        "DOUBLE" or "FLOAT" => v => v is null ? null : ToDouble(v),
        "SINGLE" or "REAL" => v => v is null ? null : (float)ToDouble(v),
        "STRING" => v => v switch
        {
            null => null,
            string s => s,
            IFormattable f when IsNumber(v) => f.ToString(null, CultureInfo.InvariantCulture),
            _ => throw new NotSupportedException("cast to String"),
        },
        _ => throw new NotSupportedException("cast type " + type),
    };

    private static long Whole(object value) => value switch
    {
        string s => long.Parse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture),
        _ when IsNumber(value) => (long)Math.Truncate(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
        _ => throw new NotSupportedException("cast to integer"),
    };

    private static double ToDouble(object value) => value switch
    {
        string s => double.Parse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture),
        _ when IsNumber(value) => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        _ => throw new NotSupportedException("cast to double"),
    };

    private static int ToInt(object? value) => IsNumber(value) ? Convert.ToInt32(value, CultureInfo.InvariantCulture) : throw new NotSupportedException("integer");

    private static bool IsNumber(object? value) => value is int or long or short or byte or double or float or decimal;
}
