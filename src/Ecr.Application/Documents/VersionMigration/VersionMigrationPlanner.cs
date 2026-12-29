using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>Режим переносу документів на нову версію шаблону (ФВ-7.5).</summary>
public enum VersionMigrationMode
{
    /// <summary>
    /// Нова версія може додавати й прибирати структуру, але жодне введене
    /// значення не зникає і не змінює тлумачення. Інакше — відмова.
    /// </summary>
    Safe = 0,

    /// <summary>
    /// Нова версія відрізняється лише презентаційним шаром (підписи,
    /// порядок, формати, видимість). Будь-яка структурна різниця — відмова.
    /// </summary>
    Presentation = 1,
}

/// <summary>Скільки непорожніх значень лежить у колонці вихідної версії.</summary>
/// <param name="ColumnDefId">Колонка вихідної версії.</param>
/// <param name="RowDefId">Опис рядка, до якого прив'язаний рядок (<c>null</c> — рядок без опису).</param>
/// <param name="Values">Кількість непорожніх комірок.</param>
public sealed record VersionMigrationCellUsage(int ColumnDefId, int? RowDefId, long Values);

/// <summary>Одна відмінність між версіями, як її бачить перенос.</summary>
/// <param name="Path">Шлях за кодами: <c>SHEET.TABLE.COLUMN</c>, <c>SHEET.TABLE#ROW</c>, <c>header.CODE</c>.</param>
/// <param name="Kind">
/// <c>Added</c> — нове в цільовій версії; <c>Removed</c> — зникає без даних;
/// <c>Lost</c> — зникає разом із введеними значеннями; <c>Modified</c> —
/// змінюється тлумачення (тип, одиниця, довідник, обов'язковість);
/// <c>Presentation</c> — лише вигляд; <c>NumberWithoutFormula</c> — calculated numbers that go with their formula
/// (<paramref name="Values"/> of them, <paramref name="NewValue"/> names the months);
/// <c>TypedNotOnYearSheet</c> - numbers typed over a formula in months the year sheet does not show (counted and named the same way).
/// </param>
/// <param name="ChangeClass">Клас зміни (ФВ-7.3).</param>
/// <param name="Values">Скільки введених значень зачіпає відмінність.</param>
/// <param name="Field">Змінене поле для <c>Modified</c>/<c>Presentation</c>.</param>
/// <param name="OldValue">Було.</param>
/// <param name="NewValue">Стане.</param>
public sealed record VersionMigrationItem(
    string Path, string Kind, ChangeClass ChangeClass, long Values,
    string? Field = null, string? OldValue = null, string? NewValue = null);

/// <summary>A column only the target version has.</summary>
/// <param name="ColumnDefId">The column.</param>
/// <param name="SourceTableDefId">Its table in the SOURCE version.</param>
public sealed record VersionMigrationAddedColumn(int ColumnDefId, int SourceTableDefId);

/// <summary>
/// fx-common-column-added-mid-year: a non-month column, typed or calculated, the target version adds to a table both versions have. The
/// approvals made before the move don't cover it (<see cref="Security.LateColumnRule"/>).
/// </summary>
/// <param name="ColumnDefId">The column of the target version.</param>
/// <param name="SheetDefId">Its sheet in the target version.</param>
/// <param name="Path"><c>SHEET.TABLE.COLUMN</c>.</param>
public sealed record VersionMigrationLateColumn(int ColumnDefId, int SheetDefId, string Path);

/// <summary>Колонка вихідної версії → колонка й таблиця цільової.</summary>
public sealed record VersionMigrationColumn(int SourceColumnDefId, int TargetColumnDefId, int TargetTableDefId);

/// <summary>Рядок фіксованої таблиці, якого вихідна версія не мала: його треба завести в наявних екземплярах.</summary>
public sealed record VersionMigrationNewRow(int TargetTableDefId, int TargetRowDefId, string RowKey, int Ordinal);

