using System.Globalization;
using ClosedXML.Excel;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Adapters.Excel;

/// <summary>
/// Будує diff між книгою <c>.xlsx</c> і поточними даними документа.
/// </summary>
/// <remarks>
/// ⚠ Виділений з <see cref="ExcelImporter"/> навмисно: порівняння — це те, що
/// має бути перевірним без книги, без бази і без прав. Обчислення diff і його
/// застосування, змішані в одному методі, дають код, у якому неможливо
/// перевірити, що саме буде відхилено, не застосувавши це.
/// </remarks>
public sealed class ImportDiffBuilder
{
    /// <summary>
    /// Скільки змін має сенс показати в одному перегляді.
    /// </summary>
    /// <remarks>
    /// ⚠ Не оптимізація. Десять тисяч змін — це не імпорт правок, а підміна
    /// документа: переглянути такий diff людина не може, а «підтвердити не
    /// дивлячись» — саме те, від чого перегляд і захищає (ФВ-4.3).
    ///
    /// ⛔ Стеля на ТАБЛИЦЮ, і перевищення — відмова всього перегляду
    /// (<see cref="ImportMessageKeys.TooManyChanges"/>), а не обрізання до
    /// перших <see cref="MaxChanges"/> (L6-01).
    /// </remarks>
    public const int MaxChanges = 5_000;

