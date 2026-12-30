// src/Ecr.Application/Documents/Dto/TableSliceDto.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Documents.Dto;

/// <summary>
/// Зріз таблиці для grid. Порожні комірки не передаються — клієнт бере
/// <c>DefaultValue</c> з опису колонки (ФВ-3.8).
/// Бюджет усієї операції: p95 1.5 с на 500×60 (tz/08 §8.2).
/// </summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="PeriodKey">Період екземпляра.</param>
/// <param name="Columns">Опис колонок таблиці.</param>
/// <param name="Rows">Рядки зі значеннями.</param>
/// <param name="CellPermissions">
/// Компактна мапа заборон: ключ — <c>"{rowKey}:{columnCode}"</c>, значення —
/// назва <see cref="Ecr.Domain.Enums.EditDenyReason"/>. Комірка, якої тут
/// немає, дозволена.
/// </param>
/// <param name="CellConfirmations">
/// Комірки, дозволені лише після ЯВНОГО підтвердження оператора
/// (<c>ФВ-2.16</c>, <c>AllowWithConfirmation</c>, <c>#43</c>). Ключ — той
/// самий формат, що й у <see cref="CellPermissions"/>
/// (<c>"{rowKey}:{columnCode}"</c>); значення — пояснення для діалогу
/// підтвердження. Комірка, якої тут немає, підтвердження не потребує.
/// </param>
/// <param name="CellFormats">
/// Умовне форматування (ФВ-2.6/2.7): ключ — той самий
/// <c>"{rowKey}:{columnCode}"</c>; значення — колір/жирність першого
/// спрацьованого правила колонки. Комірки, якої тут немає, правила не
/// зачіпають. Обчислено сервером тією самою функцією, що й Excel-експорт.
/// </param>
/// <param name="OutOfWindowCells">
/// Комірки, чия остання зміна — правка за політикою <c>Warn</c> поза вікном
/// доступу (<c>ФВ-2.16</c>, <c>D-239</c>); формат — той самий
/// <c>"{rowKey}:{columnCode}"</c>, що й <c>PatchCellsResponse.OutOfWindow</c>.
/// Порожній — таких немає. Читається з <c>aud.CellChange.IsOutOfWindow</c>
/// одним запитом на зріз, тож значок на сітці переживає перезавантаження.
/// </param>
/// <param name="CellStyles">
/// Користувацьке оформлення комірок (заливка, колір тексту, жирність;
/// <c>PATCH …/tables/{id}/cell-styles</c>): ключ — той самий
/// <c>"{rowKey}:{columnCode}"</c>; значення — <see cref="Ecr.Application.Templates.CellFormatDto"/>
/// (<c>BackgroundHex</c>/<c>ForegroundHex</c> у формі <c>#rrggbb</c>, <c>null</c> — поле не задано).
/// Лише комірки з оформленням і лише ВИДИМІ читачеві колонки (нерозкриття: схованої колонки
/// тут немає, як і в <see cref="Columns"/>). Шар у сітці — над стилем колонки, під умовним
/// форматуванням (<see cref="CellFormats"/>). <c>null</c>/порожній — оформлення немає.
/// </param>
/// <param name="HeaderStyle">
/// Стиль шапки таблиці, заданий автором шаблону (<c>TableDef.HeaderStyleId</c> → <c>StyleDef</c>); <c>null</c> —
/// стиль не задано (або посилання висить). Це дані самої таблиці: таблиця під забороною/схована
/// не віддає зрізу взагалі (404), тож стиль шапки окремо розкрити не може.
/// </param>
/// <param name="StyleAccess">
/// «Можна фарбувати» (CELL-STYLE P1A): те саме рішення, що приймає <c>PATCH …/cell-styles</c>; див.
/// <c>CellStyleAccessDto</c>. <c>null</c> — лише в тестах, що конструюють відповідь вручну.
/// </param>
public sealed record TableSliceDto(
    long TableInstanceId,
    int PeriodKey,
    IReadOnlyList<ColumnDto> Columns,
    IReadOnlyList<RowDto> Rows,
    IReadOnlyDictionary<string, string> CellPermissions,
    IReadOnlyDictionary<string, string> CellConfirmations,
    IReadOnlyDictionary<string, Ecr.Application.Templates.CellFormatDto>? CellFormats = null,
    IReadOnlyList<string>? OutOfWindowCells = null,
    IReadOnlyDictionary<string, Ecr.Application.Templates.CellFormatDto>? CellStyles = null,
    CellStyleDto? HeaderStyle = null,
    CellStyleAccessDto? StyleAccess = null)
{
    /// <summary>
    /// Групи заголовків видимих колонок (плоский список). Лише групи, у піддереві яких є хоч одна видима
    /// колонка зрізу (прихована/заборонена колонка випадає зі спану, група без видимих — не віддається).
    /// Порожній — груп немає.
    /// </summary>
    public IReadOnlyList<ColumnHeaderGroupDto> HeaderGroups { get; init; } = [];

    /// <summary>Максимальна глибина дерева груп (3).</summary>
    public int MaxHeaderGroupDepth { get; init; } = ColumnHeaderGroupDef.MaxDepth;

    /// <summary>
    /// Template version these columns are of (the one of the month of this table). The client sends it back with every change of the table (F381).
    /// </summary>
    public int? TemplateVersionId { get; init; }

    /// <summary>
    /// ✎ D-461: «ручне значення замість формули» в цій таблиці; <c>null</c> — у таблиці немає формул колонки/комірки
    /// (більшість таблиць, нуль байтів у відповіді).
    /// </summary>
    public FormulaOverrideSliceDto? FormulaOverride { get; init; }

    /// <summary>
    /// ✎ D-603: комірки, прив'язані до PI: ключ <c>"{rowKey}:{columnCode}"</c> → прив'язка, вікно й останнє значення PI.
    /// <c>null</c> — у таблиці немає діючих прив'язок (більшість таблиць, нуль звернень і нуль байтів). Лише видимі
    /// колонки й рядки відповіді. Ручне значення замість PI — у <see cref="FormulaOverride"/> (<c>source = "Pi"</c>).
    /// </summary>
    public IReadOnlyDictionary<string, CellSourceSliceDto>? SourceCells { get; init; }

    /// <summary>
    /// ✎ C-1 (D-475): комірки зі станом помилки формули: ключ <c>"{rowKey}:{columnCode}"</c>; <c>null</c> — таких немає
    /// (більшість зрізів, нуль байтів і нуль звернень). Лише видимі колонки.
    /// </summary>
    public IReadOnlyDictionary<string, CellCalcErrorDto>? CalcErrors { get; init; }

    /// <summary>
    /// ✎ B79 (квіз 16.11, людина: «і користувач має побачити чому»): видимі стовпці з відмовою
    /// <c>DependentMonthsLocked</c> → аркуші, чиї затверджені місяці від них залежать, з місяцями (ключі періодів).
    /// Ключ — код колонки. <c>null</c> — таких стовпців у зрізі немає (більшість зрізів, нуль байтів).
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<DependentMonthsBlockDto>>? DependentMonths { get; init; }
}

