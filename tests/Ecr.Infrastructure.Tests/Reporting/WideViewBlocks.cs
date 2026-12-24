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
    public static string Year(string text)
    {
        var items = Regex.Matches(
            text,
            @",\s+(?:CAST\()?MAX\(CASE WHEN (?<cond>(?:(?!CASE WHEN|\n).)*?) THEN (?:CAST\()?w\.\[(?<n>[^\]]+)\](?: AS varchar\(60\)\))? END\)(?: AS decimal\(34, ?16\)\))? AS \[\k<n>\]",
            RegexOptions.None, Limit).Where(m => !m.Groups["n"].Value.StartsWith('_')).ToList();
        var blocks = new List<string>();
        var packs = new List<string>();
        var taken = new List<string>();
        foreach (var chunk in items.GroupBy(m => m.Groups["cond"].Value, StringComparer.Ordinal).SelectMany(g => g.Chunk(Size)))
        {
            var pack = string.Join(" + ", chunk.Select(m => $"ISNULL(CAST(w.[{m.Groups["n"].Value}] AS binary(20)), 0x00)"));
            taken.AddRange(chunk.Select((m, i) => $"{Cell($"z.[b{blocks.Count}]", i)} AS [{m.Groups["n"].Value}]"));
            blocks.Add($"MAX(CASE WHEN {chunk[0].Groups["cond"].Value} THEN w.[pk{packs.Count}] END) AS [b{blocks.Count}]");
            packs.Add($"CAST({pack} AS varbinary(1250)) AS [pk{packs.Count}]");
        }

        foreach (var item in items.OrderByDescending(m => m.Index))
        {
            text = text.Remove(item.Index, item.Length);
        }

        var start = text.IndexOf("CROSS APPLY (SELECT ", text.IndexOf("rpt.fn_DatasetYearList(", StringComparison.Ordinal), StringComparison.Ordinal);
        var body = start + "CROSS APPLY (".Length;
        var end = text.IndexOf(") AS a", body, StringComparison.Ordinal);
        var from = text.IndexOf("FROM rpt.[", body, StringComparison.Ordinal);

        // The blocks and "has a value" are made from the row of the view itself, before any join of the source.
        var rest = text[from..end];
        var view = Regex.Match(rest, @"^FROM (rpt\.\[[^\]]+\]) AS w", RegexOptions.None, Limit);
        var has = Regex.Match(rest, @"CROSS APPLY \(SELECT (?:(?!CROSS APPLY).)*? AS HasMonth,.*? AS HasShared\) AS h", RegexOptions.Singleline, Limit);
        if (!view.Success || !has.Success)
        {
            throw new InvalidOperationException("the text of the year source is not as expected");
        }

        rest = rest.Replace(has.Value, "CROSS APPLY (SELECT w.HasMonth, w.HasShared) AS h", StringComparison.Ordinal)[view.Length..];
        return text[..body] + "SELECT z.*, " + string.Join(", ", taken) + " FROM (" + text[body..from].TrimEnd() + ", " + string.Join(", ", blocks)
               + $"\nFROM (SELECT w.*, h.HasMonth, h.HasShared, {string.Join(", ", packs)}\nFROM {view.Groups[1].Value} AS w {has.Value}) AS w" + rest + ") AS z" + text[end..];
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