    /// <summary>Порівнює блок книги з поточними даними.</summary>
    /// <param name="worksheet">Аркуш книги.</param>
    /// <param name="block">Блок таблиці з карти книги.</param>
    /// <param name="periodKey">Період книги; він же ключ партиції.</param>
    /// <param name="table">Опис таблиці зі знімка.</param>
    /// <param name="decisions">Рішення про доступ на комірки зрізу.</param>
    /// <param name="lookups">Коди записів довідників: <c>RegistryDefId</c> → код → <c>Id</c>.</param>
    /// <param name="rowIds">Ідентифікатори рядків цієї таблиці: <c>RowKey</c> → <c>TableRow.Id</c>.</param>
    /// <param name="versions">Версії рядків цієї таблиці: <c>RowKey</c> → <c>rowversion</c> у Base64.</param>
    /// <param name="current">Поточний зріз комірок цієї таблиці.</param>
    /// <param name="canReadColumn">
    /// Чи бачить той, хто імпортує, колонку (<c>DocumentReadScope.CanReadColumn</c>, S6);
    /// <c>null</c> — бачить усі.
    /// </param>
    /// <param name="culture">
    /// Культура користувача для числа, набраного в книзі ТЕКСТОМ (рішення
    /// 2026-09-29, <see cref="NumberCulture"/>); <c>null</c> — Invariant.
    /// Числові комірки Excel читаються числом і від культури не залежать.
    /// </param>
    /// <param name="unusableLookups">
    /// ⛔ Y5-03. Записи довідників, які застосування відхилило б за <c>C7</c>
    /// (видалений, вимкнений, нечинний на кінець періоду): <c>Id</c> → ключ тексту
    /// відмови перегляду; <c>null</c> — немає таких (або викликач їх не рахує).
    /// </param>
    /// <param name="ambiguousLookups">
    /// Permits PRMG: ціль-група, голий номер дозволу якої збігається в кількох типах: ціль → номер → кандидати
    /// («номер — тип; …»). Такий код ВІДМОВЛЯЄТЬСЯ з переліком кандидатів, без пріоритету типу; `null` - немає.
    /// </param>
    /// <param name="hiddenLookups">
    /// C-12: коди записів, яких профіль НЕ може обрати (ціль → код → <c>Id</c>). Розпізнаються лише як
    /// НЕЗМІНЕНЕ поточне значення комірки; `null` — немає.
    /// </param>
    /// <remarks>
    /// ⛔ Q-168 (аудит фази 2, продуктивність). Метод БІЛЬШЕ НЕ ходить у базу
    /// сам — <paramref name="rowIds"/>, <paramref name="versions"/> і
    /// <paramref name="current"/> викликач читає ОДНИМ пакетним запитом на
    /// ВСІ таблиці книги (<c>ExcelImporter.PreviewAsync</c>), а не по одному
    /// на кожну з ~90. Це узгоджує клас із власним призначенням, названим у
    /// коментарі типу: порівняння перевірне БЕЗ бази.
    /// </remarks>
    public TableDiff Build(
        IXLWorksheet worksheet,
        ExcelTableBlock block,
        int periodKey,
        TableDef table,
        IReadOnlyDictionary<CellAddress, EditDecision> decisions,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, long>> lookups,
        IReadOnlyDictionary<string, long> rowIds,
        IReadOnlyDictionary<string, string> versions,
        IReadOnlyList<CellRecord> current,
        Func<int, bool>? canReadColumn = null,
        CultureInfo? culture = null,
        IReadOnlyDictionary<long, string>? unusableLookups = null,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>>? ambiguousLookups = null,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, long>>? hiddenLookups = null)
    {
        ArgumentNullException.ThrowIfNull(worksheet);

        culture ??= CultureInfo.InvariantCulture;
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(decisions);

        var period = new PeriodKey(periodKey);

        // ⛔ C-4 (аудит 2026-11): формула КОМІРКИ/РЯДКА (WW-02) стоїть у ВХІДНІЙ колонці, і експорт пише її в
        // комірку (`ExcelExporter.WriteFormulas`) так само, як колонкову, — те саме правило `V-10` нижче. Доти
        // Excel перераховував її кешоване значення після правки входу, і `Deny(CalculatedCell)` відхиляв усю
        // книгу. Формули з ручним значенням (D-461) сюди не входять — їх веде гілка `replacesFormula`.
        var formulaCells = table.Formulas
            .Where(f => !f.IsDeleted && f.Scope != FormulaScope.Column && f.ColumnDefId is not null && !f.AllowManualOverride)
            .Select(f => (RowKey: Ecr.Application.Recalculation.FormulaOutputs.RowKeyOf(table, f), ColumnDefId: f.ColumnDefId!.Value))
            .Where(t => t.RowKey is not null)
            .ToHashSet();

        // ⛔ CNT-1: УСІ комірки, куди експорт пише формулу (`ExcelExporter.WriteFormulas`: кожна неудалена формула з
        // колонкою — колонкова на всі рядки, інша — на свій рядок), включно з формулами D-461. Формула без збереженого
        // результату саме там — наша власна, а не значення людини (див. гілку в циклі нижче).
        var systemFormulas = table.Formulas.Where(f => !f.IsDeleted && f.ColumnDefId is not null).ToList();
        var systemFormulaColumns = systemFormulas
            .Where(f => f.Scope == FormulaScope.Column)
            .Select(f => f.ColumnDefId!.Value)
            .ToHashSet();
        var systemFormulaCells = systemFormulas
            .Where(f => f.Scope != FormulaScope.Column)
            .Select(f => (RowKey: Ecr.Application.Recalculation.FormulaOutputs.RowKeyOf(table, f), ColumnDefId: f.ColumnDefId!.Value))
            .Where(t => t.RowKey is not null)
            .ToHashSet();

        // ⛔ Y5-01 (аудит 7): карта тримає ПОЗИЦІЇ рядків і колонок. Сортування,
        // вставка чи видалення рядка або колонки в Excel їх зсуває, і значення лягли б
        // у чужі рядки — зміною, що виглядає як звичайна правка. Розбіжність підпису
        // рядка чи заголовка колонки з відбитком експорту — відмова ВСІЄЇ таблиці, без
        // жодної зміни. Межі звірки — у `LayoutFingerprint`.
        if (LayoutFingerprint.FirstMismatch(worksheet, block) is { } moved)
        {
            return new TableDiff(
                block.TableInstanceId,
                periodKey,
                [],
                [
                    new ImportRejection(
                        moved.RowKey ?? "—", moved.ColumnCode ?? "—", "ECR-IMP-0422",
                        "Rows or columns of the table were sorted, inserted, deleted or relabelled in Excel after export: the table is not imported.",
                        table.Code, table.NameL10n, ImportMessageKeys.LayoutChanged, moved.Address),
                ],
                versions,
                []);
        }

        var byRowId = rowIds.ToDictionary(p => p.Value, p => p.Key);

        // ⚠ Комірки рядків поза переліком ключів відкидаються, а не зводяться
        // до спільного ключа з порожнім RowKey: два такі рядки дали б
        // однаковий ключ і `ToDictionary` упав би на дублікаті — посеред
        // перегляду імпорту, на даних, які виглядають звичайними.
        var values = current
            .Where(c => byRowId.ContainsKey(c.Address.TableRowId))
            .ToDictionary(c => (byRowId[c.Address.TableRowId], c.Address.ColumnDefId));

        var columnsById = table.Columns.ToDictionary(c => c.Id);

        // ✎ D-461: формули таблиці, що дозволяють ручне значення (зі знімка, без запитів).
        var overridePolicy = Ecr.Application.Documents.FormulaOverride.FormulaOverridePolicy.For(table);

        var changes = new List<ImportChange>();
        var rejected = new List<ImportRejection>();
        var overwritable = new List<ImportChange>();
        var hiddenDenied = new List<DeniedCellRef>();
        List<PeriodDeniedRef>? periodDenied = null;

        foreach (var row in block.Rows)
        {
            // ⛔ D1-02: рядок змінено в базі ПІСЛЯ експорту книги (версія в карті ≠
            // поточній). Книга без версії (вивантажена до D1-02) — `false`,
            // колишня поведінка, а перегляд попереджає (AN-118, R1-02).
            var changedSinceExport = row.Version is { } exported
                                      && versions.TryGetValue(row.RowKey, out var now)
                                      && !string.Equals(exported, now, StringComparison.Ordinal);

            foreach (var column in block.Columns)
            {
                if (!columnsById.TryGetValue(column.ColumnDefId, out var definition))
                {
                    continue;
                }

                var cell = worksheet.Cell(row.Number, column.Number);

                // ⚠ P3: адреса комірки книги — у КОЖНІЙ відмові, не лише поза
                // рядками (`V-10`). Ключ рядка `R17` людина в Excel не знайде,
                // адресу `F23` — одним переходом.
                var excelCell = cell.Address.ToString();

                // ⛔ S6 (ФВ-6.6): колонка, якої користувач не бачить, — ПЕРШОЮ і
                // без жодного погляду на її поточне значення. Далі йде
                // порівняння з ним (`Same`), і «незмінена — пропуск, змінена —
                // відмова» відповідало на питання «чи дорівнює приховане число
                // тому, що я вписав у книгу». Тепер відповідь залежить лише від
                // книги: порожньо — нічого, щось вписано — відмова правами
                // (записати в приховану колонку однаково не можна).
                if (canReadColumn is not null && !canReadColumn(definition.Id))
                {
                    // ⛔ CNT-1: без обчислення формули — формула без збереженого результату вважається вписаним (вона
                    // і є вписаним у книгу; доти `GetString()` обчислював її, щоб дізнатися, чи результат порожній).
                    if (!cell.IsEmpty()
                        && (ImportCellReader.IsFormulaWithoutResult(cell)
                            || ImportCellReader.Value(cell).ToString(CultureInfo.CurrentCulture).Trim().Length > 0))
                    {
                        rejected.Add(new ImportRejection(
                            row.RowKey, column.Code, "ECR-ACCS-0403",
                            $"Editing the cell is not allowed: {EditDenyReason.NoGrant}.",
                            table.Code, table.NameL10n, ImportMessageKeys.Denied(EditDenyReason.NoGrant), excelCell));
                        hiddenDenied.Add(new DeniedCellRef(row.RowKey, column.Code));
                    }

                    continue;
                }

                // ⛔ `V-10`. Формула в обчислюваній комірці — це те, що туди
                // поклав САМ експорт (`ExcelExporter.WriteFormulas`), а не
                // значення користувача: система однаково порахує комірку сама.
                // Порівнювати її кешований результат (а Excel перерахує його,
                // щойно користувач змінить вхідну комірку поруч) означало б
                // відхиляти кожну книгу, у якій змінили хоч одне вхідне число, —
                // і з «усе або нічого» Apply не ставав доступним ніколи.
                if (cell.HasFormula
                    && (IsCalculated(definition) || formulaCells.Contains((row.RowKey, column.ColumnDefId))))
                {
                    continue;
                }

                // ⛔ CNT-1 (аудит 2026-12): формула без збереженого результату НЕ обчислюється (`ImportCellReader`).
                // Стоїть там, де формулу кладе система (D-461: формула з ручним значенням у вхідній колонці; експорт
                // пише її без результату), — це не значення людини, як і `V-10` вище: пропуск, систему перерахує сама.
                // Деінде — відмова комірки: Excel результат зберігає завжди, тож таку книгу писала програма, а
                // прочитати порожнечу як «стерти» означало б мовчки записати не те, що людина бачила у файлі.
                if (ImportCellReader.IsFormulaWithoutResult(cell))
                {
                    if (systemFormulaColumns.Contains(column.ColumnDefId)
                        || systemFormulaCells.Contains((row.RowKey, column.ColumnDefId)))
                    {
                        continue;
                    }

                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, "ECR-CELL-0422",
                        "The cell holds a formula without a saved result: open the file in Excel, save it and import again.",
                        table.Code, table.NameL10n, ImportMessageKeys.FormulaWithoutResult, excelCell));

                    continue;
                }

                var incoming = Read(cell, definition, lookups, culture);
                var existing = values.GetValueOrDefault((row.RowKey, column.ColumnDefId))?.Value;

                // ⛔ C-12 (аудит 2026-11): код запису, якого профіль НЕ може обрати (Deny D-312, без `Registry.View`),
                // що збігається з ПОТОЧНИМ значенням комірки, — не новий вибір, а те, що експорт сам туди поклав.
                // Доти він ставав «нерозпізнаним кодом» і відхиляв усю книгу. Будь-який інший такий код — далі
                // звичайним шляхом (`ExpectsIdentifier`, як неіснуючий): оракула існування запису немає (S18).
                if (incoming is string hiddenCode
                    && definition.DataType == CellDataType.Lookup
                    && hiddenLookups is not null
                    && definition.LookupRegistryDefId is { } hiddenTarget
                    && hiddenLookups.TryGetValue(hiddenTarget, out var hiddenCodes)
                    && hiddenCodes.TryGetValue(hiddenCode, out var hiddenId)
                    && existing?.ValueRegistryEntryId == hiddenId)
                {
                    continue;
                }

                // ⛔ `V-10`. Обчислювані й read-only комірки порівнюються з
                // поточним значенням ТАК САМО, як вхідні, і відхиляються
                // (нижче) лише тоді, коли користувач їх ЗМІНИВ. Незмінена
                // обчислювана комірка експортованої книги пропускається мовчки:
                // вона не правка, а копія того, що система й так тримає.
                if (Same(incoming, existing, definition, culture))
                {
                    continue;
                }

                // ⚠ P1: значення оверлея — decimal до 16 знаків, а Excel зберігає
                // double (~15 значущих цифр): незмінена книга дала б «зміну» на
                // останніх розрядах. Для обчислюваної колонки рівність — з
                // відносним допуском 1e-12; справжня правка (навіть 1 одиниця
                // останнього видимого розряду) значно більша.
                if (IsCalculated(definition)
                    && incoming is decimal inNumber
                    && Current(existing, definition) is decimal calcNumber
                    && Math.Abs(inNumber - calcNumber) <= 1e-12m * Math.Max(1m, Math.Abs(calcNumber)))
                {
                    continue;
                }

                // ⛔ Обчислена комірка відхиляється ЗАВЖДИ і першою — навіть
                // якщо права дозволяють. Записане поверх формули значення
                // зникне при найближчому перерахунку, і користувач вирішить,
                // що система «загубила» його правку (ECR-CELL-4221).
                // ⛔ Обчислюваність береться з ЖИВОГО `ColumnDef`, а не з карти
                // воркбука (аудит 2026-09-16, §8.1). `column.IsCalculated`
                // зафіксовано на момент ЕКСПОРТУ; між експортом і повторним
                // імпортом адмін міг перепублікувати шаблон і зробити раніше
                // редаговану колонку обчислюваною — і прев'ю показувало б зміну
                // як застосовну, а `ApplyAsync` падав би пізніше.
                //
                // ✎ P3: причин розбіжності дві, і людині вони кажуть протилежне.
                // Комірка книги збігається з відбитком експорту — її не чіпали,
                // число змінила система (перерахунок після вивантаження): книга
                // застаріла, правити в ній нічого. Інакше — правку вніс користувач.
                // ✎ D-461: комірка формули, що ЗАРАЗ дозволяє ручне значення, і рішення доступу дозволило запис саме як
                // ручне значення (право `Document.OverrideFormula`, решта правил) — значення з книги стає ручним
                // значенням замість формули («буде замінено формулу» в перегляді), а не відмовою.
                // ✎ D-603: комірка, прив'язана до PI, — так само (`ViaSourceOverride`): значення з книги стає ручним значенням
                // замість PI з причиною «Excel import»; дозвіл прив'язки ще раз перевіряє запис під замком її рядка.
                var replacesFormula = rowIds.TryGetValue(row.RowKey, out var overrideRowId)
                    && decisions.TryGetValue(new CellAddress(period, overrideRowId, column.ColumnDefId), out var overrideDecision)
                    && overrideDecision.IsAllowed
                    && overrideDecision.ViaFormulaOverride
                    && (incoming is null || overrideDecision.ViaSourceOverride || overridePolicy.Allows(row.RowKey, definition));

                // ✎ P1 12.11 (рішення координатора): запис у перелік лишається (людина бачить, що значення з книги не
                // ляже), але це ПОПЕРЕДЖЕННЯ — `ExcelImporter.EnsureAllOrNothing` і клієнт (`ImportPanel.isCalculatedSkip`)
                // не рахують його відмовою, тож решта книги застосовується. Змін для цієї комірки в плані немає.
                if (IsCalculated(definition) && !replacesFormula)
                {
                    var stale = CalculatedCellFingerprint.Unchanged(row, block.Columns, column, cell);

                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, "ECR-CELL-4221",
                        stale
                            ? "The cell is calculated by the system and was recalculated after export: the workbook is out of date."
                            : "The cell is calculated by the system: the value from the file is not applied.",
                        table.Code, table.NameL10n,
                        stale ? ImportMessageKeys.CalculatedStale : ImportMessageKeys.Calculated,
                        excelCell));

