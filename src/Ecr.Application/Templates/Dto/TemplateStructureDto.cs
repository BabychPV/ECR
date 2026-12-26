// src/Ecr.Application/Templates/Dto/TemplateStructureDto.cs

using Ecr.Application.Documents.Dto;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Templates.Dto;

/// <summary>
/// Структура версії — те, що віддається клієнту й кешується за ключем
/// <c>v{id}:r{rev}</c> (`ФВ-2.5`).
/// </summary>
/// <remarks>
/// ⚠ Ім'я лишилося з часів, коли ендпоінт бачив лише опубліковані версії:
/// тепер той самий <c>GET …/structure</c> обслуговує і чернетку — саме на
/// ньому редактор аркушів (<c>PUT …/sheets/{code}</c>) читає поточний склад.
/// </remarks>
/// <param name="TemplateVersionId">Версія шаблону.</param>
/// <param name="PresentationRevision">Ревізія презентаційного шару; частина ключа кешу.</param>
/// <param name="IsEditable">
/// Чи дозволяє стан версії структурну правку (<c>ФВ-7.1</c>). Рахує СЕРВЕР —
/// той самий прапорець, що й <see cref="TableRelationsDto.IsEditable"/>:
/// клієнт, який виводив би його зі статусу самостійно, тримав би другу копію
/// правила «опублікована незмінна».
/// </param>
/// <param name="Sheets">Аркуші в порядку <c>Ordinal</c>.</param>
/// <param name="GroupRules">
/// Правила складу за групами аркушів (<c>ФВ-3.2</c>), директива
/// "live-попередження про порушення SheetGroupRule". Клієнт
/// (<c>CreateDocumentModal.tsx</c>) рахує порушення локально при кожній
/// зміні вибору аркушів, щоб попередити ДО спроби зберегти — сервер
/// лишається останньою лінією правди через
/// <c>IDocumentStore.ValidateCompositionAsync</c>.
/// </param>
public sealed record TemplateStructureDto(
    int TemplateVersionId,
    int PresentationRevision,
    bool IsEditable,
    IReadOnlyList<SheetDto> Sheets,
    IReadOnlyList<SheetGroupRuleDto> GroupRules)
{
    /// <summary>Максимальна глибина дерева груп заголовків колонок (3 рівні).</summary>
    public int MaxHeaderGroupDepth { get; init; } = Ecr.Domain.Entities.Configuration.ColumnHeaderGroupDef.MaxDepth;

    /// <summary>
    /// D-474: розкладка версії. У чернетці (<see cref="IsEditable"/>) змінюється <c>PUT …/layout</c>; в опублікованій —
    /// лише показ (значок у редакторі).
    /// </summary>
    public Ecr.Domain.Enums.TemplateLayout Layout { get; init; }

    /// <summary>✎ B75: режим погодження версії; у чернетці змінюється <c>PUT …/workflow-mode</c>.</summary>
    public Ecr.Domain.Enums.WorkflowMode WorkflowMode { get; init; }
}

/// <summary>Група заголовків колонок таблиці (плоский список; дерево — через <c>ParentId</c>).</summary>
/// <param name="Id">Ідентифікатор групи.</param>
/// <param name="Code">Код — унікальний у таблиці, стабільний при клонуванні версії.</param>
/// <param name="ParentId">Батьківська група тієї ж таблиці; <c>null</c> — корінь.</param>
/// <param name="Ordinal">Порядок серед сусідів.</param>
/// <param name="LabelL10n">Підпис усіма мовами каталогу.</param>
public sealed record TemplateHeaderGroupDto(int Id, string Code, int? ParentId, int Ordinal, LocalizedText LabelL10n);