/// <summary>✎ B79 (квіз 16.11): аркуш, чиї затверджені місяці залежать від стовпця.</summary>
/// <param name="SheetCode">Код аркуша-читача.</param>
/// <param name="Months">Ключі періодів затверджених місяців аркуша (<c>Рік*100+№</c>), за зростанням.</param>
public sealed record DependentMonthsBlockDto(string SheetCode, IReadOnlyList<int> Months);

/// <summary>✎ C-1 (D-475): стан помилки формули комірки зрізу.</summary>
/// <param name="Kind"><c>Error</c> — власна помилка; <c>Blocked</c> — не оновлено через помилку в <paramref name="Source"/>.</param>
/// <param name="ErrorCode">Код (<c>#DIV/0</c>, <c>#REF</c>, <c>#VALUE</c>, <c>#UNIT</c>, <c>#BUDGET</c>, <c>#N/A</c>, <c>#MULTI</c>…).</param>
/// <param name="Since">Відколи (UTC).</param>
/// <param name="Source">Комірка-причина для <c>Blocked</c>; <c>null</c> — для <c>Error</c> або джерело читачеві закрите.</param>
/// <param name="Miss">
/// The registry search that found nothing (<c>#N/A</c>); <c>null</c> - another error, not recorded, or the reader may not read that registry or
/// one of the inputs.
/// </param>
public sealed record CellCalcErrorDto(
    string Kind, string ErrorCode, DateTime Since, FormulaErrorSourceDto? Source, RegistryMissDto? Miss = null);