                    continue;
                }

                // ⛔ Аудит 31.10 (F1, D-461). Комірка формули, яку можна замінити ручним значенням, але в книзі вона
                // та сама, що поклав ЕКСПОРТ (відбиток збігся), — НЕ правка людини: різниця «книга ≠ поточне» тут
                // означає лише, що система перерахувала комірку після вивантаження. Доти такий застарілий результат
                // формули ставав ручним значенням («Excel import»), і перерахунок далі обходив його назавжди. Тепер —
                // пропуск, як незмінена введена комірка (AN-118, «лише змінені комірки»): формула рахує далі, а
                // відмова `CalculatedStale` тут зупинила б увесь пакет («усе або нічого») через комірку, якої людина
                // не чіпала й записати яку ніхто не просить. Відбиток — за класифікацією колонки в карті ЕКСПОРТУ:
                // обчислювана тоді — `Calc`, введена (стала формулою пізніше) — `Cells`. ⚠ Книга без відбитків
                // (до P3/AN-118): обидва `Unchanged` дають `false` — розбіжність, як і доти, вважається правкою людини
                // й стає ручним значенням; перегляд показує її як `replacesFormula`, тож людина бачить, що замінить.
                if (replacesFormula
                    && (CalculatedCellFingerprint.Unchanged(row, block.Columns, column, cell)
                        || EnteredCellFingerprint.Unchanged(row, block.Columns, column, cell)))
                {
                    continue;
                }

                // ⛔ AN-118 (R1-01, HU-14 Q2 — «лише змінені комірки»). У рядку,
                // зміненому після експорту, комірка, що збігається з відбитком
                // ЕКСПОРТУ, — не правка людини: це значення, яке лишилося в книзі
                // з вивантаження. Різниця «книга ≠ поточне» в ній — чужа пізніша
                // правка (інша людина, інтеграція), і її не можна ні повернути
                // перезаписом рядка (AN-114), ні закріпити як людську
                // (`ImportOverwrite` у `HumanOriginsSql` → `KeepManual`). Тож —
                // ані зміни, ані конфлікту, ані відмови: чуже значення лишається.
                // ⚠ Без відбитка (книга до AN-118) `Unchanged` дає `false`, і
                // комірка йде далі колишнім шляхом — конфліктом рядка.
                if (changedSinceExport && EnteredCellFingerprint.Unchanged(row, block.Columns, column, cell))
                {
                    continue;
                }

                // ✎ ФВ-9.16b (D-109): імпорт `.xlsx` ОКРУГЛЯЄ до `ColumnDef.Scale`
                // (`AwayFromZero`), а не відмовляє, як ручне введення й `PATCH`.
                // Округлюється в ПРЕВ'Ю: застосування бере `NewValue` з плану, тож
                // «показано» і «записано» — те саме число, і `PATCH` приймає його
                // (`ColumnDef.ValidateValue`, п. 7, бачить уже кругле). Порівняння
                // з наявним — двічі: до округлення (незмінена книга з історичним
                // значенням понад Scale не стає «зміною») і після (`1.234` → `1.23`
                // при наявному `1.23` — не зміна). Обчислювані відсіяні вище.
                var fromFile = incoming;
                incoming = RoundToColumnScale(incoming, definition);

                // ✎ ФВ-9.16b: округлення видно в перегляді — людина має знати, що
                // записано не те число, яке стоїть у її книзі. `1.230` → `1.23`
                // числом не змінюється, тож позначки не дає.
                var roundedFrom = fromFile is decimal before && incoming is decimal after && before != after
                    ? fromFile
                    : null;

                if (Same(incoming, existing, definition, culture))
                {
                    continue;
                }

                if (!rowIds.TryGetValue(row.RowKey, out var rowId))
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, "ECR-ROW-0404",
                        "The document has no row with this key: import does not create rows.",
                        table.Code, table.NameL10n, ImportMessageKeys.NoRow, excelCell));

                    continue;
                }

                var address = new CellAddress(period, rowId, column.ColumnDefId);

                // ⚠ Заборонені комірки НЕ застосовуються і показуються
                // переліком (ФВ-4.4). Мовчазне пропускання виглядало б як
                // успішний імпорт, після якого частина чисел не змінилася.
                //
                // ⛔ F-30: діагностика — англійською і з причиною-кодом, без
                // `decision.Detail`. Та буває готовим українським реченням
                // («Сеанс симуляції користувача …»), і саме воно їхало в
                // `message` відповіді поруч із ключем. Людині текст дає ключ
                // (`deny.<причина>` — той самий, що в підказці сітки).
                if (decisions.TryGetValue(address, out var decision) && !decision.IsAllowed)
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, "ECR-ACCS-0403",
                        $"Editing the cell is not allowed: {decision.Reason}.",
                        table.Code, table.NameL10n, ImportMessageKeys.Denied(decision.Reason), excelCell));

                    // ✎ P53 (слово людини 12.10 «все або нічого» + P2-A): ЗМІНА значення в місячній колонці ІНШОГО місяця,
                    // що закритий/поданий/погоджений, відмовляє ВЕСЬ пакет при застосуванні (`ExcelImporter.EnsureAllOrNothing`).
                    // ⚠ Сюди доходить лише змінена комірка: незмінена відсіяна `Same` вище і шуму не дає.
                    if (decision.ColumnPeriod is { } columnPeriod
                        && columnPeriod != periodKey
                        && decision.Reason is EditDenyReason.PeriodClosed
                            or EditDenyReason.DocumentSubmitted
                            or EditDenyReason.DocumentApproved)
                    {
                        (periodDenied ??= []).Add(new PeriodDeniedRef(row.RowKey, column.Code, decision.Reason.ToString()));
                    }

                    continue;
                }

                // ⛔ Ціла частина понад межу сховища (`decimal(34,16)`, 18
                // розрядів) — відмова в ПРЕВ'Ю, а не зміна. Інакше вона
                // доходила б до застосування, і там `CellValueReader` відхиляв
                // увесь пакет — користувач дізнавався б про одну комірку ціною
                // відмови всієї книги, вже після того, як погодився на прев'ю.
                // На відміну від хвоста після коми (нормалізується вище), тут
                // округлювати нема до чого: число просто не вміщується.
                if (incoming is decimal number && !CellValueReader.IntegerPartFits(number))
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, CellValueReader.TypeMismatch,
                        $"The number has more than {CellValueReader.StorageIntegerDigits} digits before the decimal point: storage cannot hold it.",
                        table.Code, table.NameL10n, ImportMessageKeys.IntegerDigits, excelCell));

                    continue;
                }

                // ⛔ ФВ-9.16b: точність — ПІСЛЯ округлення до `Scale`, тим самим
                // правилом, що п. 7 `ColumnDef.ValidateValue` на застосуванні.
                // Округлення може додати розряд (`99.999` → `100.00` при `(4,2)`),
                // і таке число доходило б до `PATCH`, що відхиляв усю книгу вже
                // після погодженого перегляду. Відмова — тут, однією коміркою.
                if (incoming is decimal fitted
                    && definition.DataType == CellDataType.Decimal
                    && !definition.FitsPrecision(fitted))
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, CellValueReader.TypeMismatch,
                        $"The number does not fit the column precision ({definition.Precision}, scale {definition.Scale}) after rounding to the column scale.",
                        table.Code, table.NameL10n, ImportMessageKeys.Precision, excelCell));

                    continue;
                }

                // ⛔ RC5: текст довший за стовпець сховища (`ColumnDef.MaxStringLength`)
                // — відмова в ПЕРЕГЛЯДІ однією коміркою. Інакше він ставав звичайною
                // зміною, а застосування відхиляло увесь пакет (422), вже після
                // погодженого перегляду.
                if (incoming is string { Length: > ColumnDef.MaxStringLength }
                    && definition.DataType == CellDataType.String)
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, CellValueReader.TypeMismatch,
                        $"The text is longer than {ColumnDef.MaxStringLength} characters: storage cannot hold it.",
                        table.Code, table.NameL10n, ImportMessageKeys.ValueTooLong, excelCell));

                    continue;
                }

                // ⛔ F-06: тип перевіряє ТОЙ САМИЙ читач, що й запис
                // (`CellValueReader.Read` у `PatchCellsHandler`). Доти `abc` у
                // числовій колонці ставав звичайною зміною, Apply був активний, а
                // застосування відповідало 422 «expects a number» — на всю
                // книгу, вже після того, як людина погодилася на перегляд.
                //
                // ⛔ `C1`: рядок у числовій колонці — це те, що `ReadNumber`
                // свідомо НЕ прочитав числом (напр. «1,234» у en-US чи
                // «1,23,4»). Відмова з діагностикою ставиться тут, тим самим
                // ключем; прийняте число (напр. «1,234.5» у en-US, «1 234,5» у
                // ru) іде далі вже `decimal`, тож застосування (зокрема у фоновій
                // задачі) культури не потребує.
                // ⛔ Y5-03 (аудит 7): код, якого немає серед записів довідника колонки, —
                // відмова в ПЕРЕГЛЯДІ. Доти він лишався рядком, а `CellValueReader.Identifier`
                // приймав цифровий рядок як Id: людина, що бачила в переліку змін Id («205 →
                // 11») і вписала в книгу число, тихо отримувала посилання на запис 11 — а
                // одруківка в Id не ловилася нічим. Коди записів (`EcrCode`) починаються з
                // літери, тож цифри кодом не бувають. Незмінений Id осиротілого посилання
                // (експорт пише його числом) відсіяв `Same` вище.
                if (definition.DataType == CellDataType.Lookup && incoming is string)
                {
                    if (ambiguousLookups is not null
                        && definition.LookupRegistryDefId is { } ambiguousTarget
                        && ambiguousLookups.TryGetValue(ambiguousTarget, out var ambiguousCodes)
                        && ambiguousCodes.TryGetValue(incoming.ToString()!, out var candidates))
                    {
                        rejected.Add(new ImportRejection(
                            row.RowKey, column.Code, CellValueReader.TypeMismatch,
                            "The permit number matches several permit types of the group; write it as 'number \u2014 type'. Candidates: " + candidates + ".",
                            table.Code, table.NameL10n, ImportMessageKeys.AmbiguousPermitNumber, excelCell));

                        continue;
                    }
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, CellValueReader.TypeMismatch,
                        "No entry with this code in the column's registry.",
                        table.Code, table.NameL10n, ImportMessageKeys.ExpectsIdentifier, excelCell));

                    continue;
                }

                // ⛔ Y5-03 (C7 у перегляді): запис, який застосування відхилило б
                // (`PatchCellsHandler.CheckLookupStandings` — 4223 на ВСЮ книгу, вже після
                // погодженого перегляду), — відмова однієї комірки тут.
                if (definition.DataType == CellDataType.Lookup
                    && incoming is long entryId
                    && unusableLookups is not null
                    && unusableLookups.TryGetValue(entryId, out var unusable))
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, "ECR-CELL-4223",
                        "The registry entry cannot be chosen: it is deleted, switched off or not valid on the last day of the period.",
                        table.Code, table.NameL10n, unusable, excelCell));

                    continue;
                }

                if (incoming is string raw && IsNumeric(definition))
                {
                    var ambiguous = CultureNumberReader.Read(raw, culture).Kind == NumberTextKind.Ambiguous;

                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, CellValueReader.TypeMismatch,
                        ambiguous
                            ? "The value does not match the column type: ambiguous separator, the comma may be thousands or decimal."
                            : "The value does not match the column type.",
                        table.Code, table.NameL10n, ImportMessageKeys.ExpectsNumber, excelCell));

                    continue;
                }

                if (TypeMismatch(incoming, definition, culture) is { } mismatch)
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, CellValueReader.TypeMismatch, mismatch.Message,
                        table.Code, table.NameL10n, mismatch.MessageKey, excelCell));

                    continue;
                }

                // ⛔ D1-02 (HU-13 Q1, варіант A). Рядок, змінений у базі ПІСЛЯ
                // експорту книги (версія в карті ≠ поточній), — конфлікт, а не
                // зміна. Доти різниця рахувалась «книга проти поточного», і
                // число, яке людина в книзі не чіпала, мовчки повертало чужу
                // пізнішу правку (журнал ще й записував її як `Import` цієї
                // людини). Версії перегляду (`versions`) стережуть лише вікно
                // «перегляд → застосування», тож без версії ЕКСПОРТУ це не ловилося.
                //
                // ⚠ Тут, останньою перевіркою перед зміною: конфліктом стає лише
                // те, що інакше було б записано. Комірка, яка й так збігається з
                // поточною, відмовою, правами чи типом — показується як була.
                //
                // ⚠ Книга без версії (вивантажена до цієї правки) — колишня
                // поведінка. Підроблена версія дає рівно те саме, тож вона не
                // обхід прав: ця перевірка стереже чесну людину від чужої правки,
                // а не систему від людини.
                //
                // ✎ AN-114 (D-338, «+ прапорець перезаписати»). Зміна, яку
                // конфлікт не пустив, лягає ще й у `overwritable` — окремий
                // перелік плану, НЕ в `changes`. Застосування бере її лише для
                // рядка, який людина явно назвала (`ImportApplyRequest.OverwriteRows`).
                // ⛔ Саме тут, ПІСЛЯ прав, типу й меж: у перелік потрапляє лише
                // те, що пройшло всі інші перевірки, тож прапорець перезапису
                // не обходить жодної іншої відмови — їх у переліку просто немає.
                // ⛔ AN-118: і лише комірки, які людина в книзі ЗМІНИЛА відносно
                // експорту, — незмінені відсіяні вище (`EnteredCellFingerprint`),
                // тож перезапис рядка пише тільки її правки.
                if (changedSinceExport)
                {
                    // ⛔ R1-05: конфліктна комірка теж рахується в стелю - вона йде і в `Rejected`, і в `Overwritable`, а
                    // `continue` нижче оминав перевірку `MaxChanges`: таблиця 3000 x 15 після інтеграції (піднімає версії
                    // рядків) давала 45 000 записів у кожному з двох переліків, тобто відповідь у десятки МБ.
                    if (changes.Count + overwritable.Count >= MaxChanges)
                    {
                        throw TooManyChanges(table);
                    }

                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, "ECR-CELL-0409",
                        "The row was changed after the workbook was exported: the value from the file is not applied.",
                        table.Code, table.NameL10n, ImportMessageKeys.RowChangedSinceExport, excelCell));

                    overwritable.Add(new ImportChange(
                        row.RowKey, column.Code, Display(existing, definition), incoming, table.Code, table.NameL10n,
                        roundedFrom)
                    {
                        ReplacesFormula = replacesFormula,
                    });

                    continue;
                }

                // ⛔ L6-01 (аудит 2026-10-03, DAT-05 «усе або нічого»). Доти тут
                // стояв `break` ЛИШЕ внутрішнього циклу на 5000-й зміні: решта
                // книги мовчки відкидалася, план для Apply містив перші 5000, а
                // Apply відповідав успіхом. Тепер зміна понад стелю — відмова
                // всього перегляду: план не зберігається, застосувати нічого.
                if (changes.Count + overwritable.Count >= MaxChanges)
                {
                    throw TooManyChanges(table);
                }

                changes.Add(new ImportChange(
                    row.RowKey, column.Code, Display(existing, definition), incoming, table.Code, table.NameL10n,
                    roundedFrom)
                {
                    ReplacesFormula = replacesFormula,
                });
            }
        }

        return new TableDiff(block.TableInstanceId, periodKey, changes, rejected, versions, overwritable, hiddenDenied, periodDenied);
    }

    /// <summary>
    /// Відмова читача запису для значення з книги; <c>null</c> — значення
    /// ляже в комірку.
    /// </summary>
    /// <remarks>
    /// ⚠ Ключ відмови — ІМПОРТНИЙ (<see cref="ImportMessageKeys.TypeMismatch"/>):
    /// ключ читача несе в тексті «Column "{columnCode}"», а рядок переліку
    /// перегляду вже має колонку окремим стовпцем і підстановок не передає.
    /// </remarks>
    private static (string Message, string? MessageKey)? TypeMismatch(
        object? incoming, ColumnDef definition, CultureInfo culture)
    {
        try
        {
            _ = CellValueReader.Read(incoming, definition, culture);

            return null;
        }
        catch (Ecr.Application.Errors.BusinessRuleException error)
            when (string.Equals(error.ErrorCode, CellValueReader.TypeMismatch, StringComparison.Ordinal))
        {
            var readerKey = error.Details?.GetValueOrDefault("messageKey") as string;

            // T2-13: ключ каталогу не вживається в людський текст — його несе окреме поле messageKey.
            return ("The value does not match the column type.",
                    ImportMessageKeys.TypeMismatch(readerKey));
        }
    }

    /// <summary>Читає значення з книги у формі, придатній для <c>PatchCell</c>.</summary>
    /// <remarks>
    /// ⚠ Тип диктує <c>ColumnDef</c>, а не те, чим Excel вважає вміст комірки.
    /// Excel радо віддає число як текст і навпаки, і довіра до нього
    /// перетворює числову колонку на текстову мовчки.
    /// </remarks>
    private static object? Read(
        IXLCell cell,
        ColumnDef definition,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, long>> lookups,
        CultureInfo culture)
    {
        if (cell.IsEmpty())
        {
            return null;
        }

        // ⛔ CNT-1: далі — лише значення з файлу (`ImportCellReader`), ні `GetString()`, ні `TryGetValue`, ні `DataType`
        // самої комірки: кожен із них обчислює формулу без збереженого результату. Текст — те саме, що давав
        // `GetString()` (поточна культура процесу), для комірки без формули — побайтно (`ClosedXmlFormulaEvaluationTests`).
        var value = ImportCellReader.Value(cell);
        var raw = value.ToString(CultureInfo.CurrentCulture);
        var text = raw.Trim();

        switch (definition.DataType)
        {
            // ✎ 2026-09-29: ціле, набране текстом із розрядами («1 234»,
            // «1,234» у en-US), — за культурою користувача, і далі вже `int`:
            // застосування (можливо, у фоновій задачі) культури не потребує.
            //
            // ⛔ Y5-08: ціле ПОЗА int32 (5 000 000 000: літри, тенге) - законне значення колонки Int: сховище -
            // `ValueNumeric decimal(34,16)`, і `ColumnDef.ValidateValue` перевіряє лише цілість. Доти воно
            // лишалося РЯДКОМ, а `Same` для Int порівнює лише число з числом, тож незмінена книга давала фантомну
            // «зміну» `5000000000 → "5000000000"` на кожному імпорті (перегляд, конфлікти D1-02, стеля змін).
            // Тепер таке число читається `decimal` (як рядок із цифрами й раніше - у межах int32 лишається `int`).
            case CellDataType.Int:
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
                {
                    return integer;
                }

                return ReadNumber(value, text, culture) is { } whole && decimal.Truncate(whole) == whole
                    ? (whole is >= int.MinValue and <= int.MaxValue ? (object)(int)whole : whole)
                    : text;

            // ⛔ `V-10`: обчислювані колонки (`Formula`, `Calculated`) тримають
            // ЧИСЛО (`ValueNumeric`) і експортуються числом — і читаються так
            // само. Доти вони падали в `default` і читалися текстом, тож
            // `Same()` порівнював «10» з `ValueString`, якого в них немає, і
            // КОЖНА непорожня обчислювана комірка незміненої книги ставала
            // відмовою.
            case CellDataType.Decimal or CellDataType.Formula or CellDataType.Calculated:
                // ⛔ `U-23`: двійковий хвіст Excel нормалізується ТУТ, явно і
                // до прев'ю, а не мовчки в сховищі. `0.1 + 0.2` в аркуші — це
                // `0.30000000000000004` (17 знаків), а сховище тримає 16
                // (`CellValueReader.StorageScale`). Сервер ручне введення з
                // таким хвостом відхиляє, тож без цього кроку один такий
                // осередок валив би застосування всієї книги. Тут округлюється
                // лише до масштабу СХОВИЩА — тобто рівно те, що сховище однаково
                // відкинуло б; до `ColumnDef.Scale` колонки округлює `Build`
                // (`RoundToColumnScale`, ФВ-9.16b). Округлене значення
                // видно в прев'ю як «нове», і воно ж — те, що буде записано й
                // потрапить у журнал.
                return ReadNumber(value, text, culture) is { } number
                    ? decimal.Round(number, CellValueReader.StorageScale, MidpointRounding.AwayFromZero)
                    : text;

            case CellDataType.Bool:
                return bool.TryParse(text, out var flag) ? flag : text;

            case CellDataType.Date:
                // ⛔ Розбір тексту — через `CellDateParser`, а не голий
                // `DateTime.TryParse(…, InvariantCulture, …)` (аудит
                // 2026-09-16, §8.2): InvariantCulture читає `M.d.yyyy`, тож
                // `"1.4.2024"` ставало 4 СІЧНЯ, а не 1 квітня. Українець, що
                // вводить дату в природному порядку `d.MM.yyyy` (звичне при
                // копіюванні або ручному вводі в не-Excel-нативну Date-комірку),
                // отримував тихо неправильну дату без попередження — а це дата
                // виміру, що визначає період звітності. Те саме виправлено в
                // `CellValueReader`: один розбір на обидва шляхи введення.
                return value.TryConvert(out DateTime date)
                    ? date
                    : Ecr.Domain.Services.CellDateParser.TryParse(text, out var parsed)
                        ? parsed
                        : text;

            case CellDataType.Lookup:
                // Код повертається в ідентифікатор тут: далі по шляху запису
                // код нічого не означає, а нерозпізнаний код має лишитися
                // видимим, а не перетворитися на нуль.
                //
                // ⛔ Довідник береться з ЖИВОГО `ColumnDef`, не з карти воркбука
                // (аудит §8.1). Застарілий `column.LookupRegistryDefId` із
                // моменту експорту, що випадково збігся з ІНШИМ довідником у
                // знімку, тихо резолвив введений користувачем код у сутність
                // ЧУЖОГО довідника — без помилки, з неправильними даними в базі.
                //
                // ⛔ `C1`: код, що в книзі лежить ЧИСЛОМ (1.5), береться
                // інваріантним записом, а не `GetString()`: той форматує
                // `double` поточною культурою СЕРВЕРА, і на uk-UA «1.5» ставало
                // «1,5» — коду, якого в довіднику немає.
                var code = LookupCode(value, text);

                return definition.LookupRegistryDefId is { } registryId
                       && lookups.TryGetValue(registryId, out var entries)
                       && entries.TryGetValue(code, out var entryId)
                    ? entryId
                    : code;

            case CellDataType.Unit:
                // ⛔ Явна гілка Unit (аудит 2026-09-16, §8.3). Unit-значення
                // живе в `ValueUnitId` — число, — а без цієї гілки воно падало в
                // `default` і читалося ТЕКСТОМ. Разом із такою ж прогалиною в
                // `Same()` це давало «змінено» на КОЖНІЙ непорожній Unit-комірці
                // кожного імпорту, навіть при повторному імпорті незмінного
                // експорту: прев'ю засмічувалося, і довіряти йому ставало
                // неможливо.
                return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unitId)
                    ? unitId
                    : text;

            default:
                // ⛔ Y5-05 (аудит 7): текст — ЯК У КНИЗІ, без `Trim()`. Ні сітка, ні PATCH
                // текст не обрізають, тож у базі бувають значення з пробілом на краю
                // («ТОО Альфа »), і експорт пише їх точно. Обрізка на читанні давала на
                // незміненій книзі «зміну» `"ТОО Альфа " → "ТОО Альфа"` (на екрані
                // невидиму), а Apply тихо переписував текст. Рядок із самих пробілів —
                // порожнеча, як і в відбитках (`CalculatedCellFingerprint.Canonical`);
                // `Same` вважає його рівним такому ж (чи порожньому) поточному.
                //
                // ⛔ Y5-06 (хвіст C1): ЧИСЛО в текстовій колонці (Excel перетворив набране
                // «12.50») — інваріантним найкоротшим записом, як код у `LookupCode`, а не
                // `GetString()`: той форматує double культурою СЕРВЕРА, і на ru/uk/kk-сервері
                // у базу йшло «12,5», а на en — «12.5». Значення не залежить від машини API.
                if (value.Type == XLDataType.Number)
                {
                    return LookupCode(value, text);
                }

                // ⛔ Z3-05 (хвіст Y5-06): набране в текстовій колонці `1.04.2024` чи `2024-04-01` Excel перетворює на
                // ДАТУ, а `GetString()` форматує її культурою процесу СЕРВЕРА (`01.04.2024 00:00:00` на ru/kk,
                // `4/1/2024 12:00:00 AM` на en): у базу йшов довгий рядок із часом, залежний від машини API. Дата -
                // інваріантним записом, як число вище: день без часу - `yyyy-MM-dd`, з часом - `yyyy-MM-dd HH:mm:ss`.
                if (value.Type == XLDataType.DateTime && value.TryConvert(out DateTime typed))
                {
                    return typed.TimeOfDay == TimeSpan.Zero
                        ? typed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                        : typed.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                }

                return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
    }

    /// <summary>Число з комірки дробової колонки; <c>null</c> — не число.</summary>
    /// <remarks>
    /// ⛔ Аудит `C1`. Числова комірка береться ЧИСЛОМ, не через
    /// <c>cell.GetString()</c>: той форматує <c>double</c> ПОТОЧНОЮ культурою, і
    /// на сервері з uk-UA 12.5 ставало «12,5», а розбір під Invariant з
    /// <c>AllowThousands</c> читав кому як роздільник тисяч — у базу йшло 125.
    ///
    /// ⚠ Не <c>(decimal)double</c>: той округлює до 15 значущих цифр, а Excel
    /// зберігає 17. Круговий <c>"R"</c> під Invariant дає найкоротший рядок, що
    /// повертає рівно той самий <c>double</c>, — тобто те саме, що доти давав
    /// текстовий шлях на сервері з крапкою, лише без залежності від культури.
    /// Для нього потрібен <c>AllowExponent</c>: 0.00001 — це «1E-05».
    ///
    /// ⚠ Текстова комірка лишається на розборі тексту, і до
    /// <c>NumberStyles.Number</c> додано <c>AllowExponent</c>: «1E-05», набране
    /// текстом, — однозначне число, а відмова на ньому — хибна.
    /// </remarks>
    private static decimal? ReadNumber(XLCellValue value, string text, CultureInfo culture)
    {
        if (value.Type == XLDataType.Number)
        {
            var raw = value.GetNumber();

            return double.IsFinite(raw)
                   && decimal.TryParse(
                       raw.ToString("R", CultureInfo.InvariantCulture),
                       NumberStyles.Float, CultureInfo.InvariantCulture, out var exact)
                ? exact
                : null;
        }

        // ✎ 2026-09-29 (рішення людини): текстова комірка читається за
        // культурою КОРИСТУВАЧА, а не за правилом «у книзі немає локалі» —
        // «1,234» у ru — це 1.234, у en-US — неоднозначно (відмова);
        // «1.234,5» у en-US — відмова. Правила — `CultureNumberReader`.
        return CultureNumberReader.Read(text, culture) is { Kind: NumberTextKind.Number, Value: var parsed }
            ? parsed
            : null;
    }

    /// <summary>
    /// Текст комірки для коду запису довідника й текстової колонки (Y5-06): число —
    /// інваріантним записом, текст — як є.
    /// </summary>
    private static string LookupCode(XLCellValue value, string text)
    {
        if (value.Type != XLDataType.Number)
        {
            return text;
        }

        var raw = value.GetNumber();

        return double.IsFinite(raw) ? raw.ToString("R", CultureInfo.InvariantCulture) : text;
    }

    /// <summary>Колонка тримає число (<c>ValueNumeric</c>).</summary>
    private static bool IsNumeric(ColumnDef definition)
        => definition.DataType is CellDataType.Decimal or CellDataType.Formula or CellDataType.Calculated;

    /// <summary>
    /// Округлює число з книги до <see cref="ColumnDef.Scale"/> колонки
    /// (ФВ-9.16b); усе інше повертає як є.
    /// </summary>
    /// <remarks>
    /// ⚠ Лише <see cref="CellDataType.Decimal"/> — так само, як п. 7
    /// <c>ColumnDef.ValidateValue</c>, що відхиляє ручне введення. Правило
    /// те саме (<c>AwayFromZero</c>), тож результат гарантовано проходить цю
    /// перевірку. <c>Scale</c> ≥ масштабу сховища нічого не округляє (число вже
    /// нормалізоване в <c>Read</c>) і не передається в <c>decimal.Round</c> —
    /// той не приймає понад 28. Округлення від уже нормалізованого до 16 знаків
    /// числа дає інше лише на хвості з 17+ знаків, якого в книзі не буває.
    /// </remarks>
    private static object? RoundToColumnScale(object? value, ColumnDef definition)
        => value is decimal number
           && definition.DataType == CellDataType.Decimal
           && definition.Scale is { } scale
           && scale < CellValueReader.StorageScale
            ? decimal.Round(number, scale, MidpointRounding.AwayFromZero)
            : value;

    /// <summary>Чи рахує комірки цієї колонки система — за ЖИВИМ визначенням.</summary>
    /// <remarks>
    /// ⚠ Те саме правило, що в <c>ExcelExporter.IsCalculated</c>, і навмисно те
    /// саме: прев'ю різниці й експорт мусять однаково відповідати на питання
    /// «цю комірку можна редагувати». Різниця між ними — це або відхилена
    /// правка, яку користувач вважав застосовною, або навпаки.
    /// </remarks>
    private static bool IsCalculated(ColumnDef column)
        => column.DataType is CellDataType.Formula or CellDataType.Calculated || column.IsReadOnly;

    /// <summary>Округлення до 15 значущих цифр — точності double Excel.</summary>
    internal static decimal RoundSignificant(decimal value)
    {
        if (value == 0m)
        {
            return 0m;
        }

        var magnitude = (int)Math.Floor(Math.Log10((double)Math.Abs(value))) + 1;
        var scale = Math.Clamp(15 - magnitude, 0, 28);

        return decimal.Round(value, scale, MidpointRounding.AwayFromZero);
    }

    /// <summary>Чи збігається значення з файлу з тим, що вже записано.</summary>
    /// <remarks>
    /// ⛔ `V-10`. Порівнюється з <see cref="Current"/> — тим самим значенням, яке
    /// експорт кладе в книгу (<c>ExcelExporter.WriteValue</c> бере поле ЗА ТИПОМ
    /// колонки), а не з усім <see cref="CellValueData"/>. Інакше комірка, що
    /// в базі непорожня, а в книзі порожня (порожній рядок <c>''</c>, або число в
    /// колонці дати), давала «зміну» на незміненій книзі — фантом
    /// <c>R4 C1 '' → —</c> на DOC-000001.
    /// </remarks>
    private static bool Same(object? incoming, CellValueData? existing, ColumnDef definition, CultureInfo culture)
    {
        var current = Current(existing, definition);

        if (incoming is string { Length: 0 })
        {
            incoming = null;
        }

        // ⛔ Y5-05: поточний текст із самих пробілів (рядком він буває лише в текстовій
        // колонці — `Current`) і порожня або «пробільна» комірка книги — обидва «нічого»
        // для людини. Інакше імпорт незміненої книги стирав би такий рядок.
        if (incoming is null && current is string spaces && string.IsNullOrWhiteSpace(spaces))
        {
            return true;
        }

        if (current is null || incoming is null)
        {
            return current is null && incoming is null;
        }

        return definition.DataType switch
        {
            // ⚠ Int — точно. Decimal/Formula/Calculated — рівність також за 15
            // значущими цифрами: Excel тримає double, тож 16-значний хвіст БД
            // (`8.1234567890123440`) у книзі стає `8.12345678901234` (P2).
            // Правка в 15-й значущій цифрі й вище лишається зміною.
            CellDataType.Int =>
                current is decimal intNumber
                && (incoming is decimal di ? intNumber == di : incoming is int ii && intNumber == ii),
            // ⛔ P1 (Аудит-2, doc 96, 12.11): текстовий результат формули, що ВИГЛЯДАЄ числом («6975» з REGFIELD,
            // «720» з місячної String-колонки `OperatingTimeReleaseOnColdVentYesNo_Mnn`), експорт пише текстом, а
            // `Read` для числової колонки розбирає текст у `decimal` — і рядок проти числа давав «не те саме» на
            // незміненій книзі (`importCalculatedStale` на всю книгу). Той самий розбір збереженого тексту тим самим
            // читачем (`CultureNumberReader`, культура користувача, масштаб сховища) — рівність незміненої книги.
            CellDataType.Decimal or CellDataType.Formula or CellDataType.Calculated =>
                current is string calculatedText
                    ? string.Equals(calculatedText, incoming as string, StringComparison.Ordinal) // AN-144
                      || (incoming is decimal fromText && TextAsNumber(calculatedText, culture) == fromText)
                    : current is decimal number
                      && (incoming is decimal d ? number == d || RoundSignificant(number) == RoundSignificant(d)
                          : incoming is int i && number == i),
            CellDataType.Bool => incoming is bool b && current is bool flag && flag == b,
            CellDataType.Date => incoming is DateTime t && current is DateTime date && date == t,
            // ⛔ Y5-03: осиротіле посилання (запису немає серед кодів довідника колонки)
            // експорт пише Id числом; незмінене воно повертається тим самим рядком цифр —
            // це не зміна, а не «нерозпізнаний код».
            CellDataType.Lookup => incoming is long id
                ? current is long entry && entry == id
                : incoming is string orphan && current is long stored
                  && string.Equals(orphan, stored.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal),

            // ⛔ Unit порівнюється за `ValueUnitId` (аудит §8.3). Без цієї гілки
            // порівняння йшло через `ValueString`, який для Unit-комірки
            // ЗАВЖДИ `null` — тож `Same()` повертав `false` для будь-якої
            // непорожньої Unit-комірки, і кожна з них позначалася зміненою.
            CellDataType.Unit => incoming is int unitId && current is int unit && unit == unitId,

            _ => string.Equals(current as string, incoming as string, StringComparison.Ordinal),
        };
    }

    /// <summary>
    /// Збережений текстовий результат формули, прочитаний як число ТИМ САМИМ правилом, що текстова комірка книги в
    /// <see cref="Read"/> (обрізка, <see cref="CultureNumberReader"/>, масштаб сховища); <c>null</c> — не число.
    /// </summary>
    private static decimal? TextAsNumber(string text, CultureInfo culture)
        => CultureNumberReader.Read(text.Trim(), culture) is { Kind: NumberTextKind.Number, Value: var parsed }
            ? decimal.Round(parsed, CellValueReader.StorageScale, MidpointRounding.AwayFromZero)
            : null;

    /// <summary>
    /// Поточне значення комірки в тій формі, у якій його бачить книга: поле за
    /// ТИПОМ колонки; порожній рядок і відсутнє поле — <c>null</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Порожній рядок і відсутність значення — одне й те саме для людини, і
    /// Excel не вміє їх розрізнити взагалі: порожня комірка книги повертається
    /// як «нічого», а не як <c>''</c>.
    /// </remarks>
    private static object? Current(CellValueData? value, ColumnDef definition)
    {
        if (value is null || value.IsEmpty)
        {
            return null;
        }

        return definition.DataType switch
        {
            CellDataType.Int or CellDataType.Decimal => value.ValueNumeric,

            // ✎ AN-144: текстовий результат обчислюваної колонки (`ValueString`, «No - Нет», Land_NAE) експорт пише
            // рядком (`ExcelExporter.WriteValue`); без цієї гілки поточне значення було `null`, незмінений експорт
            // давав `ECR-CELL-4221 importCalculatedStale` на кожній такій комірці.
            CellDataType.Formula or CellDataType.Calculated
                => value.ValueNumeric ?? (object?)(string.IsNullOrEmpty(value.ValueString) ? null : value.ValueString),
            CellDataType.Bool => value.ValueBool,
            CellDataType.Date => value.ValueDate,
            CellDataType.Lookup => value.ValueRegistryEntryId,
            CellDataType.Unit => value.ValueUnitId,
            _ => string.IsNullOrEmpty(value.ValueString) ? null : value.ValueString,
        };
    }

    /// <summary>Відмова перегляду: у таблиці книги змін більше за <see cref="MaxChanges"/>.</summary>
    private static BusinessRuleException TooManyChanges(TableDef table)
        => new(
            "ECR-IMP-0422",
            $"More than {MaxChanges} changes in table {table.Code}: the import is refused as a whole.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = ImportMessageKeys.TooManyChanges,
                ["tableCode"] = table.Code,
                ["maxChanges"] = MaxChanges,
            });

    /// <summary>Поточне значення у вигляді, придатному для показу в переліку змін.</summary>
    private static object? Display(CellValueData? value, ColumnDef definition) => Current(value, definition);
}

