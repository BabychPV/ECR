using Ecr.Application.Documents.FormulaOverride;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>
/// ✎ D-461: що стає з ручними значеннями замість формул при переносі документа на іншу версію шаблону.
/// </summary>
/// <remarks>
/// ⚠ Правило (рішення людини 30.10): ручне значення на формулі, що в ЦІЛЬОВІЙ версії і далі дозволяє ручне значення,
/// переїжджає як ручне (позначка йде за колонкою разом зі значенням, <c>DocumentVersionMigrationStore</c>); інакше —
/// <c>OverrideLost</c> у звіті сухого прогону, і при застосуванні позначка знімається, а комірка знову стає обчисленою
/// (перерахунок проєкту рахує її за формулою; журнал — <c>FormulaRestored</c> з причиною «Version migration»).
/// <para>
/// ⚠ Це НЕ <c>dataLoss</c> і перенос не блокує: значення не зникає без сліду, його замінює формула нової версії.
/// </para>
/// </remarks>
public static class FormulaOverrideMigration
{
    /// <summary>Причина рядків журналу, коли перенос повертає формулу.</summary>
    public const string Reason = "Version migration";

    /// <summary>
    /// ✎ Аудит 31.10 (F2): причина рядка журналу, коли в цільовій версії комірку більше не рахує жодна формула —
    /// позначка знімається, а значення лишається ЗВИЧАЙНИМ введеним (<c>IsCalculated = 0</c>).
    /// </summary>
    public const string UnformulatedReason = "Version migration: no formula";

    /// <summary>Вид пункту звіту.</summary>
    public const string ItemKind = "OverrideLost";

    /// <summary>
    /// Позначки, що НЕ переживуть перенос (формула цільової версії не дозволяє ручне значення, або колонки немає).
    /// </summary>
    /// <param name="marks">Позначки проєкту.</param>
    /// <param name="targetColumnOf">Колонка цільової версії для колонки позначки; <c>null</c> — відповідника немає.</param>
    /// <param name="target">Знімок цільової версії.</param>
    /// <param name="fillers">What fills these columns of the target version besides formulas; <c>null</c> - nothing.</param>
    public static List<ProjectFormulaOverride> Lost(
        IReadOnlyList<ProjectFormulaOverride> marks,
        Func<int, int?> targetColumnOf,
        TemplateVersionSnapshot target,
        ColumnFillers? fillers = null)
    {
        ArgumentNullException.ThrowIfNull(marks);
        ArgumentNullException.ThrowIfNull(targetColumnOf);
        ArgumentNullException.ThrowIfNull(target);

        var policies = new Dictionary<int, FormulaOverridePolicy>();
        var totals = new Dictionary<int, Func<string, int, bool>>();
        var tables = target.Sheets.SelectMany(s => s.Tables).ToDictionary(t => t.Id);

        // The total of a row fills the cell of a computed column, and it knows no manual values.
        bool TotalOf(TableDef table, ProjectFormulaOverride mark, ColumnDef column)
        {
            if (!totals.TryGetValue(table.Id, out var writes))
            {
                totals[table.Id] = writes = Recalculation.FormulaOutputs.TotalsOfRows(table);
            }

            return column.IsComputed && writes(mark.RowKey, column.Id);
        }

        var lost = new List<ProjectFormulaOverride>();

        foreach (var mark in marks)
        {
            if (targetColumnOf(mark.Address.ColumnDefId) is not { } columnId
                || !target.ColumnsById.TryGetValue(columnId, out var column)
                || !tables.TryGetValue(column.TableDefId, out var table))
            {
                lost.Add(mark);
                continue;
            }

            // P61: the number of a methodology is shown in place of the typed one. A rollup never writes over it.
            if (fillers?.Results.Contains(columnId) == true)
            {
                lost.Add(mark);
                continue;
            }

            if (!policies.TryGetValue(table.Id, out var policy))
            {
                policies[table.Id] = policy = FormulaOverridePolicy.For(table);
            }

            // ✎ D-603: ручне значення замість PI переїжджає з видом і прив'язкою як є (рядок позначки лише міняє колонку):
            // дозвіл — властивість прив'язки, а не формули. Втрачається лише там, де ціль рахує формула.
            if (mark.SourceKind == Domain.Entities.Documents.CellOverrideSourceKind.Pi)
            {
                // P61: a computed column no formula fills replaces nothing, so the number a person typed stays with its mark.
                if (policy.FormulaOf(mark.RowKey, column) is not null || TotalOf(table, mark, column))
                {
                    lost.Add(mark);
                }

                continue;
            }

            // ✎ Аудит 31.10 (F2): комірку в цільовій версії не рахує жодна формула — це не втрата ручного значення, а
            // звичайне введене значення (<see cref="Unformulated"/>); повертати їй <c>IsCalculated = 1</c> не можна.
            // P61: in a computed column too: there the mark stays as it is, with its reason and its author.
            if (policy.FormulaOf(mark.RowKey, column) is null && !TotalOf(table, mark, column))
            {
                continue;
            }

            if (!policy.Allows(mark.RowKey, column))
            {
                lost.Add(mark);
            }
        }

        return lost;
    }

