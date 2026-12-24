// tests/Ecr.Infrastructure.Tests/Reporting/WideViewBlocks.cs
using System.Globalization;
using System.Text.RegularExpressions;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>Diagnostics of rpt-wide-view-row-size (evidence only): the text of a wide view with numbers carried in blocks of fifty.</summary>
public static class WideViewBlocks
{
    private const int Size = 50;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(120);

    /// <summary>The stable view: fam, pc, sc, rvx and orv give binary blocks, the select list takes the numbers out of them.</summary>
    public static string View(string text)
    {
        var name = Regex.Match(text, @"\bf?m\.ViewName = (N'[^']*')", RegexOptions.None, Limit).Groups[1].Value;
        var used = Regex.Matches(text, @"\b(?:fam|pc|sc)\.[a-z]+\d+\b", RegexOptions.None, Limit).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
        var blocked = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);

        text = Regex.Replace(
            text,
            @"LEFT HASH JOIN \(SELECT c\.DocumentId, c\.Yr, c\.RowKey(?<items>[^\n]*)\n(?<from>\s+FROM rpt\.ViewSlot AS fm\s.*?)\n\s+GROUP BY c\.DocumentId, c\.Yr, c\.RowKey\) AS fam\b",
            m =>
            {
                var (outer, inner) = Lists("fam", "fm.Slot", m.Groups["items"].Value, used, blocked);
                return $"LEFT HASH JOIN (SELECT k.DocumentId, k.Yr, k.RowKey{outer}\nFROM (SELECT c.DocumentId, c.Yr, c.RowKey, (fm.Slot - 1) / {Size} AS B{inner}\n{m.Groups["from"].Value}\nGROUP BY c.DocumentId, c.Yr, c.RowKey, (fm.Slot - 1) / {Size}) AS k GROUP BY k.DocumentId, k.Yr, k.RowKey) AS fam";
            },
            RegexOptions.Singleline, Limit);
        foreach (var alias in new[] { "pc", "sc" })
        {
            text = Regex.Replace(
                text, @"OUTER APPLY \(SELECT (?<items>[^\n]*?) (?<from>FROM \w+\.CellValue AS x [^\n]*?)\) AS " + alias + @"\b",
                m =>
                {
                    var (outer, inner) = Lists(alias, "m.Slot", ", " + m.Groups["items"].Value, used, blocked);
                    return $"OUTER APPLY (SELECT {outer[2..]} FROM (SELECT (m.Slot - 1) / {Size} AS B{inner} {m.Groups["from"].Value} GROUP BY (m.Slot - 1) / {Size}) AS k) AS {alias}";
                },
                RegexOptions.None, Limit);
        }

        // Results of the own period.
        text = Regex.Replace(
            text, @"LEFT HASH JOIN \(SELECT q\.SourceRowKey(?<items>[^\n]*)\n(?<from>.*?)\n\s+GROUP BY q\.SourceRowKey\) AS rvx\b",
            m =>
            {
                var (outer, inner) = Packs("rvx", "vm.Slot", m.Groups["items"].Value, blocked);
                return $"LEFT HASH JOIN (SELECT k.SourceRowKey{outer} FROM (SELECT q.SourceRowKey, (vm.Slot - 1) / {Size} AS B{inner}\n{m.Groups["from"].Value}\nJOIN rpt.ViewSlot AS vm ON vm.ViewName = {name} AND vm.ColumnDefId = q.ColumnDefId\nGROUP BY q.SourceRowKey, (vm.Slot - 1) / {Size}) AS k GROUP BY k.SourceRowKey) AS rvx";
            },
            RegexOptions.Singleline, Limit);
        if (blocked.TryGetValue("rvx", out var rvx))
        {
            var list = string.Concat(rvx.Select(s => (s - 1) / Size).Distinct().Order().Select(b => $", rvx.b{b}"));
            text = Regex.Replace(text, @"r0\.PeriodKey, CASE WHEN SUBSTRING\(rvx\.p[^\n]*", _ => "r0.PeriodKey" + list, RegexOptions.None, Limit);
        }

        // Results of the owner months.
        text = Regex.Replace(
            text,
            @"LEFT HASH JOIN \(SELECT k\.DocumentId, k\.Yr, k\.SourceRowKey[^\n]*\n\s*FROM \(SELECT q\.DocumentId, q\.Yr, q\.SourceRowKey(?<items>[^\n]*)\n(?<from>.*?)\n\s*GROUP BY q\.DocumentId, q\.Yr, q\.SourceRowKey\) AS k\) AS orv\b",
            m =>
            {
                var (outer, inner) = Packs("orv", "q.Slot", m.Groups["items"].Value, blocked);
                return $"LEFT HASH JOIN (SELECT k.DocumentId, k.Yr, k.SourceRowKey{outer} FROM (SELECT q.DocumentId, q.Yr, q.SourceRowKey, (q.Slot - 1) / {Size} AS B{inner}\n{m.Groups["from"].Value}\nGROUP BY q.DocumentId, q.Yr, q.SourceRowKey, (q.Slot - 1) / {Size}) AS k GROUP BY k.DocumentId, k.Yr, k.SourceRowKey) AS orv";
            },
            RegexOptions.Singleline, Limit);