/// <summary>Diff однієї таблиці.</summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="Changes">Що зміниться.</param>
/// <param name="Rejected">Що відхилено і чому.</param>
/// <param name="RowVersions">
/// Версії рядків на момент перегляду — ними перевіряється, чи не змінив
/// хтось дані між переглядом і застосуванням.
/// </param>
/// <param name="Overwritable">
/// ✎ AN-114 (D-338). Зміни, які не потрапили в <paramref name="Changes"/> лише
/// через конфлікт «рядок змінено після експорту» (<see cref="ImportMessageKeys.RowChangedSinceExport"/>):
/// усі інші перевірки вони пройшли. Застосовуються тільки для рядків, які
/// людина явно позначила «перезаписати»; без позначки — як у AN-103, ніяк.
/// <c>null</c> — план, збережений до цієї правки.
/// </param>
/// <param name="HiddenDenied">
/// ✎ RC21 (EA-6, «все або нічого»). Комірки <paramref name="Rejected"/> з відмовою правами, що стоять у
/// колонках, яких користувач НЕ бачить (S6): вони лишаються в переліку відмов перегляду, але відмова
/// застосування їх не називає — лише рахує. <c>null</c> — план до цієї правки.
/// </param>
/// <param name="PeriodDenied">
/// ✎ P53. Змінені комірки місячних колонок ІНШОГО місяця (<c>MonthsInColumns</c>), відхилені станом ЦЬОГО місяця
/// (закритий / поданий / погоджений): вони відмовляють весь пакет при застосуванні. Незмінені сюди не потрапляють.
/// <c>null</c> — таких немає (або план до цієї правки).
/// </param>
public sealed record TableDiff(
    long TableInstanceId,
    int PeriodKey,
    IReadOnlyList<ImportChange> Changes,
    IReadOnlyList<ImportRejection> Rejected,
    IReadOnlyDictionary<string, string> RowVersions,
    IReadOnlyList<ImportChange>? Overwritable = null,
    IReadOnlyList<DeniedCellRef>? HiddenDenied = null,
    IReadOnlyList<PeriodDeniedRef>? PeriodDenied = null);

