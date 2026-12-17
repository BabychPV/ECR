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
/// Ціль формули модуля місячних колонок <c>&lt;простір&gt;_&lt;таблиця&gt;_&lt;X&gt;</c> — розрахунковий рядок із ключем
/// <c>X</c>, а якщо такого немає — єдиний розрахунковий рядок, чия <see cref="TargetName"/> дорівнює <c>X</c> (ключ без першого
/// сегмента до <c>_</c>). Два рядки з однаковою ціллю (<c>F_X</c>, <c>G_X</c>) — ціль неоднозначна: коротке ім'я не
/// адресує жоден із них (лише повний ключ), а не «перший, хто встиг» (<see cref="Targets"/>).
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

    /// <summary>
    /// Словник «ціль формули → ключ розрахункового рядка» для набору ключів: кожен повний ключ, плюс <see cref="TargetName"/>, якщо
    /// вона однозначна і не збігається з повним ключем іншого рядка.
    /// </summary>
    /// <param name="calculatedRowKeys">Ключі розрахункових рядків.</param>
    public static Dictionary<string, string> Targets(IEnumerable<string> calculatedRowKeys)
    {
        ArgumentNullException.ThrowIfNull(calculatedRowKeys);

        var keys = calculatedRowKeys.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var targets = keys.ToDictionary(k => k, k => k, StringComparer.OrdinalIgnoreCase);
        foreach (var group in keys.GroupBy(TargetName, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() == 1 && !targets.ContainsKey(group.Key))
            {
                targets[group.Key] = group.Single();
            }
        }

        return targets;
    }

    /// <summary>Ім'я цілі формули для розрахункового рядка: ключ без першого сегмента до <c>_</c>, або сам ключ.</summary>
    /// <param name="rowKey">Ключ розрахункового рядка.</param>
    public static string TargetName(string rowKey)
    {
        ArgumentNullException.ThrowIfNull(rowKey);

        var cut = rowKey.IndexOf('_', StringComparison.Ordinal);
        return cut > 0 && cut < rowKey.Length - 1 ? rowKey[(cut + 1)..] : rowKey;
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