        // The select list: the number out of its block.
        text = Regex.Replace(
            text, @"\b(?<a>fam|pc|sc)\.(?<v>c?v)(?<n>\d+)\b",
            m => blocked[m.Groups["a"].Value].Contains(Number(m)) ? Cell($"{m.Groups["a"].Value}.b{(Number(m) - 1) / Size}", (Number(m) - 1) % Size) : m.Value,
            RegexOptions.None, Limit);
        return Regex.Replace(
            text, @"\b(?<a>orv|r)\.rv(?<n>\d+)\b",
            m =>
            {
                var at = ((Number(m) - 1) % Size) * 25;
                var b = $"{m.Groups["a"].Value}.b{(Number(m) - 1) / Size}";
                return $"CASE WHEN SUBSTRING({b}, {at + 5}, 1) = 0x01 THEN CAST(SUBSTRING({b}, {at + 6}, 20) AS decimal(34, 16)) END";
            },
            RegexOptions.None, Limit);
    }

    /// <summary>The source of one row a year: columns with the same condition go through the grouping in blocks.</summary>
    /// <param name="text">Today's text of the data set.</param>
    /// <param name="companion">Name of the view that gives the blocks instead of the numbers.</param>
    /// <param name="chunks">Columns of every block, as <see cref="Companion"/> needs them.</param>
    public static string Year(string text, string companion, out List<string[]> chunks)
    {
        var items = Regex.Matches(
            text,
            @",\s+(?:CAST\()?MAX\(CASE WHEN (?<cond>(?:(?!CASE WHEN|\n).)*?) THEN (?:CAST\()?w\.\[(?<n>[^\]]+)\](?: AS varchar\(60\)\))? END\)(?: AS decimal\(34, ?16\)\))? AS \[\k<n>\]",
            RegexOptions.None, Limit).Where(m => !m.Groups["n"].Value.StartsWith('_')).ToList();
        var blocks = new List<string>();
        chunks = [];
        var taken = new List<string>();
        foreach (var chunk in items.GroupBy(m => m.Groups["cond"].Value, StringComparer.Ordinal).SelectMany(g => g.Chunk(Size)))
        {
            taken.AddRange(chunk.Select((m, i) => $"{Cell($"z.[b{blocks.Count}]", i)} AS [{m.Groups["n"].Value}]"));
            blocks.Add($"MAX(CASE WHEN {chunk[0].Groups["cond"].Value} THEN w.[pk{chunks.Count}] END) AS [b{blocks.Count}]");
            chunks.Add([.. chunk.Select(m => m.Groups["n"].Value)]);
        }

        foreach (var item in items.OrderByDescending(m => m.Index))
        {
            text = text.Remove(item.Index, item.Length);
        }

        var start = text.IndexOf("CROSS APPLY (SELECT ", text.IndexOf("rpt.fn_DatasetYearList(", StringComparison.Ordinal), StringComparison.Ordinal);
        var body = start + "CROSS APPLY (".Length;
        var end = text.IndexOf(") AS a", body, StringComparison.Ordinal);
        var from = text.IndexOf("FROM rpt.[", body, StringComparison.Ordinal);

        var place = chunks.SelectMany((c, i) => c.Select((n, at) => (n, i, at))).ToDictionary(x => x.n, x => (x.i, x.at), StringComparer.Ordinal);
        var rest = Regex.Replace(text[from..end], @"^FROM rpt\.\[[^\]]+\] AS w", $"FROM rpt.[{companion}] AS w", RegexOptions.None, Limit);
        rest = Regex.Replace(
            rest, @"w\.\[(?<n>[^\]]+)\] IS NOT NULL",
            m => place.TryGetValue(m.Groups["n"].Value, out var x) ? $"SUBSTRING(w.[pk{x.i}], {(x.at * 20) + 1}, 20) <> 0x00" : m.Value,
            RegexOptions.None, Limit);
        return text[..body] + "SELECT z.*, " + string.Join(", ", taken) + " FROM (" + text[body..from].TrimEnd() + ", " + string.Join(", ", blocks) + "\n"
               + rest + ") AS z" + text[end..];
    }

    /// <summary>The view beside the wide one: the same rows, blocks instead of the numbers, made in each branch from the blocks below.</summary>
    public static string Companion(string blocksText, string view, string companion, List<string[]> chunks)
    {
        const string Union = "\nUNION ALL\n";
        var parts = blocksText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace($"rpt.[{view}]", $"rpt.[{companion}]", StringComparison.Ordinal).Split(Union);
        for (var i = 0; i < parts.Length; i++)
        {
            var expressions = new Dictionary<string, string>(StringComparer.Ordinal);
            parts[i] = Regex.Replace(
                parts[i], @",\n       (?<e>[^\n]+) AS \[(?<n>G\d\d_M\d\d)\](?=,?\n)",
                m =>
                {
                    expressions.Add(m.Groups["n"].Value, m.Groups["e"].Value);
                    return string.Empty;
                },
                RegexOptions.None, Limit);
            var packs = string.Concat(chunks.Select((c, at) => $",\n       CAST({string.Join(" + ", c.Select(n => $"ISNULL(CAST({expressions[n]} AS binary(20)), 0x00)"))} AS varbinary(1250)) AS [pk{at}]"));
            var before = parts[i].IndexOf("AS _WorkflowMode,", StringComparison.Ordinal) + "AS _WorkflowMode".Length;
            parts[i] = parts[i].Insert(before, packs);
        }

        return string.Join(Union, parts);
    }

    private static int Number(Match m) => int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);

    private static string Cell(string block, int at) => $"CAST(NULLIF(SUBSTRING({block}, {(at * 20) + 1}, 20), 0x00) AS decimal(34, 16))";

    private static (string Outer, string Inner) Lists(string alias, string slot, string items, HashSet<string> used, Dictionary<string, HashSet<int>> blocked)
    {
        var all = Split(items);
        var numbers = new HashSet<int>();
        var others = new List<(string Text, string Name)>();
        var value = "x.ValueNumeric";
        foreach (var item in all)
        {
            var m = Regex.Match(item, @"^MAX\(CASE WHEN (?:fm|m)\.Slot = (?<n>\d+) THEN (?<v>[cx]\.ValueNumeric) END\) AS c?v\k<n>$", RegexOptions.None, Limit);
            if (m.Success)
            {
                numbers.Add(Number(m));
                value = m.Groups["v"].Value;
            }
            else
            {
                var name = item[(item.LastIndexOf(" AS ", StringComparison.Ordinal) + 4)..];
                if (used.Contains($"{alias}.{name}"))
                {
                    others.Add((item, name));
                }
            }
        }

        blocked[alias] = numbers;
        var pack = string.Join(" + ", Enumerable.Range(0, Size).Select(i => $"ISNULL(CAST(MAX(CASE WHEN ({slot} - 1) % {Size} = {i} THEN {value} END) AS binary(20)), 0x00)"));
        return (
            string.Concat(numbers.Select(n => (n - 1) / Size).Distinct().Order().Select(b => $", MAX(CASE WHEN k.B = {b} THEN k.P END) AS b{b}"))
                + string.Concat(others.Select(o => $", MAX(k.{o.Name}) AS {o.Name}")),
            string.Concat(others.Select(o => ", " + o.Text)) + ", CAST(" + pack + " AS varbinary(1250)) AS P");
    }

    private static (string Outer, string Inner) Packs(string alias, string slot, string items, Dictionary<string, HashSet<int>> blocked)
    {
        var numbers = Regex.Matches(items, @" AS p(?<n>\d+)\b", RegexOptions.None, Limit).Select(Number).ToHashSet();
        blocked[alias] = numbers;
        var pack = string.Join(" + ", Enumerable.Range(0, Size).Select(i => $"ISNULL(MAX(CASE WHEN ({slot} - 1) % {Size} = {i} THEN q.Pack END), 0x00)"));
        return (string.Concat(numbers.Select(n => (n - 1) / Size).Distinct().Order().Select(b => $", MAX(CASE WHEN k.B = {b} THEN k.P END) AS b{b}")), ", CAST(" + pack + " AS varbinary(1250)) AS P");
    }

    /// <summary>Items of ", a AS x, b AS y" at the outer level of the brackets.</summary>
    private static List<string> Split(string items)
    {
        var list = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < items.Length; i++)
        {
            depth += items[i] switch { '(' => 1, ')' => -1, _ => 0 };
            if (items[i] == ',' && depth == 0)
            {
                list.Add(items[start..i].Trim());
                start = i + 1;
            }
        }

        list.Add(items[start..].Trim());
        return [.. list.Where(s => s.Length > 0)];
    }
}