/// <summary>Змінена комірка, відхилена станом періоду її місячної колонки (P53): рядок, колонка, причина (<c>EditDenyReason</c>).</summary>
/// <param name="RowKey">Рядок.</param>
/// <param name="ColumnCode">Колонка.</param>
/// <param name="Reason">Причина відмови (<c>PeriodClosed</c> / <c>DocumentSubmitted</c> / <c>DocumentApproved</c>).</param>
public sealed record PeriodDeniedRef(string RowKey, string ColumnCode, string Reason);

/// <summary>Адреса комірки в плані імпорту: рядок і колонка таблиці.</summary>
/// <param name="RowKey">Рядок.</param>
/// <param name="ColumnCode">Колонка.</param>
public sealed record DeniedCellRef(string RowKey, string ColumnCode);

/// <summary>
/// Ключі текстів відмов прев'ю імпорту в каталозі (D-95, `V-10`).
/// </summary>
/// <remarks>
/// ⚠ Одне місце для обох класів адаптера (<see cref="ImportDiffBuilder"/> і
/// <see cref="ExcelImporter"/>): рядок кожного ключа лежить у <c>09-seed.sql</c>,
/// а клієнт перелічує їх літералами (<c>ImportPanel.rejectionText</c>).
/// </remarks>
public static class ImportMessageKeys
{
    /// <summary>
    /// ⛔ AN-118 (R1-02). Попередження перегляду (<c>ImportPreview.Warnings</c>):
    /// книгу вивантажено до того, як карта почала нести версії рядків і відбитки
    /// введених комірок. Значення, яких людина в книзі не чіпала, перегляд не
    /// відрізняє від її правок, тож вони можуть повернути новіші чужі.
    /// </summary>
    public const string OutdatedWorkbook = "import.outdatedWorkbook";

