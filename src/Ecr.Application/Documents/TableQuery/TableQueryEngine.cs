using System.Globalization;

namespace Ecr.Application.Documents.TableQuery;

/// <summary>
/// C# port of the client table filter engine (<c>features/grid/tableQuery.ts</c>, #1415 + nested groups #1448) for
/// tables larger than one page (doc-server-paging §2, owner decision 21.12: filter and sort run on the server on «Apply»).
/// </summary>
/// <remarks>
/// ⛔ One semantics, two engines (R10): every rule here mirrors a line of <c>tableQuery.ts</c> - filter kind only from the
/// data type, the shown value (cell, then row default, then column default), <c>scale</c> rounding as <c>toFixed</c>,
/// blanks last in any direction, text by the reader's UI language (<c>kz</c> is <c>kk</c>), the template tree with the
/// row-order fallback and «k of n» per group. The golden fixture <c>tests/fixtures/table-query-matrix.json</c> is run by
/// vitest and by xUnit; a case either engine answers differently is red.
/// It knows nothing about templates: no codes, row names or ids.
/// </remarks>
public static class TableQueryEngine
{
    /// <summary>Filter kinds (<c>FilterKind</c> of the client).</summary>
    public const string Number = "number", Text = "text", Date = "date", Set = "set", Bool = "bool";

    /// <summary>Rows of the Formula sample that decides number or text (the client takes the first 50).</summary>
    public const int FormulaSampleRows = 50;

    private static readonly HashSet<string> NumericTypes = new(StringComparer.Ordinal) { "Int", "Decimal", "Calculated" };

    private const CompareOptions BaseSensitivity = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace
        | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth | CompareOptions.NumericOrdering;

    /// <summary>Filter kind of a column - only from its data type (Formula: from its sample values).</summary>
    /// <param name="column">Column.</param>
    /// <param name="sample">Shown values of the first rows (Formula only).</param>
    /// <returns>Filter kind.</returns>
    public static string KindOf(QueryColumn column, IEnumerable<object?>? sample = null)
    {
        ArgumentNullException.ThrowIfNull(column);
        if (NumericTypes.Contains(column.DataType))
        {
            return Number;
        }

        switch (column.DataType)
        {
            case "Date": return Date;
            case "Bool": return Bool;
            case "Lookup" or "Unit": return Set;
            case "Formula":
                var filled = (sample ?? []).Where(v => !JsValues.IsBlank(v)).ToList();
                return filled.Count > 0 && filled.All(v => JsValues.ParseNumber(v) is not null) ? Number : Text;
            default: return Text;
        }
    }

    /// <summary>
    /// Kind a condition is compared as. The kind of a Formula column is only guessed from its first rows, and the client has other rows
    /// than the server; its operator is not a guess, so for such a column the operator decides (client <c>kindForOp</c>).
    /// </summary>
    /// <param name="column">Column.</param>
    /// <param name="op">Operator of the condition.</param>
    /// <param name="kind">Filter kind of the column.</param>
    /// <returns>Filter kind of the condition.</returns>
    public static string KindForOp(QueryColumn column, string op, string kind)
    {
        ArgumentNullException.ThrowIfNull(column);
        return column.DataType != "Formula" ? kind : op switch
        {
            "eq" or "ne" or "lt" or "le" or "gt" or "ge" or "between" => Number,
            "contains" or "equals" or "startsWith" => Text,
            _ => kind,
        };
    }

    /// <summary>Cell value AS SHOWN in the grid: cell, else row default, else column default, else <c>''</c>.</summary>
    /// <param name="row">Row.</param>
    /// <param name="column">Column.</param>
    /// <returns>Client value.</returns>
    public static object? ShownValue(QueryRow row, QueryColumn column)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(column);
        // A null under the key is a cell left empty on purpose: it has no default (02b 6.3, D-491).
        if (row.Cells.TryGetValue(column.Code, out var value))
        {
            return value ?? string.Empty;
        }

        if (row.Defaults is not null && row.Defaults.TryGetValue(column.Code, out var own) && own is not null)
        {
            return own;
        }

