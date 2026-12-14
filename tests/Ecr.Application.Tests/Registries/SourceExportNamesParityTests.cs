using System.Text.RegularExpressions;
using Ecr.Application.Registries;
using Ecr.Application.Tests.Registries.Oracle;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>
/// ✎ no-hardcode-templates (AC-1, AC-2; DESIGN §4): загальний розв'язувач імен <see cref="SourceExportNames"/> над ДАНИМИ
/// рядків (<c>ExportName</c>/<c>ExportAliases</c>, які міграція NH01 заповнює одноразово) дає те саме, що колишнє
/// відображення HSE400 (оракул <see cref="LegacyHse400Oracle"/>), — на всіх шести таблицях копії live і на синтетичних
/// таблицях із кожним особливим правилом (V2/_V2, маса, тінь, HMB, C6).
/// </summary>
public sealed partial class SourceExportNamesParityTests
{
    /// <summary>Таблиці з усіма особливими правилами, яких може не бути в live.</summary>
    private static readonly Dictionary<string, IReadOnlyList<string>> Synthetic = new(StringComparer.Ordinal)
    {
        ["XX_HMB"] =
        [
            "Density_20", "F_Density_20", "C1_C5", "C1_C5_mass", "F_C1_C5", "C6_C10", "C6_1_mass", "EMercaptan_mass",
            "F_EMercaptanV2_mass", "TotalSulphurContentWithoutH2S", "MercaptanSulphurContent", "F_MercaptanSulphurContent",
            "X_0", "F_X_0_20",
        ],
        ["YY_HMB"] = ["EMercaptan_mass", "F_EMercaptan_mass", "C6_1", "F_C6_1_mass", "MercaptanSulphurContent"],
        ["ZZ_Internal"] = ["H2S", "F_H2S", "C12_C19", "F_C12_C19", "C6_C10_mass", "F_C6_1_mass", "F_Only"],
    };

    public static TheoryData<string> Tables()
    {
        var data = new TheoryData<string>();
        foreach (var table in LegacyExportNames.LiveRows().Keys.Concat(Synthetic.Keys))
        {
            data.Add(table);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Tables))]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Acceptance", "AC-2")]
    public void Розв_язувач_над_даними_рядків_дає_те_саме_що_колишнє_відображення(string table)
    {
        var keys = RowsOf(table);
        var rows = LegacyExportNames.For(table, keys);
        var raw = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
        {
            [table] = LegacyHse400Oracle.RawIndicators(table, keys),
        };

        var random = new Random(1412);
        var subsets = new List<HashSet<string>> { keys.ToHashSet(StringComparer.Ordinal) };
        subsets.AddRange(keys.Select(k => new HashSet<string>([k], StringComparer.Ordinal)));
        subsets.AddRange(keys.Select(k => keys.Where(x => x != k).ToHashSet(StringComparer.Ordinal)));
        for (var i = 0; i < 300; i++)
        {
            var share = random.NextDouble();
            subsets.Add(keys.Where(_ => random.NextDouble() < share).ToHashSet(StringComparer.Ordinal));
        }

        var checkedNames = 0;
        foreach (var present in subsets)
        {
            // Значення = номер рядка: видно, ЯКИЙ рядок дав показник, а не лише що показник є.
            var values = keys.Select((k, i) => (k, v: (decimal)(i + 1)))
                .Where(x => present.Contains(x.k))
                .ToDictionary(x => x.k, x => x.v, StringComparer.OrdinalIgnoreCase);

            var expected = LegacyHse400Oracle.ToCompositionRows(
                    keys.Where(present.Contains).Select(k => new OracleCell(2026, 3, table, k, values[k])), raw)
                .ToDictionary(r => r.Indicator, r => r.Value, StringComparer.Ordinal);
            var actual = SourceExportNames.Resolve(rows, values);

            Assert.Equal(
                expected.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}={x.Value}"),
                actual.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}={x.Value}"));
            checkedNames += expected.Count;
        }

        Assert.True(checkedNames > keys.Count, $"{table}: паритет нічого не перевірив.");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Acceptance", "AC-1")]
    public void Особливі_правила_справді_представлені_даними_а_не_збігом()
    {
        // ⛔ Самоперевірка: синтетичні таблиці мусять вимагати і ExportName, і тінь "", і псевдоніми — інакше паритет вище
        // зелений лише тому, що нічого особливого не трапилось.
        var rows = Synthetic.SelectMany(t => LegacyExportNames.For(t.Key, t.Value)).ToList();
        Assert.Contains(rows, r => r.ExportName == "Density20");
        Assert.Contains(rows, r => r.ExportName == LegacyExportNames.NotExported);
        Assert.Contains(rows, r => r.ExportName == "H2S_V2");
        Assert.Contains(rows, r => r.Aliases.ContainsKey("EMercaptan_mass"));
        Assert.Contains(rows, r => r.Aliases.ContainsKey("MercaptanSulphurContent"));
        Assert.Contains(rows, r => r.Aliases.ContainsKey("C6_C10_mass"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Acceptance", "AC-1")]
    public void Міграція_заповнює_рядки_live_рівно_виводом_генератора()
    {
        var expected = LegacyExportNames.LiveRows()
            .SelectMany(t => LegacyExportNames.For(t.Key, t.Value).Select(r => (Table: t.Key, Row: r)))
            .Where(x => x.Row.ExportName is not null || x.Row.Aliases.Count > 0)
            .Select(x => Line(x.Table, x.Row.RowKey, x.Row.ExportName, Json(x.Row.Aliases)))
            .Order(StringComparer.Ordinal)
            .ToList();

        var path = Path.Combine(LegacyExportNames.Root(), "src", "Ecr.Infrastructure", "Persistence", "Migrations",
            "NH01ExportNamesData.cs");
        var actual = DataRow().Matches(File.ReadAllText(path))
            .Select(m => Line(m.Groups["t"].Value, m.Groups["k"].Value, Sql(m.Groups["n"].Value), Sql(m.Groups["a"].Value)))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(expected.Count > 100, "Генератор дав підозріло мало рядків.");
        Assert.Equal(expected, actual);
    }

    private static IReadOnlyList<string> RowsOf(string table)
        => Synthetic.TryGetValue(table, out var rows) ? rows : LegacyExportNames.LiveRows()[table];

    private static string Line(string table, string key, string? name, string? aliases)
        => $"{table}|{key}|{name ?? "<null>"}|{aliases ?? "<null>"}";

    private static string? Json(IReadOnlyDictionary<string, int> aliases)
        => aliases.Count == 0
            ? null
            : System.Text.Json.JsonSerializer.Serialize(new SortedDictionary<string, int>(aliases.ToDictionary(), StringComparer.Ordinal));

    /// <summary>Літерал SQL <c>N'…'</c> → текст; <c>NULL</c> → <c>null</c>.</summary>
    private static string? Sql(string literal)
        => literal == "NULL" ? null : literal[2..^1].Replace("''", "'", StringComparison.Ordinal);

    [GeneratedRegex(@"\(N'(?<t>[^']+)', N'(?<k>[^']+)', (?<n>NULL|N'(?:[^']|'')*'), (?<a>NULL|N'(?:[^']|'')*')\)")]
    private static partial Regex DataRow();
}