    /// <summary>Комірку рахує система, і користувач змінив її значення.</summary>
    public const string Calculated = "err.ECR-CELL-4221.importCalculated";

    /// <summary>
    /// Комірку рахує система, книгу не змінювали, але систему перерахували після
    /// експорту — книга застаріла (P3).
    /// </summary>
    public const string CalculatedStale = "err.ECR-CELL-4221.importCalculatedStale";

    /// <summary>
    /// ✎ P1 12.11: обчислювана комірка (<see cref="Calculated"/>, <see cref="CalculatedStale"/>) — попередження
    /// перегляду: значення з книги не застосовується, але застосування решти книги не зупиняє.
    /// </summary>
    /// <param name="messageKey">Ключ відмови перегляду.</param>
    /// <returns><c>true</c> — попередження обчислюваної комірки.</returns>
    public static bool IsCalculatedSkip(string? messageKey)
        => string.Equals(messageKey, Calculated, StringComparison.Ordinal)
           || string.Equals(messageKey, CalculatedStale, StringComparison.Ordinal);

    /// <summary>
    /// Рядок змінено в базі після експорту книги, і людина в книзі задала в
    /// ньому інше значення — конфлікт, а не перезапис чужої правки (D1-02).
    /// </summary>
    public const string RowChangedSinceExport = "err.ECR-CELL-0409.importRowChangedSinceExport";

