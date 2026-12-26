// src/Ecr.Application/Documents/MonthInputColumns.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Services;

namespace Ecr.Application.Documents;

/// <summary>
/// ✎ missing-input month alias (b769ec536) + integ-ux-inspector-textsize-required A6b: ОДИН розв'язувач «аргумент / поле
/// скрипта річної розкладки → колонка місяця періоду». Ним користуються і причини «Missing input»
/// (<see cref="CalculationRejectionReasons"/>), і виведені обов'язкові входи (<c>MethodologyRequiredInputs.DerivedColumnsAsync</c>:
/// перелік при відкритті, «Перевірити», подання) — тож Issues, сітка й 422 подання називають ту саму комірку.
/// </summary>
internal static class MonthInputColumns
{
    private static readonly MonthColumnNames Unlinked = new([], MonthColumnCodes.Default);

    /// <summary>
    /// The months of a period, from its dates: one of a month, three of a quarter. The number of the period is not a month: 2 is also the second
    /// quarter.
    /// </summary>
    /// <param name="bounds">Dates of the period.</param>
    public static List<int> MonthsOf(Ports.PeriodBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(bounds);
        return [.. Enumerable.Range(1, 12).Where(m => m >= bounds.PeriodStart.Month && m <= bounds.PeriodEnd.Month)];
    }

    /// <summary>
    /// Колонка місяця <paramref name="month"/> для коду, якого серед колонок немає, за спільним правилом
    /// <see cref="MonthColumnNames"/>: зв'язок шаблону (<c>cfg.MonthInputAlias</c>), а для імені й колонки без зв'язку — звичайний
    /// код місяця з прив'язкою до того ж місяця; інакше <c>null</c>.
    /// </summary>
    /// <param name="snapshot">Знімок версії шаблону (псевдоніми); <c>null</c> — лише звичайний код.</param>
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

        var names = snapshot is null ? Unlinked : MonthColumnNames.Of(snapshot, tableDefId);
        if (names.LinkedColumnOf(argument, month) is { } linked)
        {
            return byCode.Values.FirstOrDefault(c => c.Id == linked);
        }

        return names.UsualCodeOf(argument, month) is { } code
               && byCode.TryGetValue(code, out var usual)
               && usual is { IsMonthColumn: true }
               && usual.MonthNumber == month
               && !names.IsLinked(usual.Id)
            ? usual
            : null;
    }
}
