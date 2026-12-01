// src/Ecr.Application/Documents/MonthInputColumns.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Documents;

/// <summary>
/// ✎ missing-input month alias (b769ec536) + integ-ux-inspector-textsize-required A6b: ОДИН розв'язувач «аргумент / поле
/// скрипта річної розкладки → колонка місяця періоду». Ним користуються і причини «Missing input»
/// (<see cref="CalculationRejectionReasons"/>), і виведені обов'язкові входи (<c>MethodologyRequiredInputs.DerivedColumnsAsync</c>:
/// перелік при відкритті, «Перевірити», подання) — тож Issues, сітка й 422 подання називають ту саму комірку.
/// </summary>
internal static class MonthInputColumns
{
    /// <summary>
    /// Колонка місяця <paramref name="month"/> для коду, якого серед колонок немає: спершу псевдонім місячного входу версії
    /// (<c>cfg.MonthInputAlias</c>, як <c>CalculationInputBuilder</c>), потім колонка <c>&lt;код&gt;_M&lt;mm&gt;</c> з прив'язкою
    /// до того ж місяця (як <c>ScriptRuntime</c>, §13.2); інакше <c>null</c>.
    /// </summary>
    /// <param name="snapshot">Знімок версії шаблону (псевдоніми); <c>null</c> — лише правило суфікса.</param>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="argument">Код аргументу/поля.</param>
    /// <param name="month">Місяць періоду 1..12; інше — <c>null</c>.</param>
    /// <param name="byCode">Колонки таблиці за кодом (без урахування регістру).</param>
    public static ColumnDef? Resolve(
        TemplateVersionSnapshot? snapshot,
        int tableDefId,
        string argument,
        int month,
        IReadOnlyDictionary<string, ColumnDef> byCode)
    {
        ArgumentNullException.ThrowIfNull(byCode);
        if (month is < 1 or > 12)
        {
            return null;
        }

        if (snapshot is not null)
        {
            foreach (var alias in snapshot.MonthInputAliasesFor(tableDefId, month))
            {
                if (string.Equals(alias.Alias, argument, StringComparison.OrdinalIgnoreCase)
                    && byCode.Values.FirstOrDefault(c => c.Id == alias.ColumnDefId) is { } aliased)
                {
                    return aliased;
                }
            }
        }

        return byCode.TryGetValue(
                   argument + "_M" + month.ToString("00", System.Globalization.CultureInfo.InvariantCulture),
                   out var suffixed)
               && suffixed is { IsMonthColumn: true }
               && suffixed.MonthNumber == month
            ? suffixed
            : null;
    }
}