/// <summary>Одне правило складу документа для конкретної групи аркушів (<c>ФВ-3.2</c>).</summary>
/// <param name="SheetGroup">Група, якої стосується правило.</param>
/// <param name="RuleKind">
/// Вид правила: <c>0 RequiresAll</c>, <c>1 RequiresOne</c>, <c>2 Excludes</c>.
/// </param>
/// <param name="TargetGroup">Група-ціль; заповнена лише для <c>Excludes</c>.</param>
/// <remarks>
/// ⚠ Сервер сьогодні перевіряє (<c>DocumentStore.ValidateCompositionAsync</c>)
/// лише <c>RequiresAll</c> і <c>RequiresOne</c> — <c>Excludes</c> віддається
/// тут для повноти опису структури, але жоден шлях запису його ще не
/// застосовує. Клієнтське попередження навмисно дзеркалить рівно ту саму
/// пару правил, що й сервер: попереджати про те, чого сервер не перевіряє,
/// означало б розійтися з ним, а не підстрахувати його.
/// </remarks>
public sealed record SheetGroupRuleDto(string SheetGroup, byte RuleKind, string? TargetGroup);

/// <param name="Id">Ідентифікатор.</param>
/// <param name="Code">Код — ідентичність аркуша й адреса в <c>PUT …/sheets/{code}</c>.</param>
/// <param name="NameL10n">Назва аркуша всіма мовами каталогу.</param>
/// <param name="Ordinal">Порядок відображення; не ідентичність.</param>
/// <param name="SheetGroup">Група для правил складу документа; <c>null</c> — поза групами.</param>
/// <param name="IsMandatory">Чи обов'язковий аркуш для складу документа.</param>
/// <param name="IsVisible">Видимість; презентаційне поле (<c>ФВ-7.2</c>).</param>
/// <param name="Tables">Таблиці аркуша в порядку <c>Ordinal</c>.</param>
/// <param name="IsCopyable">RS: аркуш можна копіювати в документі («Додати копію»); за замовчуванням ні.</param>
public sealed record SheetDto(
    int Id, string Code, LocalizedText NameL10n, int Ordinal,
    string? SheetGroup, bool IsMandatory, bool IsVisible,
    IReadOnlyList<TableDto> Tables,
    bool IsCopyable = false);

/// <param name="Id">Ідентифікатор.</param>
/// <param name="Code">Код — ідентичність таблиці й адреса в <c>PUT …/sheets/{sheetCode}/tables/{code}</c>.</param>
/// <param name="NameL10n">
/// Назва таблиці всіма мовами каталогу (`ФВ-2.1`-подібний зріз, `W5.1`). До
/// цього поля тут не було: <c>GET …/structure</c> віддавав таблицю без назви,
/// бо єдиним її творцем був офлайновий генератор тестових даних, якому підпис
/// у веб-формі не був потрібен.
/// </param>
/// <param name="Ordinal">Порядок відображення на аркуші; не ідентичність.</param>
/// <param name="LayoutKind">Розкладка: як періоди лягають на структуру.</param>
/// <param name="RowMode">Спосіб формування рядків.</param>
/// <param name="MaxDynamicRows">Стеля кількості рядків, якщо таблиця приймає додані користувачем.</param>
/// <param name="Columns">Колонки таблиці в порядку <c>Ordinal</c>.</param>
/// <param name="Rows">Рядки таблиці в порядку <c>Ordinal</c>.</param>
public sealed record TableDto(
    int Id, string Code, LocalizedText NameL10n, int Ordinal,
    TableLayoutKind LayoutKind, TableRowMode RowMode,
    int? MaxDynamicRows,
    IReadOnlyList<TemplateColumnDto> Columns,
    IReadOnlyList<TemplateRowDto> Rows)
{
    /// <summary>Групи заголовків колонок таблиці; порожній список — груп немає.</summary>
    public IReadOnlyList<TemplateHeaderGroupDto> HeaderGroups { get; init; } = [];

    /// <summary>
    /// ✎ D-461: формули окремих КОМІРОК таблиці (область <c>Cell</c>) — Id для
    /// <c>PUT …/formulas/{formulaId}/manual-override</c> і стан «Дозволити ручне значення». Порожній — таких немає.
    /// </summary>
    public IReadOnlyList<TemplateCellFormulaDto> CellFormulas { get; init; } = [];

    /// <summary>✎ R3 row-active-condition F2 (AC-1): правило «Rows excluded when» таблиці; <c>null</c> — правила немає.</summary>
    public TableRowExclusionDto? RowExclusion { get; init; }

    /// <summary>Read as a source, an all-zero input month gives zero calculated results.</summary>
    public bool ZeroInputMonthGivesZeroResults { get; init; }
}

