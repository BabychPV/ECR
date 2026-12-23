using Ecr.Domain.Enums;

namespace Ecr.Domain.Entities.Configuration;

/// <summary>
/// ✎ no-hardcode-templates PR11 (людина 14.12: «надалі ми не маємо мати хардкоду»): розрахункові рядки таблиці «місяці в
/// колонках» (HSE400 і будь-який інший шаблон тієї ж форми) — це ДАНІ шаблону: роль рядка <see cref="RowDef.CalculationRole"/>.
/// Доти код знав префікс ключа рядка (<c>F_</c>) і ім'я цілі правила «нульова молекулярна вага».
/// </summary>
/// <remarks>
/// <para>
/// ✎ огляд L #1286: роль — окреме поле, а не <see cref="RowDef.IsReadOnly"/>: рядок вводу, заблокований адміністратором, лишається
/// вводом (його значення не замінюються результатом і не зникають). Міграція <c>NH11_RowCalculationRole</c> перенесла колишнє
/// правило коду в дані один раз (рядки з колишнім префіксом — <see cref="RowCalculationRole.Calculated"/>, колишня ціль
/// правила нуля — <see cref="RowCalculationRole.CalculatedZeroesTable"/>).
/// </para>
/// <para>
/// integ-source-doc-reader-generic: the formula <c>&lt;ns&gt;_&lt;table&gt;_&lt;X&gt;</c> of the month-column module addresses the
/// calculated row whose key is <c>X</c>, otherwise the single calculated row whose <see cref="RowDef.CalculationTarget"/> is
/// <c>X</c> (template data; before, the code derived it from the key: the key without its first <c>_</c> segment). Two rows with
/// the same target are ambiguous: the short name addresses neither of them (only the full key), not "whoever came first"
/// (<see cref="Targets"/>). Migration <c>SD01_SourceReaderConfig</c> moved the former rule into the data once.
/// </para>
/// </remarks>
public static class MonthColumnCalculatedRows
{
    /// <summary>Ключі розрахункових рядків таблиці (без регістру); таблиця іншої розкладки — порожньо.</summary>
    /// <param name="table">Опис таблиці з рядками.</param>
    public static IReadOnlySet<string> KeysOf(TableDef table) => KeysOf(table, includeOnly: null);

    /// <summary>Ключі рядків-«запобіжників» (<see cref="RowCalculationRole.CalculatedZeroesTable"/>) таблиці.</summary>
    /// <param name="table">Опис таблиці з рядками.</param>
    public static IReadOnlySet<string> ZeroesTableKeysOf(TableDef table) => KeysOf(table, RowCalculationRole.CalculatedZeroesTable);

    /// <summary>Чи роль означає розрахунковий рядок.</summary>
    /// <param name="role">Роль рядка.</param>
    public static bool IsCalculated(RowCalculationRole role) => role != RowCalculationRole.None;

    /// <summary>Calculated rows of the table: key → configured short target (<c>null</c> - none); another layout - empty.</summary>
    /// <param name="table">Table definition with rows.</param>
    public static Dictionary<string, string?> TargetsOf(TableDef table)
    {
        ArgumentNullException.ThrowIfNull(table);

        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (table.LayoutKind != TableLayoutKind.MonthsInColumns)
        {
            return result;
        }

        foreach (var row in table.Rows.Where(r => !r.IsDeleted && IsCalculated(r.CalculationRole)))
        {
            result.TryAdd(row.RowKeyValue, row.CalculationTarget);
        }

        return result;
    }

    /// <summary>
    /// Formula target → calculated row key: every full key, plus the configured <see cref="RowDef.CalculationTarget"/> when it is
    /// unambiguous and is not the full key of another row.
    /// </summary>
    /// <param name="calculatedRows">Calculated rows: key and configured target.</param>
    public static Dictionary<string, string> Targets(IEnumerable<(string Key, string? Target)> calculatedRows)
    {
        ArgumentNullException.ThrowIfNull(calculatedRows);

        var rows = calculatedRows.DistinctBy(r => r.Key, StringComparer.OrdinalIgnoreCase).ToList();
        var targets = rows.ToDictionary(r => r.Key, r => r.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var group in rows
                     .Where(r => !string.IsNullOrWhiteSpace(r.Target))
                     .GroupBy(r => r.Target!, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() == 1 && !targets.ContainsKey(group.Key))
            {
                targets[group.Key] = group.Single().Key;
            }
        }

        return targets;
    }

    /// <summary>
    /// Calculated rows that no short formula name fills: no target, or a target that does not lead to the row (shared with another
    /// row, or the full key of another row). A row whose target is its own full key is addressed: that is how the author says that
    /// the formulas use the full key.
    /// </summary>
    /// <param name="calculatedRows">Calculated rows: key and configured target.</param>
    public static IReadOnlyList<string> NotAddressed(IReadOnlyCollection<(string Key, string? Target)> calculatedRows)
    {
        var targets = Targets(calculatedRows);
        return
        [
            .. calculatedRows
                .Where(r => string.IsNullOrWhiteSpace(r.Target)
                            || !string.Equals(targets.GetValueOrDefault(r.Target), r.Key, StringComparison.OrdinalIgnoreCase))
                .Select(r => r.Key)
                .Order(StringComparer.Ordinal),
        ];
    }

    private static HashSet<string> KeysOf(TableDef table, RowCalculationRole? includeOnly)
    {
        ArgumentNullException.ThrowIfNull(table);

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (table.LayoutKind != TableLayoutKind.MonthsInColumns)
        {
            return keys;
        }

        foreach (var row in table.Rows)
        {
            if (!row.IsDeleted && (includeOnly is { } only ? row.CalculationRole == only : IsCalculated(row.CalculationRole)))
            {
                keys.Add(row.RowKeyValue);
            }
        }

        return keys;
    }
}