    /// <summary>
    /// ✎ Аудит 31.10 (F2): позначки, чию комірку в ЦІЛЬОВІЙ версії не рахує жодна формула (колонка вводу без формули
    /// колонки чи комірки). Позначка знімається, значення лишається звичайним введеним (<c>IsCalculated = 0</c>);
    /// журнал — причина <see cref="UnformulatedReason"/>. Не <c>OverrideLost</c>: значення не замінює формула.
    /// </summary>
    /// <param name="marks">Позначки проєкту.</param>
    /// <param name="targetColumnOf">Колонка цільової версії для колонки позначки; <c>null</c> — відповідника немає.</param>
    /// <param name="target">Знімок цільової версії.</param>
    public static List<ProjectFormulaOverride> Unformulated(
        IReadOnlyList<ProjectFormulaOverride> marks,
        Func<int, int?> targetColumnOf,
        TemplateVersionSnapshot target)
    {
        ArgumentNullException.ThrowIfNull(marks);
        ArgumentNullException.ThrowIfNull(targetColumnOf);
        ArgumentNullException.ThrowIfNull(target);

        var policies = new Dictionary<int, FormulaOverridePolicy>();
        var tables = target.Sheets.SelectMany(s => s.Tables).ToDictionary(t => t.Id);
        var result = new List<ProjectFormulaOverride>();

        foreach (var mark in marks)
        {
            // ✎ D-603: позначка PI — не «формула, якої вже немає»: її значення не стає звичайним введеним.
            if (mark.SourceKind == Domain.Entities.Documents.CellOverrideSourceKind.Pi
                || targetColumnOf(mark.Address.ColumnDefId) is not { } columnId
                || !target.ColumnsById.TryGetValue(columnId, out var column)
                || column.IsComputed
                || !tables.TryGetValue(column.TableDefId, out var table))
            {
                continue;
            }

            if (!policies.TryGetValue(table.Id, out var policy))
            {
                policies[table.Id] = policy = FormulaOverridePolicy.For(table);
            }

            if (policy.FormulaOf(mark.RowKey, column) is null)
            {
                result.Add(mark);
            }
        }

        return result;
    }

    /// <summary>Пункти звіту: по одному на колонку вихідної версії (шлях <c>SHEET.TABLE.COLUMN</c>) з кількістю.</summary>
    public static IEnumerable<VersionMigrationItem> Items(
        IReadOnlyList<ProjectFormulaOverride> lost, TemplateVersionSnapshot source)
    {
        ArgumentNullException.ThrowIfNull(lost);
        ArgumentNullException.ThrowIfNull(source);

        foreach (var group in lost.GroupBy(m => m.Address.ColumnDefId).OrderBy(g => g.Key))
        {
            var path = source.ColumnsById.TryGetValue(group.Key, out var column)
                ? PathOf(source, column)
                : group.Key.ToString(System.Globalization.CultureInfo.InvariantCulture);
            yield return new VersionMigrationItem(path, ItemKind, ChangeClass.Presentation, group.LongCount());
        }
    }