/// <summary>A registry search of a formula that found no record.</summary>
/// <param name="Registry">Name of the registry in the language of the reader.</param>
/// <param name="Value">Value that was looked for, cut to 100 characters; the parts of a compound key with commas.</param>
public sealed record RegistryMissDto(string Registry, string Value);

/// <summary>✎ C-1 (D-475): адреса комірки-причини помилки.</summary>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="PeriodKey">Період; <c>null</c> — той самий період.</param>
public sealed record FormulaErrorSourceDto(string TableCode, string RowKey, string ColumnCode, int? PeriodKey);

/// <summary>
/// ✎ D-461: що клієнту треба знати, щоб замінити формулу ручним значенням (з причиною) і повернути формулу.
/// </summary>
/// <param name="CanOverride">
/// У користувача є право <c>Document.OverrideFormula</c> у проєкті документа. Без нього комірки формул лишаються
/// <c>CalculatedCell</c> у <see cref="TableSliceDto.CellPermissions"/>.
/// </param>
/// <param name="OverridableColumns">
/// Коди обчислюваних колонок, формула яких ЗАРАЗ дозволяє ручне значення (прапорець увімкнено).
/// </param>
/// <param name="OverridableCells">
/// Комірки комірочних формул (<c>"{rowKey}:{columnCode}"</c>), що ЗАРАЗ дозволяють ручне значення.
/// </param>
/// <param name="ManualCells">
/// Комірки, де зараз стоїть ручне значення замість формули: ключ <c>"{rowKey}:{columnCode}"</c>. Видно й після
/// вимкнення прапорця (значення лишається, його можна лише повернути до формули — видаленням).
/// </param>
/// <remarks>
/// ⚠ Чи можна писати саме зараз (період, стан аркуша, гранти) — як і для будь-якої комірки: комірка, якої немає в
/// <see cref="TableSliceDto.CellPermissions"/>, редаговна. Запис у комірку формули вимагає <c>overrideReason</c>
/// (<c>PATCH …/cells</c>); видалення значення (<c>value: null</c>) повертає формулу. Колонки/комірки, яких читач не
/// бачить, сюди не потрапляють.
/// </remarks>
public sealed record FormulaOverrideSliceDto(
    bool CanOverride,
    IReadOnlyList<string> OverridableColumns,
    IReadOnlyList<string> OverridableCells,
    IReadOnlyDictionary<string, FormulaManualCellDto> ManualCells);

/// <summary>✎ D-461: ручне значення в комірці формули — для підказки «хто, коли, чому».</summary>
/// <param name="Reason">Причина.</param>
/// <param name="SetBy">Ім'я автора; <c>null</c> — користувача вже немає.</param>
/// <param name="SetAt">Коли (UTC).</param>
public sealed record FormulaManualCellDto(string Reason, string? SetBy, DateTime SetAt)
{
    /// <summary>Ручне значення замінює результат формули.</summary>
    public const string FormulaSource = "Formula";

    /// <summary>✎ D-603: ручне значення замінює значення PI (прив'язка комірки).</summary>
    public const string PiSource = "Pi";

