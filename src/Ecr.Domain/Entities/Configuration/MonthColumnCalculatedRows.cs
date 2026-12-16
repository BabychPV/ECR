using Ecr.Domain.Enums;

namespace Ecr.Domain.Entities.Configuration;

/// <summary>
/// ✎ no-hardcode-templates PR11 (людина 14.12: «надалі ми не маємо мати хардкоду»): розрахункові рядки таблиці «місяці в
/// колонках» (HSE400 і будь-який інший шаблон тієї ж форми) — це ДАНІ шаблону: живі рядки, позначені в шаблоні «лише для
/// читання» (<see cref="RowDef.IsReadOnly"/>). Доти код знав префікс ключа рядка (<c>F_</c>).
/// </summary>
/// <remarks>
/// <para>
/// Паритет на живих даних (EcrLandUi, 16.12, SELECT): у кожній таблиці з місячними колонками рядок «лише для читання» ⇔ ключ
/// із колишнім префіксом — 0 винятків в обидва боки (6 таблиць складу, усі версії).
/// </para>
/// <para>
/// Ціль формули модуля місячних колонок <c>&lt;простір&gt;_&lt;таблиця&gt;_&lt;X&gt;</c> — розрахунковий рядок, чия
/// <see cref="TargetName"/> дорівнює <c>X</c>: ключ без першого сегмента до <c>_</c> (сегмент — довільний, його значення код
/// не знає) або сам ключ, якщо <c>_</c> у ньому немає.
/// </para>
/// </remarks>
public static class MonthColumnCalculatedRows
{
    /// <summary>Ключі розрахункових рядків таблиці (без регістру); таблиця іншої розкладки — порожньо.</summary>
    /// <param name="table">Опис таблиці з рядками.</param>
    public static IReadOnlySet<string> KeysOf(TableDef table)
    {
        ArgumentNullException.ThrowIfNull(table);

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (table.LayoutKind != TableLayoutKind.MonthsInColumns)
        {
            return keys;
        }

        foreach (var row in table.Rows)
        {
            if (!row.IsDeleted && row.IsReadOnly)
            {
                keys.Add(row.RowKeyValue);
            }
        }

        return keys;
    }

    /// <summary>Ім'я цілі формули для розрахункового рядка: ключ без першого сегмента до <c>_</c>, або сам ключ.</summary>
    /// <param name="rowKey">Ключ розрахункового рядка.</param>
    public static string TargetName(string rowKey)
    {
        ArgumentNullException.ThrowIfNull(rowKey);

        var cut = rowKey.IndexOf('_', StringComparison.Ordinal);
        return cut > 0 && cut < rowKey.Length - 1 ? rowKey[(cut + 1)..] : rowKey;
    }
}