    /// <summary>Kind of the item: numbers typed over a formula that the year sheet will not show.</summary>
    public const string NotOnYearSheetKind = "TypedNotOnYearSheet";

    /// <summary>
    /// P61: a year sheet shows a column without a month once, from the first month of the year, and nothing brings a marked number there. One typed in a later
    /// month stays where it is, unseen, so the person learns it before the move. The same number typed in the first month too is shown.
    /// </summary>
    /// <param name="kept">The marks that stay.</param>
    /// <param name="columnMap">Column of the source version to the one of the target.</param>
    /// <param name="target">Target version.</param>
    /// <param name="periodKeys">Months of the project.</param>
    /// <param name="source">Source version.</param>
    /// <param name="kind">Kind of the periods of the project; <c>null</c> - months.</param>
    public static IEnumerable<VersionMigrationItem> NotOnYearSheet(
        IReadOnlyList<ProjectFormulaOverride> kept, IReadOnlyDictionary<int, int> columnMap, TemplateVersionSnapshot target,
        IReadOnlyList<int> periodKeys, TemplateVersionSnapshot source, Domain.Enums.PeriodKind? kind = null)
    {
        ArgumentNullException.ThrowIfNull(kept);
        ArgumentNullException.ThrowIfNull(columnMap);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(source);

        var first = periodKeys.GroupBy(p => p / 100).ToDictionary(g => g.Key, g => g.Min());
        var shared = kept
            .Select(m => (Mark: m, Column: columnMap.TryGetValue(m.Address.ColumnDefId, out var mapped) ? mapped : m.Address.ColumnDefId))
            .Where(m => target.ColumnsById.TryGetValue(m.Column, out var column) && !column.IsMonthColumn)
            .ToList();
        bool IsFirst(ProjectFormulaOverride m) => first.GetValueOrDefault(m.Address.PeriodKey.Value / 100) == m.Address.PeriodKey.Value;
        var shown = shared.Where(m => IsFirst(m.Mark))
            .Select(m => (m.Mark.DocumentId, m.Mark.RowKey, m.Column, m.Mark.Address.PeriodKey.Value / 100, m.Mark.Value)).ToHashSet();
        return shared
            .Where(m => !IsFirst(m.Mark)
                        && !shown.Contains((m.Mark.DocumentId, m.Mark.RowKey, m.Column, m.Mark.Address.PeriodKey.Value / 100, m.Mark.Value)))
            .GroupBy(m => m.Column).OrderBy(g => g.Key)
            .Select(g => new VersionMigrationItem(
                source.ColumnsById.TryGetValue(g.First().Mark.Address.ColumnDefId, out var column) ? PathOf(source, column) : PathOf(target, target.ColumnsById[g.Key]),
                NotOnYearSheetKind, ChangeClass.Presentation, g.LongCount(),
                NewValue: Permits.Validity.PermitMonthCoverage.DescribePeriods(g.Select(m => m.Mark.Address.PeriodKey.Value).Distinct().Order(), kind)));
    }

    /// <summary>Path of a column by codes, <c>SHEET.TABLE.COLUMN</c>.</summary>
    internal static string PathOf(TemplateVersionSnapshot snapshot, ColumnDef column)
    {
        foreach (var sheet in snapshot.Sheets)
        {
            if (sheet.Tables.FirstOrDefault(t => t.Id == column.TableDefId) is { } table)
            {
                return $"{sheet.Code}.{table.Code}.{column.Code}";
            }
        }

        return column.Code;
    }
}
