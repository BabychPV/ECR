using System.Text.Json;
using Ecr.Application.Registries;

namespace Ecr.Application.Tests.Registries.Oracle;

/// <summary>
/// ✎ no-hardcode-templates (DESIGN §4): ОДНОРАЗОВИЙ генератор даних — колишні правила імен HSE400 (оракул
/// <see cref="LegacyHse400Oracle"/>) переводить у <c>RowDef.ExportName</c>/<c>ExportAliases</c> рядків таблиці. Його вивід для
/// рядків копії live закомічено в міграцію; тест звіряє міграцію з ним, а розв'язувач — з оракулом.
/// </summary>
internal static class LegacyExportNames
{
    /// <summary>Ім'я «немає показника» для рядка-тіні (його ім'я дає власний рядок <c>…_mass</c>).</summary>
    public const string NotExported = "";

    /// <summary>Рядки таблиці з назвами для розрахунків за колишніми правилами.</summary>
    /// <param name="table">Код таблиці.</param>
    /// <param name="rowKeys">Ключі рядків у порядку відображення.</param>
    public static IReadOnlyList<SourceExportRow> For(string table, IReadOnlyList<string> rowKeys)
    {
        var raw = LegacyHse400Oracle.RawIndicators(table, rowKeys);
        var known = new HashSet<string>(raw.Values, StringComparer.OrdinalIgnoreCase);

        // Показник кожного рядка без умовних правил (HMB, C6): канонічне ім'я, маса, тінь.
        var indicator = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in rowKeys)
        {
            var name = raw[key];
            var canonical = LegacyHse400Oracle.Canonical(name);
            if (LegacyHse400Oracle.MassAliases.Contains(canonical, StringComparer.OrdinalIgnoreCase))
            {
                canonical = known.Contains(name + "_mass") ? NotExported : canonical + "_mass";
            }

            indicator[key] = canonical;
        }

        var aliases = rowKeys.ToDictionary(k => k, _ => new Dictionary<string, int>(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);

        // Ім'я target береться лише з рядків, чий показник — один із sources (у цьому порядку імен, далі — рядків).
        void Alias(string target, params string[] sources)
        {
            var priority = 0;
            foreach (var source in sources)
            {
                foreach (var key in rowKeys.Where(k => string.Equals(indicator[k], source, StringComparison.OrdinalIgnoreCase)))
                {
                    aliases[key][target] = ++priority;
                }
            }
        }

        var hmb = table.Contains("HMB", StringComparison.OrdinalIgnoreCase);
        if (hmb && known.Contains("EMercaptan_mass"))
        {
            Alias("EMercaptan_mass", "EMercaptanV2_mass");
            if (!aliases.Values.Any(a => a.ContainsKey("EMercaptan_mass")))
            {
                // Без рядка V2 колишні правила прибирали ім'я зовсім.
                foreach (var key in rowKeys.Where(k => string.Equals(indicator[k], "EMercaptan_mass", StringComparison.OrdinalIgnoreCase)))
                {
                    indicator[key] = NotExported;
                }
            }
        }

        if (hmb && rowKeys.Any(k => string.Equals(indicator[k], "TotalSulphurContentWithoutH2S", StringComparison.OrdinalIgnoreCase)))
        {
            Alias("MercaptanSulphurContent", "TotalSulphurContentWithoutH2S", "MercaptanSulphurContent");
        }

        if (rowKeys.Any(k => string.Equals(indicator[k], "C6_1_mass", StringComparison.OrdinalIgnoreCase)))
        {
            Alias("C6_C10_mass", "C6_C10_mass", "C6_1_mass");
        }

        return rowKeys
            .Select(k => new SourceExportRow(
                k,
                string.Equals(indicator[k], k, StringComparison.Ordinal) ? null : indicator[k],
                aliases[k]))
            .ToList();
    }

    /// <summary>Рядки шести таблиць копії live (фікстура <c>hse400-rows-live.json</c>).</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> LiveRows()
    {
        var path = Path.Combine(Root(), "tests", "Ecr.Application.Tests", "Registries", "Oracle", "hse400-rows-live.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("tables").EnumerateObject()
            .ToDictionary(
                t => t.Name,
                t => (IReadOnlyList<string>)t.Value.EnumerateArray().Select(e => e.GetString()!).ToList(),
                StringComparer.Ordinal);
    }

    /// <summary>Корінь репозиторію (каталог із <c>src/</c>).</summary>
    public static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "src")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Не знайдено кореня репозиторію.");
    }
}
