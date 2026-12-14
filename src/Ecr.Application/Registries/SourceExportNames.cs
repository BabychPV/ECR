namespace Ecr.Application.Registries;

/// <summary>Рядок таблиці документа-джерела з його «назвою для розрахунків».</summary>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="ExportName"><c>RowDef.ExportName</c>: <c>null</c> — ключ рядка, <c>""</c> — рядок не експортується.</param>
/// <param name="Aliases"><c>RowDef.ExportAliases</c>: імена, які рядок дає як запасне джерело, → пріоритет.</param>
public sealed record SourceExportRow(string RowKey, string? ExportName, IReadOnlyDictionary<string, int> Aliases);

/// <summary>
/// ✎ no-hardcode-templates (квіз 14.12 п. 1): імена показників документа-джерела з ДАНИХ шаблону (<c>RowDef.ExportName</c>,
/// <c>RowDef.ExportAliases</c>) — для будь-якого шаблону-джерела, без жодного коду шаблону, таблиці чи рядка в коді.
/// </summary>
/// <remarks>
/// Правила (DESIGN no-hardcode-templates §6):
/// <list type="number">
/// <item>рядок дає ім'я <c>ExportName ?? RowKey</c>; <c>""</c> — нічого не дає;</item>
/// <item>за збігу імен (без регістру) виграє перший за порядком рядок, що має значення;</item>
/// <item>ім'я, яке хоч один рядок таблиці оголошує псевдонімом, береться ЛИШЕ з псевдонімів: перший за пріоритетом (за рівного —
/// за порядком рядків) рядок зі значенням; жодного — імені немає.</item>
/// </list>
/// Оракул паритету — колишнє відображення HSE400 (тест <c>SourceExportNamesParityTests</c>).
/// </remarks>
public static class SourceExportNames
{
    /// <summary>Значення одного місяця таблиці → показники в іменах для розрахунків.</summary>
    /// <param name="rows">Рядки таблиці в порядку відображення.</param>
    /// <param name="values">Значення місяця: ключ рядка → значення (рядка без значення немає).</param>
    /// <returns>Показник → значення; ключі без регістру.</returns>
    public static IReadOnlyDictionary<string, decimal> Resolve(
        IReadOnlyList<SourceExportRow> rows, IReadOnlyDictionary<string, decimal> values)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(values);

        var aliased = new HashSet<string>(rows.SelectMany(r => r.Aliases.Keys), StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            var name = row.ExportName ?? row.RowKey;
            if (name.Length == 0 || aliased.Contains(name) || result.ContainsKey(name)
                || !values.TryGetValue(row.RowKey, out var value))
            {
                continue;
            }

            result[name] = value;
        }

        foreach (var name in aliased)
        {
            var source = rows
                .Select((row, index) => (row, index))
                .Where(x => x.row.Aliases.Any(a => string.Equals(a.Key, name, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(x => x.row.Aliases.First(a => string.Equals(a.Key, name, StringComparison.OrdinalIgnoreCase)).Value)
                .ThenBy(x => x.index)
                .Select(x => x.row.RowKey)
                .FirstOrDefault(values.ContainsKey);
            if (source is not null)
            {
                result[name] = values[source];
            }
        }

        return result;
    }

    /// <summary>Рядок-джерело з колонок <c>cfg.RowDef</c> (<c>ExportAliasesJson</c> — як його пише <c>RowDef.SetExportAliases</c>).</summary>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="exportName">Назва для розрахунків.</param>
    /// <param name="aliasesJson">Запасні імена JSON; непридатний — як «немає» (розрахунок не падає через конфігурацію).</param>
    public static SourceExportRow Row(string rowKey, string? exportName, string? aliasesJson)
    {
        IReadOnlyDictionary<string, int> aliases = NoAliases;
        if (!string.IsNullOrWhiteSpace(aliasesJson))
        {
            try
            {
                aliases = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(aliasesJson) is { Count: > 0 } map
                    ? new Dictionary<string, int>(map, StringComparer.Ordinal)
                    : NoAliases;
            }
            catch (System.Text.Json.JsonException)
            {
                aliases = NoAliases;
            }
        }

        return new SourceExportRow(rowKey, exportName, aliases);
    }

    private static readonly IReadOnlyDictionary<string, int> NoAliases = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>Усі імена, які таблиця може дати (для перевірки «показник існує»).</summary>
    /// <param name="rows">Рядки таблиці.</param>
    /// <returns>Імена без регістру.</returns>
    public static IReadOnlySet<string> Names(IEnumerable<SourceExportRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if ((row.ExportName ?? row.RowKey) is { Length: > 0 } name)
            {
                names.Add(name);
            }

            names.UnionWith(row.Aliases.Keys);
        }

        return names;
    }
}