/// <summary>План переносу: відповідності ідентифікаторів і звіт про наслідки.</summary>
/// <remarks>
/// ⚠ Відповідність — лише за КОДАМИ (аркуш, таблиця, колонка, ключ рядка,
/// поле шапки), ніколи за позицією: ідентифікатори в кожної версії свої, а
/// <c>Ordinal</c> — презентація (ФВ-7.2).
/// </remarks>
public sealed partial record VersionMigrationPlan(
    IReadOnlyDictionary<int, int> Sheets,
    IReadOnlyDictionary<int, int> Tables,
    IReadOnlyList<VersionMigrationColumn> Columns,
    IReadOnlyDictionary<int, int> Rows,
    IReadOnlyDictionary<int, int> HeaderFields,
    IReadOnlyList<VersionMigrationNewRow> NewRows,
    IReadOnlyList<VersionMigrationItem> Items,
    long TransferredValues,
    long LostValues,
    long GuardedValues,
    IReadOnlyList<string>? RenameConflicts = null,
    IReadOnlySet<int>? TouchedSourceSheetIds = null)
{
    /// <summary>
    /// LP-32: аркуші вихідної версії, які план ЗАЧІПАЄ так, що подане/затверджене на них переносити не можна: втрата чи
    /// видалення (аркуш, таблиця, колонка, рядок), зміна тлумачення (клас Guarded і вище), перейменування таблиці чи
    /// колонки, нові рядки фіксованої таблиці. Додані колонки/таблиці/аркуші (крім тих, що показують значення за замовчуванням і не є LateColumns), розширення Precision/Scale, презентація
    /// й формули не зачіпають. <c>null</c> — не обчислювалось (як порожній).
    /// </summary>
    public IReadOnlySet<int> TouchedSheets => TouchedSourceSheetIds ?? new HashSet<int>();

    /// <summary>
    /// Visible columns the target version adds to a table both versions have. An approved month shows a number there when the binding
    /// of the column names an output that has results already.
    /// </summary>
    public IReadOnlyList<VersionMigrationAddedColumn> AddedColumns { get; init; } = [];

    /// <summary>
    /// Added columns the approvals made before the move don't cover: the store writes them down for every approved month, and neither
    /// the column nor its default value nor its calculated number changes such a month. Not a column of a month.
    /// </summary>
    public IReadOnlyList<VersionMigrationLateColumn> LateColumns { get; init; } = [];

    /// <summary>
    /// The other sheets of the target version (<c>SheetDefId</c>) with a formula that reads a late column (<c>ColumnDefId</c>), and those that
    /// read any shared column with their late columns alone: the approvals of these sheets don't protect the column either. Only for a year
    /// template, where a shared value is protected so.
    /// </summary>
    public IReadOnlyList<(int ColumnDefId, int SheetDefId)> LateColumnReaders { get; init; } = [];

    /// <summary>
    /// RPT-STABLE Part B: ефективний початок переносу «з місяця» (<c>Рік*100+№</c>); <c>0</c> — увесь проєкт.
    /// Періоди &lt; цього ключа сховище не чіпає (комірки, екземпляри, рядки, стани аркушів, результати валідації).
    /// </summary>
    public int FromPeriodKey { get; init; }

    /// <summary>
    /// RPT-STABLE Part B: пари «колонка вихідної версії → колонка цільової з ІНШИМ кодом» (перейменування за мапою запиту);
    /// сховище зберігає їх у <c>cfg.ColumnRename</c> (псевдонім для вʼюх SSRS і міжперіодних формул).
    /// </summary>
    public IReadOnlyList<(int FromColumnDefId, int ToColumnDefId)> ColumnRenames { get; init; } = [];

    /// <summary>
    /// LP-41: шляхи (<c>SHEET.TABLE</c>) таблиць, де цільова версія ДОДАЄ або ЗМІНЮЄ формулу (нова формула,
    /// змінений вираз/діалект, нова обчислювана колонка). Непорожній — після переносу значення цих формул
    /// без перерахунку лишаться порожніми, тож обробник ставить один перерахунок проєкту.
    /// </summary>
    public IReadOnlyList<string> FormulaChanges { get; init; } = [];

    /// <summary>
    /// Months whose added template rows go to the row journal (and so mark the results out of date): those a recalculation may
    /// write at the time of the migration; the store adds every month of a draft project. <c>null</c> - every month. Set right before the version switch, not part of the plan hash.
    /// </summary>
    public IReadOnlyList<CalculationTarget>? AddedRowMonths { get; init; }

    /// <summary>
    /// ACC-OW: комірки, на які цільова версія кладе НОВУ комірочну формулу і де вже лежать введені значення —
    /// єдиний клас <c>guardedWithData</c>, який знімає прапор <c>acceptGuardedOverwrite</c> (їх, як похідні підсумки,
    /// замінить перерахунок). Те саме число входить у <see cref="GuardedValues"/>.
    /// </summary>
    public IReadOnlyList<GuardedOverwriteItem> GuardedOverwrites { get; init; } = [];

    /// <summary>ACC-OW: скільки значень лежить у <see cref="GuardedOverwrites"/>.</summary>
    public long GuardedOverwritableValues => GuardedOverwrites.Sum(g => g.Values);

    /// <summary>
    /// Мапи Lookup шапки: що саме перепише SQL (поле вихідної версії, старий і новий запис). Лише для полів, де мапа
    /// покриває ВСІ вжиті значення; порожньо — SQL шапки лишається без змін.
    /// </summary>
    public IReadOnlyList<VersionMigrationLookupRemapRow> LookupRemaps { get; init; } = [];

    /// <summary>Скільки значень шапки перепише <see cref="LookupRemaps"/>.</summary>
    public long LookupRemappedValues { get; init; }

    /// <summary>Частина <see cref="VersionMigrationPlan.GuardedValues"/>, що лишилась через неповну мапу Lookup.</summary>
    public long LookupGuardedValues { get; init; }

    /// <summary>Скільки значень шапки не мають придатного відповідника в мапі (відмова <c>lookupValuesNotMapped</c>).</summary>
    public long LookupUnmappedValues { get; init; }

    /// <summary>Звіт мап Lookup по цілях, яких стосується пара версій.</summary>
    public IReadOnlyList<LookupRemapReportItem> LookupReport { get; init; } = [];

    /// <summary>Скільки пунктів мапи перейменувань суперечать цій парі версій (<c>renameConflict</c>).</summary>
    public int RenameConflictCount => RenameConflicts?.Count ?? 0;

    /// <summary>Чи є серед відмінностей бодай одна непрезентаційна.</summary>
    public bool HasStructuralChanges => Items.Any(i => i.ChangeClass != ChangeClass.Presentation);

    /// <summary>
    /// Причини, з яких режим відмовить; порожньо — перенос дозволений.
    /// </summary>
    /// <remarks>
    /// <c>dataLoss</c> — зникли б введені значення; <c>guardedWithData</c> —
    /// змінилося б тлумачення введених значень, а стратегії перетворення
    /// режим не має; <c>structural</c> — режим <c>Presentation</c>, а версії
    /// відрізняються структурою.
    /// </remarks>
    public IReadOnlyList<string> RefusalsFor(VersionMigrationMode mode)
        => RefusalsFor(mode, acceptGuardedOverwrite: false);

    /// <summary>
    /// Причини відмови з урахуванням згоди на перезапис похідних значень (ACC-OW).
    /// </summary>
    /// <param name="mode">Режим.</param>
    /// <param name="acceptGuardedOverwrite">
    /// <c>true</c> — з <c>guardedWithData</c> віднімаються ЛИШЕ значення під новою комірочною формулою
    /// (<see cref="GuardedOverwritableValues"/>); решта guarded (звуження, тип, одиниця, довідник, обов'язковість,
    /// режим рядків, рядок «лише читання») відмовляє як і раніше. <c>dataLoss</c>, <c>structural</c> і конфлікти
    /// перейменувань прапор не торкається.
    /// </param>
    public IReadOnlyList<string> RefusalsFor(VersionMigrationMode mode, bool acceptGuardedOverwrite)
    {
        var reasons = new List<string>();

        if (mode == VersionMigrationMode.Presentation && HasStructuralChanges)
        {
            reasons.Add("structural");
        }

        if (LostValues > 0)
        {
            reasons.Add("dataLoss");
        }

        var blockingGuarded = acceptGuardedOverwrite ? GuardedValues - GuardedOverwritableValues : GuardedValues;
        if (blockingGuarded > 0)
        {
            reasons.Add("guardedWithData");
        }

        // Мапа Lookup задана, але не покриває всі вжиті значення (або ціль мапи непридатна): нічого не пишемо.
        if (LookupUnmappedValues > 0)
        {
            reasons.Add("lookupValuesNotMapped");
        }

        // ⛔ Мапа веде в таблицю/колонку, що вже має відповідник за кодом (або двоє ведуть в одну): мовчки
        // вибрати котрусь означало б злити чужі дані в одне місце. Відмова, а не вгадування.
        if (RenameConflictCount > 0)
        {
            reasons.Add("renameConflict");
        }

        // months-by-data: two columns claim the same month of the same name. The report names both.
        if (MonthLinkConflicts.Count > 0)
        {
            reasons.Add("monthLinkConflict");
        }

        return reasons;
    }
}