/// <summary>
/// ✎ R3 F2 (AC-1): правило таблиці «рядок не рахується, коли статус не з переліку» — у версії шаблону.
/// </summary>
/// <param name="StatusColumnCode">Код колонки статусу (Lookup).</param>
/// <param name="StatusColumnDefId">Колонка статусу цієї версії; <c>null</c> — колонки з таким кодом у таблиці немає (правило не діє).</param>
/// <param name="CountedEntryIds">Записи довідника, при яких рядок РАХУЄТЬСЯ.</param>
/// <param name="EmptyIsExcluded">Порожній статус — рядок не рахується.</param>
/// <param name="StatusRequired">Статус обов'язковий у рядку з даними (блокує подання).</param>
public sealed record TableRowExclusionDto(
    string StatusColumnCode,
    int? StatusColumnDefId,
    IReadOnlyList<long> CountedEntryIds,
    bool EmptyIsExcluded,
    bool StatusRequired)
{
    /// <summary>DTO зі збереженого правила таблиці.</summary>
    /// <param name="table">Таблиця версії.</param>
    /// <returns><c>null</c> — правила немає.</returns>
    public static TableRowExclusionDto? Of(Domain.Entities.Configuration.TableDef table)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (table.RowExclusion is not { } rule)
        {
            return null;
        }

        var column = table.Columns.FirstOrDefault(c => !c.IsDeleted
                                                       && string.Equals(c.Code, rule.StatusColumnCode, StringComparison.OrdinalIgnoreCase));
        return new TableRowExclusionDto(
            rule.StatusColumnCode, column?.Id, [.. rule.CountedEntryIds.Distinct().Order()], rule.EmptyIsExcluded, rule.StatusRequired);
    }
}

/// <summary>✎ D-461: формула однієї комірки таблиці в структурі шаблону.</summary>
/// <param name="FormulaId">Id формули.</param>
/// <param name="RowKey">Рядок комірки.</param>
/// <param name="ColumnDefId">Колонка комірки.</param>
/// <param name="Expression">Вираз.</param>
/// <param name="Dialect">Діалект виразу.</param>
/// <param name="AllowManualOverride">«Дозволити ручне значення».</param>
public sealed record TemplateCellFormulaDto(
    int FormulaId, string RowKey, int ColumnDefId, string Expression, ExpressionDialect Dialect, bool AllowManualOverride);