    /// <summary>P61: the typed number replaces nothing: the version has no formula for the cell any more. It can be corrected or cleared.</summary>
    public const string NoSource = "None";

    /// <summary>✎ D-603: що замінено — <c>"Formula"</c>, <c>"Pi"</c> чи <c>"None"</c>.</summary>
    public string Source { get; init; } = FormulaSource;

    /// <summary>✎ D-603: останнє значення PI, яке ручне значення замінює (повернення запише саме його); <c>null</c> — ще немає.</summary>
    public decimal? PiValue { get; init; }

    /// <summary>✎ D-603: коли згорнуто <see cref="PiValue"/> (UTC); <c>null</c> — значення PI ще немає.</summary>
    public DateTime? PiFoldedAt { get; init; }
}

/// <summary>✎ D-603: комірка, прив'язана до PI, у зрізі — для значка «PI», підказки й повернення.</summary>
/// <param name="BindingId">Прив'язка (<c>ext.CellSourceBinding.Id</c>).</param>
/// <param name="Aggregation">Згортка (назва <c>AggregationKind</c>).</param>
/// <param name="IsStep">Ступінчаста інтерполяція.</param>
/// <param name="Window">Вікно комірки (межі відносно місяця колонки, у поясі проєкту).</param>
/// <param name="AllowManualOverride">Чи прив'язка ЗАРАЗ дозволяє ручне значення.</param>
/// <param name="PiValue">Останнє значення PI; <c>null</c> — ще не згорнуто або точок не було.</param>
/// <param name="FoldedAt">Коли згорнуто (UTC); <c>null</c> — значення ще немає.</param>
/// <param name="PercentGood">Покриття, %; <c>null</c> — невідоме.</param>
/// <param name="WindowStart">Початок вікна останньої згортки (UTC, включно).</param>
/// <param name="WindowEnd">Кінець вікна останньої згортки (UTC, виключно).</param>
public sealed record CellSourceSliceDto(
    int BindingId,
    string Aggregation,
    bool IsStep,
    CellSourceWindowDto Window,
    bool AllowManualOverride,
    decimal? PiValue,
    DateTime? FoldedAt,
    decimal? PercentGood,
    DateTime? WindowStart,
    DateTime? WindowEnd);

/// <summary>✎ D-603: вікно комірки (<c>CellWindowSpec</c>): початок включно, кінець виключно; день <c>0</c> — останній день місяця, <c>−k</c> — за k днів до останнього.</summary>
/// <param name="Kind"><c>CalendarMonth</c> чи <c>Custom</c>.</param>
/// <param name="StartMonthOffset">Зсув місяця початку від місяця колонки.</param>
/// <param name="StartDay">День початку.</param>
/// <param name="StartHour">Година початку.</param>
/// <param name="EndMonthOffset">Зсув місяця кінця.</param>
/// <param name="EndDay">День кінця.</param>
/// <param name="EndHour">Година кінця.</param>
public sealed record CellSourceWindowDto(
    string Kind,
    int StartMonthOffset,
    int StartDay,
    int StartHour,
    int EndMonthOffset,
    int EndDay,
    int EndHour);

/// <summary>Група заголовків у зрізі: підпис уже обрано за мовою запиту (fallback — як у заголовка колонки).</summary>
/// <param name="Id">Ідентифікатор групи.</param>
/// <param name="Code">Код групи.</param>
/// <param name="ParentId">Батько; <c>null</c> — корінь.</param>
/// <param name="Ordinal">Порядок серед сусідів.</param>
/// <param name="Label">Підпис.</param>
public sealed record ColumnHeaderGroupDto(int Id, string Code, int? ParentId, int Ordinal, string Label);