/// <summary>
/// Будує план переносу документів між двома версіями одного шаблону (ФВ-7.5).
/// </summary>
/// <remarks>
/// Чиста функція над двома знімками структури та підрахунком значень: ані
/// бази, ані часу. Тому звіт сухого прогону й перевірка перед застосуванням
/// рахуються ОДНИМ кодом — розійтися вони не можуть.
/// </remarks>
public static partial class VersionMigrationPlanner
{
    /// <summary>Будує план.</summary>
    /// <param name="source">Поточна версія проєкту.</param>
    /// <param name="target">Цільова версія.</param>
    /// <param name="cells">Непорожні значення документів за колонками й описами рядків вихідної версії.</param>
    /// <param name="headerValues">Непорожні значення шапки за полями вихідної версії.</param>
    /// <param name="renames">
    /// Мапа «було → стало» кодів таблиць (і колонок) для структури, перейменованої між версіями; <c>null</c> —
    /// без мапи (відповідність лише за однаковим кодом, як і раніше).
    /// </param>
    /// <param name="lookup">
    /// Мапи записів Lookup шапки з даними їхнього використання; <c>null</c> — без мап (план і SQL як раніше).
    /// </param>
    /// <param name="monthColumns">
    /// ✎ LAND-YEAR L3: перенос місячного проєкту з розкладки «копія на місяць» на «рік, місяці в колонках» — немісячна
    /// колонка без відповідника за кодом шукає місячні цілі (<see cref="VersionMigrationPlan.MonthColumns"/>).
    /// <c>false</c> — як раніше (лише 1:1).
    /// </param>
    /// <param name="unitRelabels">
    /// ✎ P-1123-4: розв'язані заяви перепідписання одиниць (шлях колонки вихідної версії → одиниці); <c>null</c> — немає:
    /// будь-яка зміна одиниці колонки зі значеннями — Guarded.
    /// </param>
    public static VersionMigrationPlan Plan(
        TemplateVersionSnapshot source,
        TemplateVersionSnapshot target,
        IReadOnlyList<VersionMigrationCellUsage> cells,
        IReadOnlyDictionary<int, long> headerValues,
        IReadOnlyList<VersionMigrationTableRename>? renames = null,
        VersionMigrationLookupInput? lookup = null,
        bool monthColumns = false,
        IReadOnlyDictionary<string, VersionMigrationResolvedRelabel>? unitRelabels = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentNullException.ThrowIfNull(headerValues);

        var items = new List<VersionMigrationItem>();
        var sheets = new Dictionary<int, int>();
        var tables = new Dictionary<int, int>();
        var columns = new List<VersionMigrationColumn>();
        var rows = new Dictionary<int, int>();
        var newRows = new List<VersionMigrationNewRow>();
        var conflicts = new List<string>();
        var formulaChanges = new List<string>();
        var sharedFormulas = new HashSet<int>();
        var overwrites = new List<GuardedOverwriteItem>();
        var month = monthColumns ? new MonthOutcome() : null;
        var links = new MonthLinkOutcome(source, target);

        // ⚠ Відновлення після обриву: комірки переносяться пачками з окремими комітами (див. `DocumentVersionMigrationStore`),
        // тож повторний запуск бачить частину значень уже на колонках ЦІЛЬОВОЇ версії. Вони вже перенесені: у «втрачені» їх
        // зараховувати не можна (режим Safe відмовив би), а до «перенесених» — можна, щоб звіт не залежав від обриву.
        // Id колонок/рядків різних версій не перетинаються, тож збігу зі вихідними бути не може.
        var targetColumnIds = target.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).Select(c => c.Id).ToHashSet();
        var targetRowIds = target.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Rows).Select(r => r.Id).ToHashSet();
        var alreadyMoved = cells.Where(c => targetColumnIds.Contains(c.ColumnDefId)).Sum(c => c.Values);
        if (alreadyMoved > 0)
        {
            cells = [.. cells.Where(c => !targetColumnIds.Contains(c.ColumnDefId))];
        }

        var valuesByColumn = cells
            .GroupBy(c => c.ColumnDefId)
            .ToDictionary(g => g.Key, g => g.Sum(c => c.Values));
        var valuesByRow = cells
            .Where(c => c.RowDefId is not null)
            .GroupBy(c => c.RowDefId!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(c => c.Values));

        // WW-02: скільки непорожніх значень лежить у КОМІРЦІ (колонка × опис рядка) вихідної версії.
        var valuesByCell = cells
            .Where(c => c.RowDefId is not null)
            .GroupBy(c => (c.ColumnDefId, RowDefId: c.RowDefId!.Value))
            .ToDictionary(g => g.Key, g => g.Sum(c => c.Values));

        var targetSheets = Live(target.Sheets).ToDictionary(s => s.Code, StringComparer.Ordinal);
        var sourceSheets = Live(source.Sheets).ToList();

        var touched = new HashSet<int>();
        var addedColumns = new List<VersionMigrationAddedColumn>();
        var lateColumns = new List<VersionMigrationLateColumn>();
        // ✎ P-1124-2: колонки Formula -> Calculated (обидві обчислювані): похідні значення відтворить методологія, не перенос.
        var derived = new HashSet<int>();

        foreach (var sheet in sourceSheets)
        {
            var itemsBefore = items.Count;
            var newRowsBefore = newRows.Count;

            if (!targetSheets.TryGetValue(sheet.Code, out var otherSheet))
            {
                var sheetValues = Live(sheet.Tables).SelectMany(t => Live(t.Columns)).Sum(c => Count(valuesByColumn, c.Id));
                items.Add(Removal(sheet.Code, sheetValues));
                touched.Add(sheet.Id);
                continue;
            }

            sheets[sheet.Id] = otherSheet.Id;
            PresentationDiff(items, sheet.Code, "Name", sheet.NameL10n, otherSheet.NameL10n);

            var targetTables = Live(otherSheet.Tables).ToDictionary(t => t.Code, StringComparer.Ordinal);
            var sourceTableCodes = Live(sheet.Tables).Select(t => t.Code).ToHashSet(StringComparer.Ordinal);
            var renamedTargets = new HashSet<int>();
            foreach (var table in Live(sheet.Tables))
            {
                var tablePath = $"{sheet.Code}.{table.Code}";
                var rename = FindRename(renames, sheet.Code, table.Code);
                string? renamedFrom = null;
                IReadOnlyList<VersionMigrationColumnRename>? columnRenames = null;

                if (!targetTables.TryGetValue(table.Code, out var otherTable))
                {
                    // Мапа спрацьовує лише там, де відповідника за кодом немає: однаковий код завжди першим.
                    if (rename is not null
                        && !string.Equals(rename.ToTableCode, table.Code, StringComparison.Ordinal)
                        && targetTables.TryGetValue(rename.ToTableCode, out var renamedTable))
                    {
                        if (sourceTableCodes.Contains(rename.ToTableCode))
                        {
                            conflicts.Add($"{tablePath} -> {rename.ToTableCode}: цільова таблиця вже має відповідник за кодом у вихідній версії");
                            items.Add(new(tablePath, "RenameConflict", ChangeClass.Breaking, 0, "Code", table.Code, rename.ToTableCode));
                        }
                        else if (!renamedTargets.Add(renamedTable.Id))
                        {
                            conflicts.Add($"{tablePath} -> {rename.ToTableCode}: у цю таблицю вже веде інший запис мапи");
                            items.Add(new(tablePath, "RenameConflict", ChangeClass.Breaking, 0, "Code", table.Code, rename.ToTableCode));
                        }
                        else
                        {
                            otherTable = renamedTable;
                            renamedFrom = table.Code;
                            columnRenames = rename.Columns;
                        }
                    }

                    if (otherTable is null)
                    {
                        items.Add(Removal(tablePath, Live(table.Columns).Sum(c => Count(valuesByColumn, c.Id))));
                        continue;
                    }
                }
                else if (rename is not null && string.Equals(rename.ToTableCode, table.Code, StringComparison.Ordinal))
                {
                    columnRenames = rename.Columns;
                }

                tables[table.Id] = otherTable.Id;
                var columnsBefore = columns.Count;
                PresentationDiff(items, tablePath, "Name", table.NameL10n, otherTable.NameL10n);
                CompareTableShape(items, tablePath, table, otherTable, valuesByColumn);
                CompareColumns(items, columns, conflicts, tablePath, table, otherTable, valuesByColumn, columnRenames, month, links, addedColumns, unitRelabels, derived);
                List<VersionMigrationLateColumn> late = [.. LateColumns(table, otherTable, columns, otherSheet.Id, tablePath)];
                lateColumns.AddRange(late);
                CompareRows(items, rows, newRows, tablePath, table, otherTable, valuesByRow, late);
                CompareFormulas(formulaChanges, tablePath, table, otherTable, columns, rows);
                sharedFormulas.UnionWith(ChangedSharedFormulas(table, otherTable, columns, rows));
                CompareCellFormulas(items, overwrites, sheet.Code.ToString(), table.Code.ToString(), tablePath, table, otherTable, valuesByCell);

                if (renamedFrom is not null)
                {
                    // Скільки значень переїздить під новим кодом: лише колонки, що мають відповідника.
                    var moved = columns.Skip(columnsBefore).Sum(c => Count(valuesByColumn, c.SourceColumnDefId));
                    items.Add(new(tablePath, "Renamed", ChangeClass.Safe, moved, "Code", renamedFrom, otherTable.Code));
                }
            }

            foreach (var added in Live(otherSheet.Tables)
                         .Where(t => Live(sheet.Tables).All(s => s.Code != t.Code) && !renamedTargets.Contains(t.Id)))
            {
                var defaultValue = ShownDefault(added)?.Value;
                items.Add(new(
                    $"{sheet.Code}.{added.Code}", "Added", ChangeClass.Safe, 0,
                    defaultValue is null ? null : nameof(ColumnDef.DefaultValue), null, defaultValue));
                AddedTableFormulas(formulaChanges, $"{sheet.Code}.{added.Code}", added);
                if (Live(added.Rows).Any())
                {
                    var own = Live(added.Columns).ToDictionary(c => c.Id);
                    sharedFormulas.UnionWith(added.Formulas.Where(f => !f.IsDeleted).SelectMany(f => TargetColumnsOf(f, own))
                        .Where(c => !c.IsMonthColumn).Select(c => c.Id));
                }
            }

            // LP-32: усе, що додано до списку під час розбору цього аркуша, належить йому.
            // The default of a late column is no part of an approved month: that month leaves the column out.
            var latePaths = lateColumns.Select(c => c.Path).ToHashSet(StringComparer.Ordinal);
            if (newRows.Count > newRowsBefore
                || items.Skip(itemsBefore).Any(i => TouchesLockedSheet(i) && !(IsAdded(i) && latePaths.Contains(i.Path))))
            {
                touched.Add(sheet.Id);
            }
        }

        foreach (var added in targetSheets.Values.Where(t => sourceSheets.All(s => s.Code != t.Code)))
        {
            items.Add(new(added.Code, "Added", ChangeClass.Safe, 0));
            foreach (var table in Live(added.Tables))
            {
                AddedTableFormulas(formulaChanges, $"{added.Code}.{table.Code}", table);
            }
        }

        items.AddRange(ConflictItems(links));
        items.AddRange(EnforcedUnitLimits(source, target));

        var lookupOutcome = new LookupOutcome();
        var headerFields = CompareHeader(items, source, target, headerValues, lookup, lookupOutcome);

        // ⚠ Втрата значення рахується ПО КОМІРКАХ, а не сумою відмінностей:
        // значення в прибраній колонці прибраного рядка — одна втрата, а не
        // дві. Інакше звіт казав би «втрачено 2», де людина бачить одне число.
        var mappedColumns = columns.ToDictionary(c => c.SourceColumnDefId);
        long lost = 0;
        long transferred = alreadyMoved;
        long monthTransferred = 0;
        long recomputed = 0;
        foreach (var usage in cells)
        {
            var rowLost = usage.RowDefId is { } rowDefId && !rows.ContainsKey(rowDefId) && !targetRowIds.Contains(rowDefId);
            if (!rowLost && month is not null && month.Sources.Contains(usage.ColumnDefId))
            {
                // ✎ LAND-YEAR L3: значення переходить у місячну колонку свого періоду — перенос, не втрата.
                transferred += usage.Values;
                monthTransferred += usage.Values;
            }
            else if (!rowLost && month is not null && month.Recomputed.Contains(usage.ColumnDefId))
            {
                // ✎ LAND-YEAR L3: похідне значення селектора — відтворить перерахунок; ні перенос, ні втрата.
                recomputed += usage.Values;
            }
            else if (!rowLost && derived.Contains(usage.ColumnDefId))
            {
                // ✎ P-1124-2: похідне значення формули таблиці, яку замінила методологія — відтворить перерахунок.
                recomputed += usage.Values;
            }
            else if (!mappedColumns.ContainsKey(usage.ColumnDefId) || rowLost)
            {
                lost += usage.Values;
            }
            else
            {
                transferred += usage.Values;
            }
        }

        lost += headerValues.Where(h => !headerFields.ContainsKey(h.Key)).Sum(h => h.Value);
        transferred += headerValues.Where(h => headerFields.ContainsKey(h.Key)).Sum(h => h.Value);

        var guarded = items.Where(i => i.Kind == "Modified").Sum(i => i.Values);

        return new VersionMigrationPlan(
            sheets, tables, columns, rows, headerFields, newRows, items, transferred, lost, guarded,
            conflicts.Count == 0 ? null : conflicts, touched)
        {
            FormulaChanges = [.. formulaChanges.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            SharedFormulaColumnIds = sharedFormulas,
            HiddenColumns = HiddenColumns(source, target, columns),
            AddedColumns = addedColumns,
            LateColumns = lateColumns,
            UnseenColumnIds = UnseenColumns(source, target, columns),
            LookupRemaps = lookupOutcome.Rows,
            LookupRemappedValues = lookupOutcome.Remapped,
            LookupGuardedValues = lookupOutcome.Guarded,
            LookupUnmappedValues = lookupOutcome.Unmapped,
            LookupReport = lookupOutcome.Report,
            MonthColumns = month?.Map ?? [],
            MonthLinkConflicts = links.Conflicts,
            MonthTransferredValues = monthTransferred,
            RecomputedValues = recomputed,
            MonthColumnsUnmapped = month is null ? [] : [.. month.Unmapped.Order(StringComparer.Ordinal)],
            GuardedOverwrites =
            [
                .. overwrites
                    .OrderBy(o => o.SheetCode, StringComparer.Ordinal)
                    .ThenBy(o => o.TableCode, StringComparer.Ordinal)
                    .ThenBy(o => o.RowKey, StringComparer.Ordinal)
                    .ThenBy(o => o.ColumnCode, StringComparer.Ordinal),
            ],
        };
    }

    /// <summary>
    /// LP-41: чи додає/змінює цільова таблиця формули відносно вихідної. Порівняння — за ЦІЛЬОВИМИ ідентифікаторами
    /// колонки/рядка (вихідні проходять крізь мапу плану), тож перейменована колонка з незмінним виразом не рахується
    /// зміною. Видалена формула зміною не вважається: перерахунок не прибере вже записане значення.
    /// </summary>
    private static void CompareFormulas(
        List<string> changed, string tablePath, TableDef from, TableDef to,
        IReadOnlyList<VersionMigrationColumn> columnMap, Dictionary<int, int> rowMap)
    {
        if (ChangedFormulas(from, to, columnMap, rowMap).Any())
        {
            changed.Add(tablePath);
            return;
        }

        // Обчислювана колонка без формули в таблиці (методологія/Calculated) теж лишилась би порожньою:
        // нова колонка або колонка, що стала обчислюваною.
        var sourceComputed = Live(from.Columns).ToDictionary(c => c.Id, c => c.IsComputed);
        var targetToSource = columnMap.ToDictionary(c => c.TargetColumnDefId, c => c.SourceColumnDefId);
        foreach (var column in Live(to.Columns).Where(c => c.IsComputed))
        {
            if (!targetToSource.TryGetValue(column.Id, out var source) || !sourceComputed.GetValueOrDefault(source))
            {
                changed.Add(tablePath);
                return;
            }
        }
    }

    /// <summary>
    /// Non-month columns that a new or changed formula writes. An added column counts too: the recalculation of the first month gives it
    /// a number, and an approved month, which had none, would show it.
    /// </summary>
    private static IEnumerable<int> ChangedSharedFormulas(
        TableDef from, TableDef to, IReadOnlyList<VersionMigrationColumn> columnMap, Dictionary<int, int> rowMap)
    {
        var targetColumns = Live(to.Columns).ToDictionary(c => c.Id);
        return ChangedFormulas(from, to, columnMap, rowMap)
            .SelectMany(f => TargetColumnsOf(f, targetColumns))
            .Where(c => !c.IsMonthColumn)
            .Select(c => c.Id);
    }

    /// <summary>The live formulas of the target table that the source table does not have with the same text and dialect.</summary>
    internal static IEnumerable<FormulaDef> ChangedFormulas(
        TableDef from, TableDef to, IReadOnlyList<VersionMigrationColumn> columnMap, IReadOnlyDictionary<int, int> rowMap)
    {
        var columns = columnMap.ToDictionary(c => c.SourceColumnDefId, c => c.TargetColumnDefId);

        var before = new Dictionary<(FormulaScope, int?, int?), (string Expression, ExpressionDialect Dialect)>();
        foreach (var formula in from.Formulas.Where(f => !f.IsDeleted))
        {
            int? column = null;
            int? row = null;
            if (formula.ColumnDefId is { } sourceColumn)
            {
                if (!columns.TryGetValue(sourceColumn, out var mapped))
                {
                    continue;
                }

                column = mapped;
            }

            if (formula.RowDefId is { } sourceRow)
            {
                if (!rowMap.TryGetValue(sourceRow, out var mapped))
                {
                    continue;
                }

                row = mapped;
            }

            before[(formula.Scope, column, row)] = (formula.Expression.Trim(), formula.Dialect);
        }

        return to.Formulas.Where(f => !f.IsDeleted
            && (!before.TryGetValue((f.Scope, f.ColumnDefId, f.RowDefId), out var old)
                || !string.Equals(old.Expression, f.Expression.Trim(), StringComparison.Ordinal)
                || old.Dialect != f.Dialect));
    }

    /// <summary>Нова таблиця (чи аркуш): будь-яка її формула й обчислювана колонка — нова.</summary>
    private static void AddedTableFormulas(List<string> changed, string tablePath, TableDef table)
    {
        if (table.Formulas.Any(f => !f.IsDeleted) || Live(table.Columns).Any(c => c.IsComputed))
        {
            changed.Add(tablePath);
        }
    }

    /// <summary>
    /// LP-32: чи не можна переносити подане/затверджене на аркуші з такою відмінністю. Клас Guarded і вище — втрата,
    /// видалення, зміна тлумачення; <c>Renamed</c> — код таблиці/колонки змінюється (клас Safe, але адреса інша).
    /// <c>Added</c>/<c>Widened</c>/<c>Presentation</c> (клас Safe і нижче) дані подання не міняють.
    /// </summary>
    /// <remarks>✎ LAND-YEAR L3: <c>MonthColumns</c> — як <c>Renamed</c>: значення лишається, але його адреса (колонка) інша.</remarks>
    private static bool TouchesLockedSheet(VersionMigrationItem item)
        => item.ChangeClass >= ChangeClass.Guarded
           || string.Equals(item.Kind, "Renamed", StringComparison.Ordinal)
           || string.Equals(item.Kind, MonthColumnsKind, StringComparison.Ordinal)
           || string.Equals(item.Kind, DefaultValueKind, StringComparison.Ordinal)
           || (IsAdded(item) && string.Equals(item.Field, nameof(ColumnDef.DefaultValue), StringComparison.Ordinal));

    private static bool IsAdded(VersionMigrationItem item) => string.Equals(item.Kind, "Added", StringComparison.Ordinal);

    /// <summary>
    /// A default value the rows of an added table show at once, and its column; <c>null</c> - it has no such value or no rows of its own.
    /// </summary>
    internal static (ColumnDef Column, string Value)? ShownDefault(TableDef table)
    {
        var rows = Live(table.Rows).ToList();
        var columns = Live(table.Columns).Where(c => !c.IsHidden).ToList();
        if (rows.Count == 0)
        {
            return null;
        }

        if (columns.Find(c => !string.IsNullOrEmpty(c.DefaultValue)) is { } own)
        {
            return (own, own.DefaultValue!);
        }

        foreach (var (code, value) in rows.SelectMany(r => r.CellDefaults))
        {
            if (!string.IsNullOrEmpty(value) && columns.Find(c => string.Equals(c.Code, code, StringComparison.Ordinal)) is { } column)
            {
                return (column, value);
            }
        }

        return null;
    }

    /// <summary>
    /// Kind of a report item: another default value of a column or of a row. It moves nothing, but an empty cell is not stored and a
    /// person sees the default there, in an approved month too.
    /// </summary>
    public const string DefaultValueKind = "DefaultValue";

    /// <summary>
    /// Запис мапи для таблиці: з вказаним аркушем має перевагу над записом «на будь-якому аркуші».
    /// </summary>
    private static VersionMigrationTableRename? FindRename(
        IReadOnlyList<VersionMigrationTableRename>? renames, string sheetCode, string tableCode)
    {
        if (renames is null || renames.Count == 0)
        {
            return null;
        }

        return renames.FirstOrDefault(r => string.Equals(r.SheetCode, sheetCode, StringComparison.Ordinal)
                                           && string.Equals(r.FromTableCode, tableCode, StringComparison.Ordinal))
               ?? renames.FirstOrDefault(r => r.SheetCode is null
                                              && string.Equals(r.FromTableCode, tableCode, StringComparison.Ordinal));
    }

    private static IEnumerable<SheetDef> Live(IEnumerable<SheetDef> sheets) => sheets.Where(s => !s.IsDeleted);

    private static IEnumerable<TableDef> Live(IEnumerable<TableDef> tables) => tables.Where(t => !t.IsDeleted);

    private static IEnumerable<ColumnDef> Live(IEnumerable<ColumnDef> columns) => columns.Where(c => !c.IsDeleted);

    private static IEnumerable<RowDef> Live(IEnumerable<RowDef> rows) => rows.Where(r => !r.IsDeleted);

    private static long Count(IReadOnlyDictionary<int, long> counts, int id) => counts.GetValueOrDefault(id);

    private static VersionMigrationItem Removal(string path, long values)
        => values > 0
            ? new(path, "Lost", ChangeClass.Breaking, values)
            : new(path, "Removed", ChangeClass.Guarded, 0);

    private static void CompareTableShape(
        List<VersionMigrationItem> items, string path, TableDef from, TableDef to,
        IReadOnlyDictionary<int, long> valuesByColumn)
    {
        if (from.RowMode == to.RowMode && from.LayoutKind == to.LayoutKind)
        {
            return;
        }

        // Зміна режиму рядків чи розкладки змінює, ЯК читаються вже введені
        // рядки, — той самий клас, що й зміна типу колонки.
        var values = Live(from.Columns).Sum(c => Count(valuesByColumn, c.Id));
        if (from.RowMode != to.RowMode)
        {
            items.Add(new(path, "Modified", ChangeClass.Guarded, values,
                nameof(TableDef.RowMode), from.RowMode.ToString(), to.RowMode.ToString()));
        }

        if (from.LayoutKind != to.LayoutKind)
        {
            items.Add(new(path, "Modified", ChangeClass.Guarded, values,
                nameof(TableDef.LayoutKind), from.LayoutKind.ToString(), to.LayoutKind.ToString()));
        }
    }

    private static void CompareColumns(
        List<VersionMigrationItem> items, List<VersionMigrationColumn> map, List<string> conflicts, string tablePath,
        TableDef from, TableDef to, IReadOnlyDictionary<int, long> valuesByColumn,
        IReadOnlyList<VersionMigrationColumnRename>? columnRenames, MonthOutcome? month, MonthLinkOutcome links, List<VersionMigrationAddedColumn> addedColumns,
        IReadOnlyDictionary<string, VersionMigrationResolvedRelabel>? unitRelabels = null, HashSet<int>? derived = null)
    {
        var targetColumns = Live(to.Columns).ToDictionary(c => c.Code, StringComparer.Ordinal);
        var sourceColumnCodes = Live(from.Columns).Select(c => c.Code).ToHashSet(StringComparer.Ordinal);
        var sourceLinks = LinksOf(links.Source, from);
        var targetLinks = LinksOf(links.Target, to);
        var pairs = PairByLink(links, tablePath, from, to, sourceLinks, targetLinks, valuesByColumn, columnRenames);
        var renamedTargets = pairs.Values.Select(c => c.Id).ToHashSet();
        var takenByCode = new List<(List<string> Names, ColumnDef Target, long Values)>();

        foreach (var column in Live(from.Columns))
        {
            var path = $"{tablePath}.{column.Code}";
            var values = Count(valuesByColumn, column.Id);

            if (pairs.TryGetValue(column.Id, out var other))
            {
                items.Add(new(path, "Renamed", ChangeClass.Safe, values, "Code", column.Code, other.Code));
            }
            else if (!targetColumns.TryGetValue(column.Code, out other))
            {
                // Той самий принцип, що й для таблиць: мапа діє лише там, де відповідника за кодом немає.
                var rename = columnRenames?.FirstOrDefault(r => string.Equals(r.FromColumnCode, column.Code, StringComparison.Ordinal));
                if (rename is not null && targetColumns.TryGetValue(rename.ToColumnCode, out var renamedColumn))
                {
                    if (sourceColumnCodes.Contains(rename.ToColumnCode))
                    {
                        conflicts.Add($"{path} -> {rename.ToColumnCode}: цільова колонка вже має відповідник за кодом у вихідній таблиці");
                        items.Add(new(path, "RenameConflict", ChangeClass.Breaking, 0, "Code", column.Code, rename.ToColumnCode));
                    }
                    else if (!renamedTargets.Add(renamedColumn.Id))
                    {
                        conflicts.Add($"{path} -> {rename.ToColumnCode}: у цю колонку вже веде інший запис мапи");
                        items.Add(new(path, "RenameConflict", ChangeClass.Breaking, 0, "Code", column.Code, rename.ToColumnCode));
                    }
                    else
                    {
                        other = renamedColumn;
                        items.Add(new(path, "Renamed", ChangeClass.Safe, values, "Code", column.Code, renamedColumn.Code));
                    }
                }

                if (other is null)
                {
                    // ✎ LAND-YEAR L3: копія на місяць → рік — місячні цілі замість видалення (або «перерахується»).
                    if (!TryMapMonthColumns(
                            month, links, items, tablePath, to, column, values, targetLinks, sourceColumnCodes, renamedTargets, takenByCode))
                    {
                        items.Add(Removal(path, values));
                    }

                    continue;
                }
            }
            else if (other.IsMonthColumn && targetLinks.Count > 0)
            {
                takenByCode.Add((NamesOfData(links, sourceLinks, column), other, values));
            }

            // ✎ P-1124-2 (вода T7b_00, Land 1.0.21.0): формула таблиці -> вихід методології. Значення колонки — ОБЧИСЛЕНІ (формула),
            // не введені людиною: їх відтворює методологія (результати — у calc.CalculationResult через прив'язку, D-69), тож комірки
            // не переносяться (знімаються разом із колонкою джерела) і рахуються «перераховано», а не «втрачено». Клас Guarded, вид
            // Recomputed: не guardedWithData (той рахує лише Modified), але подані/затверджені аркуші (LP-32) такий перенос не пропускають —
            // їхні числа заморожені й не перераховуються.
            if (derived is not null && column.DataType == CellDataType.Formula && other.DataType == CellDataType.Calculated)
            {
                derived.Add(column.Id);
                items.Add(new(path, RecomputedKind, ChangeClass.Guarded, values, nameof(ColumnDef.DataType), Text(column.DataType), Text(other.DataType)));
                continue;
            }

            map.Add(new VersionMigrationColumn(column.Id, other.Id, to.Id));

            Guarded(items, path, values, nameof(ColumnDef.DataType), column.DataType, other.DataType);
            NumericFormat(items, path, values, column, other);
            // ✎ P-1123-4: заявлене перепідписання одиниці (безрозмірна → підтверджена, без перерахунку) — Safe, лише коли обидві
            // одиниці збігаються із заявою; будь-яка інша зміна одиниці колонки зі значеннями — Guarded, як і раніше.
            if (column.UnitId != other.UnitId
                && unitRelabels is not null && unitRelabels.TryGetValue(path, out var relabel)
                && column.UnitId == relabel.FromUnitId && other.UnitId == relabel.ToUnitId)
            {
                items.Add(new(path, VersionMigrationResolvedRelabel.Kind, ChangeClass.Safe, values, nameof(ColumnDef.UnitId),
                    relabel.FromUnitCode, relabel.ToUnitCode));
            }
            else
            {
                Guarded(items, path, values, nameof(ColumnDef.UnitId), column.UnitId, other.UnitId);
            }

            Guarded(items, path, values, nameof(ColumnDef.LookupRegistryDefId), column.LookupRegistryDefId, other.LookupRegistryDefId);

            // ⛔ V-6: місце колонки в році визначає період-власник введеного значення (MonthColumnRouter.OwnerOf,
            // стабільні вʼюхи); перенос періодів не міняє — інша позиція = значення в іншому місяці.
            Guarded(items, path, values, "MonthPlacement", MonthPlacement(column), MonthPlacement(other));

            // Обов'язковість лише ЗНЯТА нічого не ламає; додана — робить
            // порожні комірки наявних документів помилкою валідації.
            if (!column.IsRequired && other.IsRequired)
            {
                items.Add(new(path, "Modified", ChangeClass.Guarded, values,
                    nameof(ColumnDef.IsRequired), "optional", "required"));
            }

            DefaultValueDiff(items, path, column.DefaultValue, other.DefaultValue);

            // Fewer digits (DisplayFormat, Scale) take nothing from an approved month: the scale is the lower bound of the display and no
            // digit is cut (owner, 23.12). A hidden column refuses only where an approved month has a number in it (HiddenColumns).
            PresentationDiff(items, path, nameof(ColumnDef.HeaderL10n), column.HeaderL10n, other.HeaderL10n);
            PresentationDiff(items, path, nameof(ColumnDef.Ordinal), column.Ordinal, other.Ordinal);
            PresentationDiff(items, path, nameof(ColumnDef.DisplayFormat), column.DisplayFormat, other.DisplayFormat);
            PresentationDiff(items, path, nameof(ColumnDef.IsHidden), column.IsHidden, other.IsHidden);
            PresentationDiff(items, path, nameof(ColumnDef.ShowTotal), column.ShowsTotal, other.ShowsTotal);
        }

        NoteTakenByCode(items, tablePath, targetLinks, takenByCode);

        foreach (var added in targetColumns.Values
                     .Where(c => Live(from.Columns).All(s => s.Code != c.Code) && !renamedTargets.Contains(c.Id)))
        {
            // An empty cell shows the default value of its column, in an approved month too. An empty new column changes nothing.
            var shown = added.IsHidden || string.IsNullOrEmpty(added.DefaultValue) ? null : added.DefaultValue;
            items.Add(new(
                $"{tablePath}.{added.Code}", "Added", ChangeClass.Safe, 0,
                shown is null ? null : nameof(ColumnDef.DefaultValue), null, shown));
            if (!added.IsHidden)
            {
                addedColumns.Add(new VersionMigrationAddedColumn(added.Id, from.Id));
            }
        }
    }

    /// <summary>
    /// The added columns of a table both versions have that <see cref="VersionMigrationPlan.LateColumns"/> names. A hidden one counts: a
    /// formula or a check can read its default.
    /// </summary>
    private static IEnumerable<VersionMigrationLateColumn> LateColumns(
        TableDef from, TableDef to, IReadOnlyList<VersionMigrationColumn> map, int sheetDefId, string tablePath)
    {
        var known = map.Select(c => c.TargetColumnDefId).ToHashSet();
        var codes = Live(from.Columns).Select(c => c.Code).ToHashSet();
        return Live(to.Columns)
            .Where(c => !known.Contains(c.Id) && !codes.Contains(c.Code) && !c.IsMonthColumn)
            .OrderBy(c => c.Ordinal)
            .Select(c => new VersionMigrationLateColumn(c.Id, sheetDefId, $"{tablePath}.{c.Code}"));
    }

    private static List<VersionMigrationColumn> HiddenColumns(
        TemplateVersionSnapshot source, TemplateVersionSnapshot target, IReadOnlyList<VersionMigrationColumn> columns)
    {
        static HashSet<int> Hidden(TemplateVersionSnapshot version)
            => version.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).Where(c => c.IsHidden).Select(c => c.Id).ToHashSet();

        var before = Hidden(source);
        var after = Hidden(target);
        return [.. columns.Where(c => after.Contains(c.TargetColumnDefId) && !before.Contains(c.SourceColumnDefId))];
    }

    private static HashSet<int> UnseenColumns(
        TemplateVersionSnapshot source, TemplateVersionSnapshot target, IReadOnlyList<VersionMigrationColumn> columns)
    {
        var shownBefore = source.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).Where(c => !c.IsHidden).Select(c => c.Id).ToHashSet();
        var wasShown = columns.Where(c => shownBefore.Contains(c.SourceColumnDefId)).Select(c => c.TargetColumnDefId).ToHashSet();
        return target.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns)
            .Where(c => c.IsHidden && !wasShown.Contains(c.Id)).Select(c => c.Id).ToHashSet();
    }

    private static void DefaultValueDiff(List<VersionMigrationItem> items, string path, string? before, string? after)
    {
        if (!string.Equals(before ?? string.Empty, after ?? string.Empty, StringComparison.Ordinal))
        {
            items.Add(new(path, DefaultValueKind, ChangeClass.Presentation, 0, nameof(ColumnDef.DefaultValue), before, after));
        }
    }

    /// <summary>Whether the defaults of a row are equal except for those of <paramref name="lateCodes"/>.</summary>
    private static bool SameDefaults(
        IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after, HashSet<string> lateCodes)
    {
        var kept = after.Where(d => !lateCodes.Contains(d.Key)).ToList();
        return kept.Count == before.Count
               && kept.All(d => before.TryGetValue(d.Key, out var value) && string.Equals(value, d.Value, StringComparison.Ordinal));
    }

    private static void CompareRows(
        List<VersionMigrationItem> items, Dictionary<int, int> map, List<VersionMigrationNewRow> newRows,
        string tablePath, TableDef from, TableDef to, IReadOnlyDictionary<int, long> valuesByRow,
        IReadOnlyList<VersionMigrationLateColumn> late)
    {
        var lateCodes = Live(to.Columns).Where(c => late.Any(l => l.ColumnDefId == c.Id)).Select(c => c.Code.ToString()).ToHashSet(StringComparer.Ordinal);
        var targetRows = Live(to.Rows).ToDictionary(r => r.RowKeyValue, StringComparer.Ordinal);
        var sourceKeys = Live(from.Rows).Select(r => r.RowKeyValue).ToHashSet(StringComparer.Ordinal);

        foreach (var row in Live(from.Rows))
        {
            var path = $"{tablePath}#{row.RowKeyValue}";
            if (!targetRows.TryGetValue(row.RowKeyValue, out var other))
            {
                items.Add(Removal(path, Count(valuesByRow, row.Id)));
                continue;
            }

            map[row.Id] = other.Id;
            if (SameDefaults(row.CellDefaults, other.CellDefaults, lateCodes))
            {
                // Only the late columns got a default here: the report says so, an approved month doesn't show it.
                PresentationDiff(items, path, nameof(ColumnDef.DefaultValue), row.CellDefaultsJson, other.CellDefaultsJson);
            }
            else
            {
                DefaultValueDiff(items, path, row.CellDefaultsJson, other.CellDefaultsJson);
            }

            PresentationDiff(items, path, nameof(RowDef.LabelL10n), row.LabelL10n, other.LabelL10n);
            PresentationDiff(items, path, nameof(RowDef.Ordinal), row.Ordinal, other.Ordinal);

            // F82: a first unit only says what the numbers were already in; another unit instead of one makes them other numbers.
            if (row.UnitId is null && other.UnitId is not null)
            {
                items.Add(new(path, VersionMigrationResolvedRelabel.Kind, ChangeClass.Safe, Count(valuesByRow, row.Id),
                    nameof(RowDef.UnitId), null, Text(other.UnitId)));
            }
            else
            {
                Guarded(items, path, Count(valuesByRow, row.Id), nameof(RowDef.UnitId), row.UnitId, other.UnitId);
            }

            // WW-02: рядок став «лише читання» — людина більше не редагує його, а введене лишається: зміна
            // тлумачення, тому Guarded зі значеннями рядка (як і IsRequired). Зняття «лише читання» лише
            // розширює права й нічого не ламає (клас Safe, Kind не «Modified», тож у guarded не рахується).
            if (!row.IsReadOnly && other.IsReadOnly)
            {
                items.Add(new(path, "Modified", ChangeClass.Guarded, Count(valuesByRow, row.Id),
                    nameof(RowDef.IsReadOnly), "editable", "readOnly"));
            }
            else if (row.IsReadOnly && !other.IsReadOnly)
            {
                items.Add(new(path, "Relaxed", ChangeClass.Safe, 0,
                    nameof(RowDef.IsReadOnly), "readOnly", "editable"));
            }
        }

        foreach (var added in targetRows.Values.Where(r => !sourceKeys.Contains(r.RowKeyValue)))
        {
            items.Add(new($"{tablePath}#{added.RowKeyValue}", "Added", ChangeClass.Safe, 0));
            newRows.Add(new VersionMigrationNewRow(to.Id, added.Id, added.RowKeyValue, added.Ordinal));
        }
    }

    /// <summary>
    /// WW-02, V-1: комірочні і рядкові формули цільової таблиці, яких у вихідній версії не було. Така комірка стає обчислюваною:
    /// перший перерахунок перезапише введене, а редагування закрите. Тому нова комірочна формула на комірці з
    /// непорожнім значенням — <c>Modified</c>/Guarded зі скількістю значень (відмова <c>guardedWithData</c>, аркуш
    /// «зачеплений» для LP-32); на порожній — безпечне додавання (одним підсумковим рядком на таблицю).
    /// </summary>
    /// <remarks>
    /// Комірка, яку вихідна версія й так рахувала (обчислювана колонка, формула колонки/рядка/комірки), нової
    /// відмінності не дає — ні відмови, ні пункту. Відповідність — за кодом колонки й ключем рядка.
    /// </remarks>
    private static void CompareCellFormulas(
        List<VersionMigrationItem> items, List<GuardedOverwriteItem> overwrites, string sheetCode, string tableCode,
        string tablePath, TableDef from, TableDef to,
        IReadOnlyDictionary<(int ColumnDefId, int RowDefId), long> valuesByCell)
    {
        // ⛔ V-1: формула РЯДКА пише у вхідні комірки так само, як комірочна (RecalculationService.Targets: з колонкою —
        // одна комірка, без колонки — кожна колонка рядка, що приймає результат), тож для плану це ті самі нові формули
        // на комірках: Guarded зі значеннями, перелік ACC-OW.
        var targetFormulas = to.Formulas
            .Where(f => !f.IsDeleted && f.RowDefId is not null
                        && ((f.Scope == FormulaScope.Cell && f.ColumnDefId is not null) || f.Scope == FormulaScope.Row))
            .ToList();

        if (targetFormulas.Count == 0)
        {
            return;
        }

        var targetRows = Live(to.Rows).ToDictionary(r => r.Id);
        var targetColumns = Live(to.Columns).ToDictionary(c => c.Id);
        var sourceRows = Live(from.Rows).ToDictionary(r => r.RowKeyValue, StringComparer.Ordinal);
        var sourceColumns = Live(from.Columns).ToDictionary(c => c.Code, StringComparer.Ordinal);
        var sourceFormulas = from.Formulas.Where(f => !f.IsDeleted).ToList();

        var added = 0;

        // V-1: формула рядка й комірочна формула (чи дві формули рядка) можуть цілити в ту саму комірку — комірка
        // рахується один раз, щоб значення не подвоювались у GuardedValues і переліку ACC-OW.
        var seen = new HashSet<(int RowDefId, int ColumnDefId)>();
        foreach (var formula in targetFormulas)
        {
            if (!targetRows.TryGetValue(formula.RowDefId!.Value, out var targetRow))
            {
                continue;
            }

            foreach (var targetColumn in TargetColumnsOf(formula, targetColumns))
            {
                if (!seen.Add((targetRow.Id, targetColumn.Id)))
                {
                    continue;
                }

                if (!sourceRows.TryGetValue(targetRow.RowKeyValue, out var sourceRow)
                    || !sourceColumns.TryGetValue(targetColumn.Code, out var sourceColumn))
                {
                    // Комірки у вихідній версії не було — значень там бути не може.
                    added++;
                    continue;
                }

                var alreadyComputed = sourceColumn.IsComputed
                    || sourceFormulas.Any(f =>
                        (f.Scope == FormulaScope.Column && f.ColumnDefId == sourceColumn.Id)
                        || (f.Scope == FormulaScope.Cell && f.RowDefId == sourceRow.Id && f.ColumnDefId == sourceColumn.Id)
                        || (f.Scope == FormulaScope.Row && f.RowDefId == sourceRow.Id
                            && (f.ColumnDefId is null || f.ColumnDefId == sourceColumn.Id)));

                if (alreadyComputed)
                {
                    continue;
                }

                added++;
                var values = valuesByCell.GetValueOrDefault((sourceColumn.Id, sourceRow.Id));
                if (values > 0)
                {
                    items.Add(new($"{tablePath}#{targetRow.RowKeyValue}.{targetColumn.Code}", "Modified",
                        ChangeClass.Guarded, values, "CellFormula", "input", "formula"));

                    // ACC-OW: той самий пункт, але структурно — для переліку «що перезапише формула».
                    overwrites.Add(new GuardedOverwriteItem(
                        sheetCode, tableCode, targetRow.RowKeyValue, targetColumn.Code.ToString(), values));
                }
            }
        }

        if (added > 0)
        {
            items.Add(new(tablePath, "Added", ChangeClass.Safe, 0, "CellFormulas", null, added.ToString(
                System.Globalization.CultureInfo.InvariantCulture)));
        }
    }

    /// <summary>V-1: колонки цільової таблиці, у які пише формула комірки чи рядка (як <c>RecalculationService.Targets</c>).</summary>
    /// <remarks>
    /// Рядкова формула без колонки — лише колонки вводу, що приймають число (<c>FormulaTargetTypes</c>): рядкові формули
    /// шаблонів — числові підсумки, а колонку іншого типу перерахунок пропускає. Обчислювані колонки рахувала й стара
    /// версія (або це окрема зміна типу — Guarded у <c>CompareColumns</c>).
    /// </remarks>
    internal static IEnumerable<ColumnDef> TargetColumnsOf(FormulaDef formula, IReadOnlyDictionary<int, ColumnDef> targetColumns)
    {
        if (formula.ColumnDefId is { } single)
        {
            return targetColumns.TryGetValue(single, out var column) ? [column] : [];
        }

        return targetColumns.Values.Where(c => !c.IsComputed
            && Ecr.Application.Recalculation.FormulaTargetTypes.Accepts(c.DataType, Ecr.Expressions.Ast.ExpressionValueType.Number));
    }

    private static Dictionary<int, int> CompareHeader(
        List<VersionMigrationItem> items, TemplateVersionSnapshot source, TemplateVersionSnapshot target,
        IReadOnlyDictionary<int, long> headerValues, VersionMigrationLookupInput? lookup, LookupOutcome lookupOutcome)
    {
        var map = new Dictionary<int, int>();
        var targetFields = target.HeaderFields.Where(f => !f.IsDeleted).ToDictionary(f => f.Code, StringComparer.Ordinal);
        var sourceFields = source.HeaderFields.Where(f => !f.IsDeleted).ToList();

        foreach (var field in sourceFields)
        {
            var path = $"header.{field.Code}";
            var values = Count(headerValues, field.Id);
            if (!targetFields.TryGetValue(field.Code, out var other))
            {
                items.Add(Removal(path, values));
                continue;
            }

            map[field.Id] = other.Id;
            Guarded(items, path, values, nameof(HeaderFieldDef.DataType), field.DataType, other.DataType);
            if (!TryRemapLookup(items, path, field, other, values, lookup, lookupOutcome))
            {
                Guarded(items, path, values, nameof(HeaderFieldDef.LookupRegistryDefId), field.LookupRegistryDefId, other.LookupRegistryDefId);
            }

            if (!field.IsRequired && other.IsRequired)
            {
                items.Add(new(path, "Modified", ChangeClass.Guarded, values,
                    nameof(HeaderFieldDef.IsRequired), "optional", "required"));
            }

            PresentationDiff(items, path, nameof(HeaderFieldDef.LabelL10n), field.LabelL10n, other.LabelL10n);
            PresentationDiff(items, path, nameof(HeaderFieldDef.Ordinal), field.Ordinal, other.Ordinal);
        }

        foreach (var added in targetFields.Values.Where(f => sourceFields.All(s => s.Code != f.Code)))
        {
            items.Add(new($"header.{added.Code}", "Added", ChangeClass.Safe, 0));
        }

        return map;
    }

    /// <summary>Накопичувач результатів мап Lookup під час розбору шапки.</summary>
    private sealed class LookupOutcome
    {
        public List<VersionMigrationLookupRemapRow> Rows { get; } = [];

        public List<LookupRemapReportItem> Report { get; } = [];

        public long Remapped { get; set; }

        public long Guarded { get; set; }

        public long Unmapped { get; set; }
    }

    /// <summary>
    /// Мапа Lookup для поля шапки, чий довідник змінився. Повна мапа замінює пункт <c>Guarded</c> безпечним
    /// <c>Remapped</c> (значення переписує SQL); неповна лишає <c>Guarded</c> і рахує значення без відповідника.
    /// </summary>
    /// <returns><c>true</c> — мапа повна, <c>Guarded</c> за довідник додавати не треба.</returns>
    private static bool TryRemapLookup(
        List<VersionMigrationItem> items, string path, HeaderFieldDef field, HeaderFieldDef other, long values,
        VersionMigrationLookupInput? lookup, LookupOutcome outcome)
    {
        if (lookup is null
            || field.LookupRegistryDefId is null
            || other.LookupRegistryDefId is null
            || field.LookupRegistryDefId == other.LookupRegistryDefId
            || !lookup.Fields.TryGetValue(field.Id, out var data))
        {
            return false;
        }

        var mapped = new List<VersionMigrationLookupRemapRow>();
        var unmappedIds = new List<long>();
        long mappedValues = 0;
        long unmappedValues = data.ValuesWithoutEntry;
        foreach (var (entryId, count) in data.UsedEntries.OrderBy(e => e.Key))
        {
            if (data.Mappings.TryGetValue(entryId, out var newId) && !data.UnusableTargets.ContainsKey(newId))
            {
                mapped.Add(new VersionMigrationLookupRemapRow(field.Id, field.Code, entryId, newId));
                mappedValues += count;
            }
            else
            {
                unmappedIds.Add(entryId);
                unmappedValues += count;
            }
        }

        var complete = unmappedValues == 0;
        outcome.Report.Add(new LookupRemapReportItem(
            new VersionMigrationLookupTarget(VersionMigrationLookupRemaps.HeaderKind, field.Code),
            Applied: true,
            MappedValues: mappedValues,
            UnmappedValues: unmappedValues,
            MappedEntries: mapped.Count,
            UnmappedEntries: unmappedIds.Count,
            UnmappedEntryIds: [.. unmappedIds.Take(VersionMigrationLookupRemaps.MaxListed)],
            UnmappedTruncated: unmappedIds.Count > VersionMigrationLookupRemaps.MaxListed,
            TargetNotUsable:
            [
                .. data.UnusableTargets
                    .OrderBy(t => t.Key)
                    .Take(VersionMigrationLookupRemaps.MaxListed)
                    .Select(t => new LookupRemapNotUsable(t.Key, t.Value)),
            ],
            TargetNotUsablePart: Common.ListPart.Of(VersionMigrationLookupRemaps.MaxListed, data.UnusableTargets.Count)));

        if (!complete)
        {
            outcome.Unmapped += unmappedValues;
            outcome.Guarded += values;
            return false;
        }

        if (mappedValues == 0)
        {
            // Значень немає: переписувати нічого, але зміна довідника без даних нічого не псує.
            return false;
        }

        outcome.Rows.AddRange(mapped);
        outcome.Remapped += mappedValues;
        items.Add(new(path, "Remapped", ChangeClass.Safe, mappedValues,
            nameof(HeaderFieldDef.LookupRegistryDefId), Text(field.LookupRegistryDefId), Text(other.LookupRegistryDefId)));
        return true;
    }

    /// <summary>
    /// Precision/Scale колонки: РОЗШИРЕННЯ (<c>Widened</c>, клас Safe) переносить значення без перетворення;
    /// будь-що інше — <c>Modified</c> (Guarded), як і раніше.
    /// </summary>
    /// <remarks>
    /// Значення завжди лежать у <c>decimal(34,16)</c> (<c>CellValue.ValueNumeric</c>) і від Precision/Scale
    /// колонки не залежать — змінюється лише обмеження валідації. Тому розширення нічого не перетворює й не
    /// округлює: кожне значення, що проходило в старій колонці, проходить і в новій. <c>null</c> — «без межі».
    /// </remarks>
    private static void NumericFormat(
        List<VersionMigrationItem> items, string path, long values, ColumnDef from, ColumnDef to)
    {
        if (from.Precision == to.Precision && from.Scale == to.Scale)
        {
            return;
        }

        var widened = IsWidening(from.Precision, from.Scale, to.Precision, to.Scale);
        void Report(string field, byte? before, byte? after)
        {
            if (before == after)
            {
                return;
            }

            items.Add(new(path, widened ? "Widened" : "Modified", widened ? ChangeClass.Safe : ChangeClass.Guarded, values,
                field, Text(before), Text(after)));
        }

        Report(nameof(ColumnDef.Precision), from.Precision, to.Precision);
        Report(nameof(ColumnDef.Scale), from.Scale, to.Scale);
    }

    /// <summary>
    /// Нова пара не звужує стару: Precision не менша, Scale не менша і цілих розрядів
    /// (<c>Precision − Scale</c>) не менше. <c>null</c> = без межі: «стало null» завжди розширення,
    /// «було null, стало число» — звуження.
    /// </summary>
    private static bool IsWidening(byte? precisionBefore, byte? scaleBefore, byte? precisionAfter, byte? scaleAfter)
    {
        var precisionOk = precisionAfter is null || (precisionBefore is { } pb && precisionAfter >= pb);
        var scaleOk = scaleAfter is null || (scaleBefore is { } sb && scaleAfter >= sb);
        if (!precisionOk || !scaleOk)
        {
            return false;
        }

        // Є межа Scale в новій колонці (отже й у старій): цілих розрядів не меншає.
        // Precision у новій без межі, а Scale з межею — довільно багато цілих розрядів, також ок.
        if (precisionAfter is { } pa && scaleAfter is { } sa)
        {
            return precisionBefore is { } p0 && scaleBefore is { } s0 && pa - sa >= p0 - s0;
        }

        return true;
    }

    private static void Guarded<T>(
        List<VersionMigrationItem> items, string path, long values, string field, T from, T to)
    {
        if (EqualityComparer<T>.Default.Equals(from, to))
        {
            return;
        }

        items.Add(new(path, "Modified", ChangeClass.Guarded, values, field, Text(from), Text(to)));
    }

    /// <summary>V-6: місце колонки в році для порівняння: <c>none</c> або номер місяця.</summary>
    private static string MonthPlacement(ColumnDef column)
        => column.IsMonthColumn
            ? (column.MonthNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?")
            : "none";

    private static void PresentationDiff<T>(List<VersionMigrationItem> items, string path, string field, T from, T to)
    {
        if (EqualityComparer<T>.Default.Equals(from, to))
        {
            return;
        }

        items.Add(new(path, "Presentation", ChangeClass.Presentation, 0, field, Text(from), Text(to)));
    }

    private static void PresentationDiff(
        List<VersionMigrationItem> items, string path, string field, LocalizedText? from, LocalizedText? to)
    {
        var a = Flatten(from);
        var b = Flatten(to);
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return;
        }

        items.Add(new(path, "Presentation", ChangeClass.Presentation, 0, field, a, b));
    }

    /// <summary>Підпис усіма мовами одним рядком у стабільному порядку — для порівняння і звіту.</summary>
    private static string Flatten(LocalizedText? text)
        => text is null
            ? string.Empty
            : string.Join("; ", text.Values
                .Where(v => !string.IsNullOrEmpty(v.Value))
                .OrderBy(v => v.Key, StringComparer.Ordinal)
                .Select(v => $"{v.Key}: {v.Value}"));

    private static string? Text<T>(T value)
        => value switch
        {
            null => null,
            IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };
}