        return column.DefaultValue ?? string.Empty;
    }

    private static double? Rounded(object? value, QueryColumn column)
    {
        var parsed = JsValues.ParseNumber(value);
        return parsed is { } x && column.Scale is { } scale ? JsValues.ToFixed(x, Math.Clamp(scale, 0, 20)) : parsed;
    }

    /// <summary>Compiles one condition; a condition with an empty operand does not restrict (<c>null</c>).</summary>
    /// <param name="filter">Condition.</param>
    /// <param name="column">Its column.</param>
    /// <param name="kind">Filter kind of the column.</param>
    /// <returns>The predicate over a shown value, or <c>null</c>.</returns>
    public static Func<object?, bool>? Compile(QueryFilter filter, QueryColumn column, string kind)
    {
        ArgumentNullException.ThrowIfNull(filter);
        switch (filter.Op)
        {
            case "empty": return JsValues.IsBlank;
            case "notEmpty": return v => !JsValues.IsBlank(v);
        }

        kind = KindForOp(column, filter.Op, kind);

        if (kind == Number)
        {
            if (JsValues.ParseNumber(filter.V) is not { } a)
            {
                return null;
            }

            var b = JsValues.ParseNumber(filter.V2);
            Func<object?, bool> Cmp(Func<double, bool> test) => v => Rounded(v, column) is { } x && test(x);
            return filter.Op switch
            {
                "eq" => Cmp(x => x == a),
                "ne" => v => Rounded(v, column) != a,
                "lt" => Cmp(x => x < a),
                "le" => Cmp(x => x <= a),
                "gt" => Cmp(x => x > a),
                "ge" => Cmp(x => x >= a),
                "between" => b is { } bb ? Cmp(x => x >= Math.Min(a, bb) && x <= Math.Max(a, bb)) : null,
                _ => null,
            };
        }

        if (kind is Set or Bool)
        {
            var set = (filter.Vs ?? []).Select(s => s.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
            if (filter.Op != "in" || set.Count == 0)
            {
                return null;
            }

            return v => set.Contains(JsValues.IsBlank(v) ? string.Empty : JsValues.Lower(v));
        }

        if (kind == Date)
        {
            var from = filter.V ?? string.Empty;
            var to = filter.V2 ?? string.Empty;
            if (filter.Op == "inPeriod")
            {
                var digits = new string((filter.V ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
                if (digits.Length < 6)
                {
                    return null;
                }

                var prefix = $"{digits[..4]}-{digits[4..6]}";
                return v => JsValues.Lower(v).StartsWith(prefix, StringComparison.Ordinal);
            }

            if (filter.Op != "between" || (from.Length == 0 && to.Length == 0))
            {
                return null;
            }

            return v =>
            {
                var text = JsValues.Lower(v);
                var day = text.Length > 10 ? text[..10] : text;
                return day.Length > 0
                       && (from.Length == 0 || string.CompareOrdinal(day, from) >= 0)
                       && (to.Length == 0 || string.CompareOrdinal(day, to) <= 0);
            };
        }

        var needle = JsValues.Lower(filter.V);
        if (needle.Length == 0)
        {
            return null;
        }

        return filter.Op switch
        {
            "equals" => v => string.Equals(JsValues.Lower(v), needle, StringComparison.Ordinal),
            "startsWith" => v => JsValues.Lower(v).StartsWith(needle, StringComparison.Ordinal),
            _ => v => JsValues.Lower(v).Contains(needle, StringComparison.Ordinal),
        };
    }

    /// <summary>
    /// Sort key of the reader's language (<c>Intl.Collator(tag, { numeric: true, sensitivity: 'base' })</c>; UI code
    /// <c>kz</c> is BCP 47 <c>kk</c>). Both sides are ICU; comparing two keys is comparing the two texts, but a key is
    /// built once per row instead of once per comparison.
    /// </summary>
    /// <param name="locale">UI language (<c>en</c> / <c>ru</c> / <c>kz</c>).</param>
    /// <returns>Sort key of a text.</returns>
    public static Func<string, SortKey> CollatorFor(string? locale)
    {
        var compare = CompareInfoOf(locale);
        return text => compare.GetSortKey(text, BaseSensitivity);
    }

    /// <summary>
    /// Values of a set filter list that contain <paramref name="search"/>, in any case, by the rules of the reader's language;
    /// the order stays. A lookup value is searched by its label. The grid needs this search only for a list longer than the
    /// cap, so it has no twin in the client engine.
    /// </summary>
    /// <param name="values">Values.</param>
    /// <param name="search">Search text; <c>null</c> or blank - every value.</param>
    /// <param name="locale">UI language of the reader.</param>
    /// <param name="labelOf">Label of a value; <c>null</c> - the value itself.</param>
    /// <returns>The values that match.</returns>
    public static IReadOnlyList<DistinctCount> Search(
        IReadOnlyList<DistinctCount> values, string? search, string? locale, Func<string, string?>? labelOf = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        var needle = search?.Trim() ?? string.Empty;
        if (needle.Length == 0)
        {
            return values;
        }

        var compare = CompareInfoOf(locale);
        return [.. values.Where(v => compare.IndexOf(labelOf?.Invoke(v.Value) ?? v.Value, needle, CompareOptions.IgnoreCase) >= 0)];
    }

    private static CompareInfo CompareInfoOf(string? locale)
    {
        var tag = locale == "kz" ? "kk" : locale ?? string.Empty;
        try
        {
            return tag.Length == 0 ? CultureInfo.InvariantCulture.CompareInfo : CultureInfo.GetCultureInfo(tag).CompareInfo;
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture.CompareInfo; // an unknown UI language uses the root alphabet
        }
    }

    /// <summary>Columns by code with their filter kind (Formula sample: the first 50 rows).</summary>
    /// <param name="columns">Readable columns.</param>
    /// <param name="rows">All rows in natural order.</param>
    /// <returns>Column and kind by code.</returns>
    public static Dictionary<string, (QueryColumn Column, string Kind)> KindsOf(
        IReadOnlyList<QueryColumn> columns, IReadOnlyList<QueryRow> rows)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);
        var map = new Dictionary<string, (QueryColumn, string)>(StringComparer.Ordinal);
        foreach (var column in columns)
        {
            var sample = column.DataType == "Formula" ? rows.Take(FormulaSampleRows).Select(r => ShownValue(r, column)) : null;
            map[column.Code] = (column, KindOf(column, sample));
        }

        return map;
    }

    /// <summary>A row that carries data: not Group / Header / Balance / Note.</summary>
    /// <param name="row">Row.</param>
    /// <returns>Whether it is a data row.</returns>
    public static bool IsDataRow(QueryRow row) => IsDataRow(row.RowKind);

    /// <summary>The same rule by the kind alone (client <c>isDataRow</c>); the totals leave out every other row by it.</summary>
    /// <param name="rowKind">Row kind as in <c>RowDto.RowKind</c>.</param>
    /// <returns>Whether a row of this kind carries data.</returns>
    public static bool IsDataRow(string rowKind)
        => rowKind is not ("Group" or "Header" or "Balance" or "Note");

    private static bool IsHead(QueryRow row) => row.RowKind is "Group" or "Header";

    /// <summary>
    /// Applies the query (client <c>applyQuery</c>): with <c>parentRowKey</c> - the template tree, otherwise row order
    /// (Group/Header opens a block). A group with no matching data row disappears; sorting reorders only data rows among
    /// siblings, structural rows keep their places. Blanks are last in both directions; ties keep the natural order.
    /// </summary>
    /// <param name="columns">Readable columns.</param>
    /// <param name="rows">All rows in natural order.</param>
    /// <param name="query">Filters and sort.</param>
    /// <param name="locale">UI language of the reader.</param>
    /// <param name="labelOf">Display label of a lookup value (sorting); <c>null</c> - the raw value.</param>
    /// <returns>The view.</returns>
    public static QueryOutcome Apply(
        IReadOnlyList<QueryColumn> columns,
        IReadOnlyList<QueryRow> rows,
        TableViewQuery query,
        string? locale,
        Func<QueryColumn, string, string?>? labelOf = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        var kinds = KindsOf(columns, rows);
        var dropped = new List<string>();
        var compiled = new List<(QueryColumn Column, Func<object?, bool> Test)>();
        foreach (var filter in query.Filters)
        {
            if (!kinds.TryGetValue(filter.Col, out var entry))
            {
                dropped.Add(filter.Col);
                continue;
            }

            if (Compile(filter, entry.Column, entry.Kind) is { } test)
            {
                compiled.Add((entry.Column, test));
            }
        }

        var sorts = new List<(QueryColumn Column, string Kind, int Dir)>();
        foreach (var sort in query.Sort)
        {
            if (!kinds.TryGetValue(sort.Col, out var entry))
            {
                dropped.Add(sort.Col);
                continue;
            }

            sorts.Add((entry.Column, entry.Kind, sort.Dir == "desc" ? -1 : 1));
        }

        Func<QueryRow, bool>? matches = compiled.Count == 0
            ? null
            : row => compiled.All(c => c.Test(ShownValue(row, c.Column)));

        IComparer<QueryRow>? comparer = null;
        if (sorts.Count > 0)
        {
            var collator = CollatorFor(locale);
            var keyed = new Dictionary<string, object?[]>(StringComparer.Ordinal);
            object?[] KeysOf(QueryRow row)
            {
                if (keyed.TryGetValue(row.RowKey, out var keys))
                {
                    return keys;
                }

                keys = new object?[sorts.Count];
                for (var i = 0; i < sorts.Count; i++)
                {
                    var (column, kind, _) = sorts[i];
                    var value = ShownValue(row, column);
                    keys[i] = JsValues.IsBlank(value) ? null
                        : kind == Number ? Rounded(value, column)
                        : collator(kind == Set ? labelOf?.Invoke(column, JsValues.ToText(value)) ?? JsValues.ToText(value)
                            : JsValues.ToText(value));
                }

                keyed[row.RowKey] = keys;
                return keys;
            }

            comparer = Comparer<QueryRow>.Create((a, b) =>
            {
                var ka = KeysOf(a);
                var kb = KeysOf(b);
                for (var i = 0; i < sorts.Count; i++)
                {
                    var x = ka[i];
                    var y = kb[i];
                    if (x is null && y is null)
                    {
                        continue;
                    }

                    if (x is null)
                    {
                        return 1; // blanks always last
                    }

                    if (y is null)
                    {
                        return -1;
                    }

                    var diff = x is double dx && y is double dy ? dx.CompareTo(dy) : SortKey.Compare((SortKey)x, (SortKey)y);
                    if (diff != 0)
                    {
                        return Math.Sign(diff) * sorts[i].Dir;
                    }
                }

                return 0;
            });
        }

        var outcome = rows.Any(r => r.ParentRowKey is not null)
            ? ApplyTree(rows, matches, comparer)
            : ApplyFlat(rows, matches, comparer);
        return outcome with { Dropped = dropped };
    }

    /// <summary>Data rows of one block / one parent that match, in sort order (stable, like <c>Array.sort</c>).</summary>
    private static List<QueryRow> Kept(List<QueryRow> data, Func<QueryRow, bool>? matches, IComparer<QueryRow>? comparer)
    {
        var kept = matches is null ? data : data.Where(matches).ToList();
        return comparer is null ? [.. kept] : [.. kept.OrderBy(r => r, comparer)];
    }

    private static QueryOutcome ApplyFlat(
        IReadOnlyList<QueryRow> rows, Func<QueryRow, bool>? matches, IComparer<QueryRow>? comparer)
    {
        var order = new List<string>(rows.Count);
        var groups = new Dictionary<string, GroupCount>(StringComparer.Ordinal);
        int matched = 0, total = 0;

        void Out(QueryRow? head, List<QueryRow> block)
        {
            var data = block.Where(IsDataRow).ToList();
            var kept = Kept(data, matches, comparer);
            var keptSet = kept.Select(r => r.RowKey).ToHashSet(StringComparer.Ordinal);
            total += data.Count;
            matched += kept.Count;
            if (head is not null)
            {
                groups[head.RowKey] = new GroupCount(kept.Count, data.Count);
            }

            var hide = matches is not null && data.Count > 0 && kept.Count == 0;
            if (head is not null && !hide)
            {
                order.Add(head.RowKey);
            }

            var slot = 0;
            foreach (var row in block)
            {
                if (IsDataRow(row))
                {
                    if (keptSet.Contains(row.RowKey))
                    {
                        order.Add(kept[slot++].RowKey);
                    }

                    continue;
                }

                if (!hide)
                {
                    order.Add(row.RowKey);
                }
            }
        }

        QueryRow? current = null;
        var rowsOfBlock = new List<QueryRow>();
        foreach (var row in rows)
        {
            if (IsHead(row))
            {
                Out(current, rowsOfBlock);
                current = row;
                rowsOfBlock = [];
            }
            else
            {
                rowsOfBlock.Add(row);
            }
        }

        Out(current, rowsOfBlock);
        return new QueryOutcome(order, matched, total, groups, []);
    }

    /// <summary>
    /// Parent of every row (client <c>parentsOf</c>): only a Group/Header is a parent; an absent, unknown or cyclic
    /// parent falls back to row order (a head becomes a root, any other row joins the nearest head above it).
    /// </summary>
    private static Dictionary<string, string?> ParentsOf(IReadOnlyList<QueryRow> rows)
    {
        var heads = rows.Where(IsHead).Select(r => r.RowKey).ToHashSet(StringComparer.Ordinal);
        var byKey = new Dictionary<string, QueryRow>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            byKey[row.RowKey] = row;
        }

        string? Declared(QueryRow row)
            => row.ParentRowKey is { } p && p != row.RowKey && heads.Contains(p) ? p : null;

        var parent = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var row in rows.Where(IsHead))
        {
            var candidate = Declared(row);
            var up = candidate;
            for (var steps = 0; up is not null; steps++)
            {
                if (up == row.RowKey || steps > heads.Count)
                {
                    candidate = null;
                    break;
                }

                up = byKey.TryGetValue(up, out var above) ? Declared(above) : null;
            }

            parent[row.RowKey] = candidate;
        }

        string? lastHead = null;
        foreach (var row in rows)
        {
            if (IsHead(row))
            {
                lastHead = row.RowKey;
                continue;
            }

            parent[row.RowKey] = Declared(row) ?? lastHead;
        }

        return parent;
    }

    private static QueryOutcome ApplyTree(
        IReadOnlyList<QueryRow> rows, Func<QueryRow, bool>? matches, IComparer<QueryRow>? comparer)
    {
        var parent = ParentsOf(rows);
        const string Root = "\0root";
        var children = new Dictionary<string, List<QueryRow>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var key = parent.GetValueOrDefault(row.RowKey) ?? Root;
            if (!children.TryGetValue(key, out var list))
            {
                children[key] = list = [];
            }

            list.Add(row);
        }

        var groups = new Dictionary<string, GroupCount>(StringComparer.Ordinal);

        GroupCount Visit(string key, List<string> output)
        {
            var kids = children.GetValueOrDefault(key) ?? [];
            var data = kids.Where(IsDataRow).ToList();
            var kept = Kept(data, matches, comparer);
            var keptSet = kept.Select(r => r.RowKey).ToHashSet(StringComparer.Ordinal);
            int shown = kept.Count, total = data.Count, slot = 0;
            foreach (var row in kids)
            {
                if (IsDataRow(row))
                {
                    if (keptSet.Contains(row.RowKey))
                    {
                        output.Add(kept[slot++].RowKey);
                    }

                    continue;
                }

                if (!IsHead(row))
                {
                    output.Add(row.RowKey);
                    continue;
                }

                var sub = new List<string>();
                var count = Visit(row.RowKey, sub);
                groups[row.RowKey] = count;
                shown += count.Shown;
                total += count.Total;
                if (matches is not null && count.Total > 0 && count.Shown == 0)
                {
                    continue;
                }

                output.Add(row.RowKey);
                output.AddRange(sub);
            }

            return new GroupCount(shown, total);
        }

        var order = new List<string>(rows.Count);
        var all = Visit(Root, order);
        return new QueryOutcome(order, all.Shown, all.Total, groups, []);
    }

    /// <summary>
    /// Values of a column with their number of data rows (client <c>distinctValues</c>): most frequent first, ties in
    /// order of first appearance; blank under <c>''</c>; <c>true</c>/<c>false</c> in any case as lower case.
    /// </summary>
    /// <param name="rows">All rows in natural order.</param>
    /// <param name="column">Readable column.</param>
    /// <returns>All distinct values; the caller cuts them to its cap.</returns>
    public static IReadOnlyList<DistinctCount> Distinct(IReadOnlyList<QueryRow> rows, QueryColumn column)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var first = new List<string>();
        foreach (var row in rows)
        {
            if (!IsDataRow(row))
            {
                continue;
            }

            var raw = ShownValue(row, column);
            var text = JsValues.ToText(raw);
            var lower = text.ToLowerInvariant();
            var value = JsValues.IsBlank(raw) ? string.Empty : lower is "true" or "false" ? lower : text;
            if (counts.TryGetValue(value, out var n))
            {
                counts[value] = n + 1;
            }
            else
            {
                counts[value] = 1;
                first.Add(value);
            }
        }

        return [.. first.Select(v => new DistinctCount(v, counts[v])).OrderByDescending(d => d.Count)];
    }
}