/// <summary>
/// Чи можна фарбувати комірки таблиці (CELL-STYLE P1A): те, що клієнт має знати, щоб не вмикати «Заливку»/«Колір
/// тексту» там, де <c>PATCH …/cell-styles</c> однаково відмовить 403.
/// </summary>
/// <param name="CanStyle">
/// <c>true</c> — хоч одну ВИДИМУ комірку зрізу можна фарбувати (те саме рішення, що приймає запис). Ознаки колонки
/// «обчислювана»/«лише читання» тут НЕ заважають: колір — оформлення, а не дані.
/// </param>
/// <param name="DeniedReason">
/// Коли <c>canStyle</c> = <c>false</c>: стабільне ім'я <c>EditDenyReason</c> (те саме, що значення
/// <c>CellPermissions</c>; текст — ключ каталогу <c>deny.{reason}</c>) — найчастіша причина серед комірок. <c>null</c> — коли
/// <c>canStyle</c> = <c>true</c> або комірок у зрізі немає (фарбувати нічого).
/// </param>
/// <param name="StyleDeniedRowKeys">
/// Рядки, у яких не можна фарбувати жодну видиму комірку (напр. рядок «лише читання»). Лише коли
/// <c>canStyle</c> = <c>true</c>.
/// </param>
/// <param name="StyleDeniedColumnCodes">
/// Видимі колонки, у яких не можна фарбувати жодну комірку (напр. заборона/«лише читання» на колонку за грантом).
/// Лише коли <c>canStyle</c> = <c>true</c>. Схованих/заборонених читачеві колонок тут немає (нерозкриття, S6).
/// </param>
/// <param name="StyleDeniedCells">
/// Решта заборонених комірок (не покриті повністю рядком чи колонкою): ключ <c>"{rowKey}:{columnCode}"</c> →
/// назва <c>EditDenyReason</c>. Лише коли <c>canStyle</c> = <c>true</c>.
/// </param>
/// <param name="Truncated">
/// <c>true</c> — переліки обрізано до ліміту (<c>CellStyleAccessPolicy.MaxKeys</c> ключів усього): комірки, яких тут
/// немає, можуть бути заборонені; остаточне рішення — за сервером (403 на запис).
/// </param>
public sealed record CellStyleAccessDto(
    bool CanStyle,
    string? DeniedReason,
    IReadOnlyList<string> StyleDeniedRowKeys,
    IReadOnlyList<string> StyleDeniedColumnCodes,
    IReadOnlyDictionary<string, string> StyleDeniedCells,
    bool Truncated);