/// <summary>
/// Колонка в СТРУКТУРІ шаблону — опис для адміністратора.
/// </summary>
/// <remarks>
/// ⚠ Окремий тип від <see cref="ColumnDto"/> з тієї самої причини, що й
/// <see cref="TemplateRowDto"/> від <see cref="RowDto"/> (`Q-012`). Той
/// описує колонку в ЗРІЗІ документа й читається на кожне відкриття таблиці —
/// 60 колонок на зріз, бюджет 400 мс. Тут же потрібен <b>увесь</b>
/// локалізований заголовок: редактор презентаційного шару має показати
/// наявні переклади, інакше правка підпису англійською мовчки стирала б
/// російський і казахський (`ФВ-7.2`). Класти цей об'єкт у зріз означало б
/// платити за нього на найгарячішому шляху системи заради екрана, який
/// відкривають раз на місяць.
/// </remarks>
/// <param name="Id">Ідентифікатор; ним адресується презентаційний патч.</param>
/// <param name="Code">Код колонки — ідентичність, у патчі не змінюється.</param>
/// <param name="HeaderL10n">Заголовок усіма мовами каталогу.</param>
/// <param name="DataType">Тип даних; змінюється лише клоном версії.</param>
/// <param name="Ordinal">Порядок показу; презентаційне поле.</param>
/// <param name="IsReadOnly">Колонка недоступна для введення.</param>
/// <param name="IsRequired">Колонка обов'язкова.</param>
/// <param name="IsHidden">Колонка прихована; презентаційне поле.</param>
/// <param name="DisplayFormat">Формат показу; презентаційне поле.</param>
/// <param name="WidthPx">Типова ширина колонки, px (D-234); <c>null</c> — типова за типом; презентаційне поле.</param>
/// <param name="HeaderGroupId">Найглибша група заголовків колонки (<c>TableDto.HeaderGroups</c>); <c>null</c> — без групи; презентаційне поле.</param>
/// <param name="IsMonthColumn">✎ D-474: колонка прив'язана до календарного місяця (структурне поле, лише для читання тут);
/// обробник завжди заповнює <c>true</c>/<c>false</c>, <c>null</c> лише за замовчуванням конструктора (поле необов'язкове в контракті —
/// наявні клієнтські об'єкти колонки лишаються сумісними).</param>
/// <param name="MonthNumber">✎ D-474: місяць 1..12 місячної колонки; <c>null</c> — не місячна. Разом з <paramref name="IsMonthColumn"/>
/// дає інструментам (tools/land/Add-LandMonthGroups.ps1) прив'язки всієї версії одним запитом замість запиту на колонку.</param>
/// <param name="UnitSymbol">Позначення одиниці, якщо задана.</param>
/// <param name="FormulaExpression">
/// Текст наявної формули колонки, якщо вона є; <c>null</c> — формули ще
/// немає. Додано без нового запиту до бази: <c>GetTemplateStructureHandler</c>
/// читає кешований <c>TemplateVersionSnapshot</c>, який уже вантажить
/// формули (<c>MetadataCache.LoadAsync</c>, «ШОСТИЙ запит — ФОРМУЛИ
/// ШАБЛОНУ») для рушія перерахунку — тут лише додано проєкцію в DTO. До
/// цього поля кнопка "Formula" в редакторі (<c>TemplateVersionPage.tsx</c>)
/// завжди відкривала порожній редактор, навіть коли формула вже збережена:
/// вираз ніде не приходив клієнту без окремого запиту, якого не існувало.
/// </param>
/// <param name="FormulaDialect">
/// Діалект <see cref="FormulaExpression"/>; заповнений лише разом із ним.
/// </param>
public sealed record TemplateColumnDto(
    int Id,
    string Code,
    LocalizedText HeaderL10n,
    string DataType,
    int Ordinal,
    bool IsReadOnly,
    bool IsRequired,
    bool IsHidden,
    string? DisplayFormat,
    string? UnitSymbol,
    string? FormulaExpression,
    ExpressionDialect? FormulaDialect,
    int? WidthPx = null,
    int? HeaderGroupId = null,
    bool? IsMonthColumn = null,
    byte? MonthNumber = null)
{
    /// <summary>False: the total under the column is switched off; presentation, changed in a published version too.</summary>
    public bool ShowTotal { get; init; } = true;

    /// <summary>✎ D-461: Id формули колонки (для <c>PUT …/formulas/{formulaId}/manual-override</c>); <c>null</c> — формули немає.</summary>
    public int? FormulaId { get; init; }

    /// <summary>✎ D-461: формула колонки дозволяє ручне значення; <c>false</c> і без формули.</summary>
    public bool AllowManualOverride { get; init; }

    // ✎ R3 F2 (AC-1): довідник колонки-Lookup (вибір колонки статусу й значень «Rows excluded when»); null — не довідник.
    // ⚠ Звичайний коментар, не XML: генерований кеш XML-коментарів OpenAPI на межі стеку (stack overflow у GenerateCacheEntries).
#pragma warning disable CS1591
    public int? LookupRegistryDefId { get; init; }
#pragma warning restore CS1591
}