    /// <summary>Рядка з ключем із файлу в документі немає.</summary>
    public const string NoRow = "err.ECR-ROW-0404.importNoRow";

    /// <summary>Значення стоїть поза рядками таблиці (під нею чи в таблиці без рядків).</summary>
    public const string OutsideRows = "err.ECR-ROW-0404.importOutsideRows";

    /// <summary>Ціла частина числа не вміщується в сховище.</summary>
    public const string IntegerDigits = "err.ECR-CELL-0422.importIntegerDigits";

    /// <summary>Число після округлення до <c>Scale</c> не вміщується в <c>Precision</c> колонки (ФВ-9.16b).</summary>
    public const string Precision = "err.ECR-CELL-0422.importPrecision";

    /// <summary>Текст із книги довший за стовпець сховища (<c>ColumnDef.MaxStringLength</c>).</summary>
    public const string ValueTooLong = "err.ECR-CELL-0422.importValueTooLong";

    /// <summary>Екземпляра таблиці з файлу немає в документі за цей період.</summary>
    public const string InstanceMissing = "err.ECR-IMP-0422.importInstanceMissing";

    /// <summary>Таблиці з файлу немає в чинній версії шаблону.</summary>
    public const string TableMissing = "err.ECR-IMP-0422.importTableMissing";