/// <summary>Опис колонки для клієнта.</summary>
/// <remarks>
/// ⚠ <see cref="Scale"/> і <see cref="Precision"/> потрібні клієнтові не для
/// краси: за <c>ФВ-9.16c</c> вставка з Excel <b>округлює</b> зайві знаки і
/// показує це, а ручне введення — ні. Округлити на клієнті можна лише знаючи
/// масштаб колонки; без цих полів вставка з реального аркуша Excel
/// відхилялася б цілком (<c>ECR-CELL-0422</c>), тобто головний шлях введення
/// не працював би.
///
/// ⚠ <see cref="IsRequiredByMethodology"/> — колонка є обов'язковим входом
/// (<c>Domain.Entities.Calculations.MethodologyRequiredInput</c>) бодай
/// однієї методології, чинної зараз для цієї таблиці. Це ІНША вісь, ніж
/// <see cref="IsRequired"/> (те саме розрізнення документує сам
/// <c>MethodologyRequiredInput</c>), але з погляду grid обидва означають
/// одне: «заповни це до подання» — тому позначаються на екрані однаково
/// (`*` у заголовку), без розрізнення джерела вимоги.
///
/// Рахується на РІВНІ КОЛОНКИ, а не рядка: чи справді методологія
/// застосовна до КОНКРЕТНОГО рядка, залежить від значень інших колонок
/// цього рядка (<c>MethodologyRuleMatcher</c>) — а зірочка в заголовку
/// показується один раз на всю таблицю, до того, як рядки взагалі
/// заповнені. Тому ознака — «ця колонка МОЖЕ бути обов'язковою за чинною
/// методологією таблиці», а не «обов'язкова для КОЖНОГО рядка»: та сама
/// точність, що вже прийнята для <see cref="IsRequired"/> (він теж не
/// знає про рядки).
///
/// ⚠ <see cref="Style"/> — оформлення, задане автором шаблону (директива
/// registry-lookup / cell-style, PR B2); <c>null</c> —
/// <see cref="ColumnDef.StyleId"/> не задано, комірка виглядає як завжди.
///
/// ⛔ <see cref="Expression"/> (UI-25, B4) — вираз формули колонки; <c>null</c>, коли формули немає АБО
/// хоч одне посилання в ній читачеві не видне (інша колонка, таблиця, аркуш під забороною), або вираз не
/// розібрався. Різницю «немає» / «сховано» клієнтові свідомо не видно.
///
/// HSE401: <see cref="LookupFilter"/> - фільтр довідника колонки (<c>level=CODE</c>, див. <c>LookupFilterSpec</c>); сітка
/// передає рівень у <c>GET registries/{code}/entries?level=</c>. <c>null</c> - без звуження.
/// </remarks>
public sealed record ColumnDto(
    int Id,
    string Code,
    string Header,
    string DataType,
    int Ordinal,
    bool IsReadOnly,
    bool IsRequired,
    string? DisplayFormat,
    string? DefaultValue,
    int? LookupRegistryDefId,
    int? UnitId,
    string? UnitSymbol,
    byte? Precision = null,
    byte? Scale = null,
    bool IsRequiredByMethodology = false,
    CellStyleDto? Style = null,
    int? WidthPx = null,
    string? Expression = null,
    int? HeaderGroupId = null,
    string? LookupFilter = null,
    IReadOnlyList<ColumnMethodologyDto>? CalculatedBy = null,
    IReadOnlyList<ColumnMethodologyDto>? ReadBy = null)
{
    /// <summary>Approved months this column is no part of: the template got it after their approval; null - none.</summary>
    public IReadOnlyList<int>? AddedAfterApprovalOf { get; init; }

    /// <summary>False: the template switched the total of the column off, the page leaves the place under it empty.</summary>
    public bool ShowTotal { get; init; } = true;

    /// <summary>E06: the unit column after the whole group of number columns this one stands in: the unit of each row for these numbers; null - none, or not visible to the reader.</summary>
    public string? UnitColumnCode { get; init; }

    /// <summary>The column is empty here for that reason; false with months named - the page of a year shows the value of the open ones.</summary>
    public bool IsLeftOut { get; init; }

    /// <summary>The page of a year whose first month is approved: the total leaves out the rows added after that (<c>RowDto.AddedAfterApproval</c>).</summary>
    public bool LeavesLateRowsOut { get; init; }
}

/// <summary>
/// ✎ D-577 (інспектор комірки): методологія, що пише колонку (<c>calculatedBy</c>, з кодом виходу-кроку) або читає її як
/// обов'язковий вхід (<c>readBy</c>, <c>required = true</c>). Рівень КОЛОНКИ (не комірки): з прив'язок таблиці й чинних версій
/// методологій на період — без трасування прогону (D-565). <c>null</c> у колонки — немає.
/// </summary>
/// <param name="MethodologyCode">Код методології.</param>
/// <param name="MethodologyName">Назва мовою читача (або код).</param>
/// <param name="Step">Код виходу (кроку) методології, що пише колонку; <c>null</c> для <c>readBy</c>.</param>
/// <param name="Required">Для <c>readBy</c>: обов'язковий вхід (<c>ECR-CALC-0437</c>); для <c>calculatedBy</c> — <c>false</c>.</param>
public sealed record ColumnMethodologyDto(string MethodologyCode, string MethodologyName, string? Step, bool Required);