/// <summary>
/// Рядок у СТРУКТУРІ шаблону — опис, а не дані.
/// </summary>
/// <remarks>
/// ⚠ Окремий тип від <see cref="RowDto"/> (`Q-012`). Той описує рядок
/// ДОКУМЕНТА і несе <c>Cells</c>, <c>RowVersion</c> та <c>IsOrphaned</c> — усе
/// три належать <c>doc.TableRow</c> і в структурі шаблону не існують:
/// значень там немає, версії рядка немає, а осиротіти може лише посилання в
/// даних. Спільний тип означав би, що половина полів відповіді завжди
/// порожня, і клієнт не міг би відрізнити «немає значення» від «тут значень
/// не буває».
/// </remarks>
/// <param name="Id">Ідентифікатор; ним адресується презентаційний патч (`ФВ-2.6`, порядок рядків).</param>
/// <param name="RowKey">Стабільна бізнес-ідентичність (`R-B6`).</param>
/// <param name="Ordinal">Порядок відображення; презентаційне поле.</param>
/// <param name="RowKind">Вид рядка: <c>Item</c>, <c>Group</c>, <c>Balance</c>, <c>Note</c>.</param>
/// <param name="Label">Локалізований підпис.</param>
/// <param name="ParentRowKey">Батьківський рядок в ієрархії; <c>null</c> — корінь.</param>
/// <param name="IsReadOnly">Рядок недоступний для введення.</param>
/// <param name="FormulaExpression">
/// Текст наявної формули рядка, якщо вона є; <c>null</c> — формули ще
/// немає. Той самий фікс, що й <see cref="TemplateColumnDto.FormulaExpression"/>.
/// </param>
/// <param name="FormulaDialect">
/// Діалект <see cref="FormulaExpression"/>; заповнений лише разом із ним.
/// </param>
public sealed record TemplateRowDto(
    int Id,
    string RowKey,
    int Ordinal,
    string RowKind,
    string? Label,
    string? ParentRowKey,
    bool IsReadOnly,
    string? FormulaExpression,
    ExpressionDialect? FormulaDialect)
{
    /// <summary>✎ D-461: Id формули рядка; <c>null</c> — формули немає.</summary>
    public int? FormulaId { get; init; }

    /// <summary>✎ no-hardcode-templates: «назва для розрахунків» (<c>null</c> — ключ рядка, <c>""</c> — не експортується).</summary>
    public string? ExportName { get; init; }

    /// <summary>✎ no-hardcode-templates: імена, які рядок дає як запасне джерело, → пріоритет; <c>null</c> — немає.</summary>
    public IReadOnlyDictionary<string, int>? ExportAliases { get; init; }

    /// <summary>✎ no-hardcode PR11: роль рядка в розрахунку таблиці «місяці в колонках».</summary>
    public RowCalculationRole CalculationRole { get; init; }

    /// <summary>Short formula target of a calculated row; <c>null</c> - only the full row key addresses it.</summary>
    public string? CalculationTarget { get; init; }

    /// <summary>Month of the row in a year table with months in rows; <c>null</c> - that of the row above it, or every month.</summary>
    public byte? MonthNumber { get; init; }

    /// <summary>Unit of the numbers of the row, for its cells in columns without a unit; <c>null</c> - none.</summary>
    public int? UnitId { get; init; }

    /// <summary>
    /// ✎ D-461: формула рядка дозволяє ручне значення. ⚠ Цілі формули рядка в колонках вводу редагуються й без
    /// прапорця (поведінка до D-461 не змінена) — прапорець для них зберігається, але на редагування не впливає.
    /// </summary>
    public bool AllowManualOverride { get; init; }
}