    /// <summary>
    /// Аркуша таблиці в книзі немає: його перейменовано або видалено після експорту (Y5-04).
    /// </summary>
    public const string SheetMissing = "err.ECR-IMP-0422.importSheetMissing";

    /// <summary>
    /// Підписи рядків чи заголовки колонок таблиці не збігаються з експортом: рядки чи
    /// колонки в Excel відсортовано, вставлено, видалено або перейменовано (Y5-01).
    /// </summary>
    public const string LayoutChanged = "err.ECR-IMP-0422.importLayoutChanged";

    /// <summary>Запис довідника з книги видалено (Y5-03, причина C7 у перегляді).</summary>
    public const string LookupDeleted = "err.ECR-CELL-4223.importDeletedEntry";

    /// <summary>Запис довідника з книги вимкнено (Y5-03, причина C7 у перегляді).</summary>
    public const string LookupInactive = "err.ECR-CELL-4223.importInactiveEntry";

    /// <summary>
    /// Запис довідника з книги не чинний на останній день періоду (Y5-03, причина C7 у перегляді).
    /// </summary>
    public const string LookupNotValidOnDate = "err.ECR-CELL-4223.importEntryNotValidOnDate";

    /// <summary>
    /// У таблиці книги змін більше за <see cref="ImportDiffBuilder.MaxChanges"/> —
    /// відмова всього перегляду (L6-01), а не мовчазне обрізання.
    /// </summary>
    public const string TooManyChanges = "err.ECR-IMP-0422.importTooManyChanges";

    /// <summary>Правка заборонена правами або станом — той самий текст, що в підказці сітки.</summary>
    public static string Denied(EditDenyReason reason) => $"deny.{reason}";

    /// <summary>Значення з книги не читається як число (F-06).</summary>
    public const string ExpectsNumber = "err.ECR-CELL-0422.importExpectsNumber";

    /// <summary>
    /// У комірці формула без збереженого результату: імпорт формул не обчислює (CNT-1), а Excel результат зберігає
    /// завжди — файл треба відкрити й зберегти в Excel.
    /// </summary>
    public const string FormulaWithoutResult = "err.ECR-CELL-0422.importFormulaWithoutResult";

    /// <summary>Значення з книги не читається як true/false.</summary>
    public const string ExpectsBoolean = "err.ECR-CELL-0422.importExpectsBoolean";

    /// <summary>Значення з книги не читається як дата.</summary>
    public const string ExpectsDate = "err.ECR-CELL-0422.importExpectsDate";

    /// <summary>Дата з книги з днем або місяцем спереду, порядок яких не визначити (Z3-02).</summary>
    public const string AmbiguousDate = "err.ECR-CELL-0422.importAmbiguousDate";

    /// <summary>Код із книги не знайдено серед записів довідника (або одиниць) колонки.</summary>
    public const string ExpectsIdentifier = "err.ECR-CELL-0422.importExpectsIdentifier";

    /// <summary>Номер дозволу з книги збігається в кількох типах групи: потрібен підпис «номер — тип» (PRMG).</summary>
    public const string AmbiguousPermitNumber = "err.ECR-CELL-0422.importAmbiguousPermitNumber";

    /// <summary>Код із книги не знайдено серед одиниць виміру (колонка Unit).</summary>
    public const string ExpectsUnit = "err.ECR-CELL-0422.importExpectsUnit";

    /// <summary>Імпортний ключ для відмови читача запису за ключем самого читача.</summary>
    /// <param name="readerKey"><c>messageKey</c> відмови <c>CellValueReader</c>.</param>
    /// <remarks>
    /// ⚠ Невідомий ключ читача (нова перевірка там) лишається як є — клієнт
    /// покаже загальну «комірку відхилено»: краще менш точний текст, ніж
    /// мовчазна зміна, на якій Apply впаде на всю книгу.
    /// </remarks>
    public static string? TypeMismatch(string? readerKey) => readerKey switch
    {
        "err.ECR-CELL-0422.expectsNumber" => ExpectsNumber,
        "err.ECR-CELL-0422.expectsBoolean" => ExpectsBoolean,
        "err.ECR-CELL-0422.expectsDate" => ExpectsDate,
        CellValueReader.AmbiguousDateMessageKey => AmbiguousDate,
        "err.ECR-CELL-0422.expectsIdentifier" => ExpectsIdentifier,
        "err.ECR-CELL-0422.expectsUnitIdentifier" => ExpectsUnit,
        "err.ECR-CELL-0422.tooManyIntegerDigits" => IntegerDigits,
        _ => readerKey,
    };
}