/// <summary>
/// Підмножина <c>StyleDef</c>, потрібна ЖИВІЙ сітці (директива registry-
/// lookup / cell-style, PR B2) — рамки/формат числа тут НЕ несуться:
/// перші читає лише Excel-експорт (`StyleMapper.cs`), другий сітка вже має
/// свій (`ColumnDef.DisplayFormat`), а IsBold/кольори/вирівнювання/перенос —
/// саме те, що змінює вигляд НЕ значення, а КОМІРКИ, тобто прямий аналог
/// CSS (`font-weight`, `color`, `background-color`, `text-align`,
/// `white-space`).
/// </summary>
public sealed record CellStyleDto(
    bool IsBold,
    bool IsItalic,
    int? ForegroundArgb,
    int? BackgroundArgb,
    byte? HorizontalAlign,
    byte? VerticalAlign,
    bool WrapText);

/// <summary>Рядок зі значеннями. Ключ у <paramref name="Cells"/> — код колонки.</summary>
/// <param name="RowKey">Ідентичність рядка.</param>
/// <param name="Ordinal">Позиція.</param>
/// <param name="RowKind">Режим рядків таблиці.</param>
/// <param name="Label">Підпис для фіксованих рядків.</param>
/// <param name="RowVersion">Версія для оптимістичного блокування.</param>
/// <param name="Cells">Значення; ключ — код колонки. Присутній ключ зі значенням
/// <c>null</c> означає <b>явну порожнечу</b>, відсутній ключ — «не заповнювали» (R-B4).</param>
/// <param name="IsOrphaned">
/// Рядок посилається на запис реєстру, що втратив чинність (ФВ-8.13).
/// ⚠ Читається зі збереженого поля <c>doc.TableRow.IsOrphaned</c>, а не
/// обчислюється при читанні: перерахунок на кожен зріз не вкладається в
/// бюджет 400 мс. Читання не блокує, <c>Submit</c> блокує.
/// </param>
/// <param name="Style">
/// Стиль рядка шаблону (<c>RowDef.StyleId</c> → <c>StyleDef</c>); <c>null</c> — стилю рядка немає (для
/// динамічного рядка, якого немає в шаблоні, — завжди <c>null</c>). Порядок шарів у сітці: стиль колонки, стиль
/// рядка, користувацьке оформлення, умовний формат.
/// </param>
/// <param name="Defaults">
/// ✎ B175: значення комірок рядка за замовчуванням (<c>RowDef.CellDefaults</c>), код колонки → сирий текст — той
/// самий формат, що <c>ColumnDto.DefaultValue</c> (Lookup — код запису). Перекриває дефолт колонки для
/// незаповненої комірки; <c>""</c> — дефолту колонки в цьому рядку немає. <c>null</c> — рядок без власних дефолтів.
/// </param>
/// <param name="ParentRowKey">
/// fx-table-filter-nested-groups: row key of the template parent (<c>RowDef.ParentRowDefId</c>) in the same table, so groups
/// nest (Group -> Group -> Item). <c>null</c> - a root template row, a parent that is deleted, or a user-added row (no
/// <c>RowDef</c>): the client then places the row by row order.
/// </param>
/// <param name="UnitId">Unit of the numbers in this row, for the columns that have none of their own; <c>null</c> - not set.</param>
public sealed record RowDto(
    string RowKey,
    int Ordinal,
    string RowKind,
    string? Label,
    string RowVersion,
    IReadOnlyDictionary<string, object?> Cells,
    bool IsOrphaned = false,
    CellStyleDto? Style = null,
    IReadOnlyDictionary<string, string>? Defaults = null,
    string? ParentRowKey = null,
    int? UnitId = null)
{
    /// <summary>
    /// The page of a year shows a row added after its first month was approved: not counted in the columns that say so
    /// (<c>ColumnDto.LeavesLateRowsOut</c>) until that month is returned to work.
    /// </summary>
    public bool AddedAfterApproval { get; init; }
}
