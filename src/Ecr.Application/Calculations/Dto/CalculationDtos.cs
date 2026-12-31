using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Calculations.Dto;

/// <summary>Методологія у списку.</summary>
/// <param name="Id">Ідентифікатор.</param>
/// <param name="Code">Код методології.</param>
/// <param name="NameL10n">Назва мовами каталогу.</param>
/// <param name="Group">Група для UI.</param>
/// <param name="Versions">Версії з їхніми вікнами дії.</param>
public sealed record MethodologyDto(
    int Id,
    string Code,
    LocalizedText NameL10n,
    string? Group,
    IReadOnlyList<MethodologyVersionDto> Versions);

/// <summary>
/// Версія методології.
/// </summary>
/// <remarks>
/// Три режими нижче <b>визначають числа</b>, і жоден не є технічною дрібницею:
/// <paramref name="NumericMode"/> — момент округлення (ФВ-9.9),
/// <paramref name="CalendarMode"/> — тривалість періоду (ФВ-16.11),
/// <paramref name="TraceLevel"/> — обсяг журналу (ФВ-9.13). Перші два
/// обов'язкові в diff при публікації: їхня зміна тихо змінює всі результати.
/// Тому вони є у відповіді, а не ховаються в конфігураторі.
///
/// Три осі версійності не змішуються (ФВ-13.2): версія визначення
/// (<paramref name="VersionNumber"/>), вікно дії
/// (<paramref name="EffectiveFrom"/>…<paramref name="EffectiveTo"/>) і версія
/// даних — остання живе в довідниках, а не тут.
/// </remarks>
/// <param name="Id">Ідентифікатор версії.</param>
/// <param name="VersionNumber">Номер версії.</param>
/// <param name="Status">Чернетка, опублікована чи виведена з обігу.</param>
/// <param name="Level">Рівень драбини виразності.</param>
/// <param name="EffectiveFrom">Початок вікна дії.</param>
/// <param name="EffectiveTo">Кінець вікна дії; <c>null</c> — без обмеження.</param>
/// <param name="NumericMode">Арифметика; <c>Legacy</c> відтворює числа чинної системи.</param>
/// <param name="CalendarMode">Джерело тривалості періоду.</param>
/// <param name="TraceLevel">Скільки писати в <c>calc.CalculationStep</c>.</param>
/// <param name="Engine">Рушій версії: формули чи скрипт (MS); для версій до MS — <c>Formulas</c>.</param>
public sealed record MethodologyVersionDto(
    int Id,
    string VersionNumber,
    TemplateVersionStatus Status,
    CalculationLevel Level,
    DateOnly EffectiveFrom,
    DateOnly? EffectiveTo,
    NumericMode NumericMode,
    CalendarMode CalendarMode,
    TraceLevel TraceLevel,
    MethodologyEngine Engine = MethodologyEngine.Formulas);

/// <summary>Стан прогону розрахунку.</summary>
/// <remarks>
/// <paramref name="ModulesProfileJson"/> — не діагностика «на майбутнє»:
/// бюджет річного перерахунку 10 хвилин (ПРД-13) тримається на тому, щоб
/// знати, які модулі дають основний час.
/// </remarks>
/// <param name="Id">Ідентифікатор прогону.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="PeriodKey">Період; <c>null</c> — повний рік.</param>
/// <param name="Status">Стан прогону.</param>
/// <param name="StartedAt">Початок.</param>
/// <param name="FinishedAt">Кінець; <c>null</c> — ще виконується.</param>
/// <param name="TriggeredByUserId">Хто запустив; <c>null</c> — за розкладом.</param>
/// <param name="ResultCount">Скільки результатів записано.</param>
/// <param name="ModulesProfileJson">Профіль часу по модулях.</param>
/// <param name="UnmatchedRows">
/// Рядки без правила (D14, інформація, не помилка); <c>null</c> — таких немає або профіль їх не містить.
/// </param>
public sealed record CalculationRunDto(
    long Id,
    int ProjectId,
    int? PeriodKey,
    string Status,
    DateTime StartedAt,
    DateTime? FinishedAt,
    int? TriggeredByUserId,
    int ResultCount,
    string? ModulesProfileJson,
    UnmatchedRowsDto? UnmatchedRows = null);

/// <summary>Рядки документа, яким не підійшло жодне правило розрахунку (D14).</summary>
/// <remarks>
/// ⚠ Це ІНФОРМАЦІЯ: у Land рядок зі статусом «не Running» виключається навмисно й без помилки.
/// Значень комірок тут немає навмисно — лише кількість і ключі рядків.
/// </remarks>
/// <param name="Count">Скільки рядків документа не закрило жодне правило.</param>
/// <param name="Rows">До 10 рядків за зростанням таблиці й номера.</param>
public sealed record UnmatchedRowsDto(int Count, IReadOnlyList<UnmatchedRowItemDto> Rows);

/// <summary>Один рядок без правила (D14).</summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="RowNumber">Номер рядка, з 1, у порядку створення.</param>
/// <param name="RowKey">Публічний ключ рядка.</param>
public sealed record UnmatchedRowItemDto(long TableInstanceId, int RowNumber, string RowKey);

/// <summary>Стан актуального прогону документа за період для аркуша (D14).</summary>
/// <param name="RunId">Актуальний прогін; <c>null</c> — документ за цей період не рахували.</param>
/// <param name="FinishedAt">Коли прогін завершився (UTC).</param>
/// <param name="UnmatchedRows">Рядки без правила; <c>null</c> — таких немає, а також для читача зі звуженою видимістю.</param>
public sealed record CalculationRunStatusDto(long? RunId, DateTime? FinishedAt, UnmatchedRowsDto? UnmatchedRows);

/// <summary>Поточні проблеми розрахунку документа за період (AN-69).</summary>
/// <param name="Items">Проблеми видимих читачеві таблиць; порожньо — проблем немає.</param>
/// <param name="Tables">
/// Що приймають правила методологій кожної таблиці з проблемами (UAT 08.11 b3): колонки, які згадують правила, і
/// допустимі комбінації значень. Таблиці немає — підказки немає (правил з колонками цієї таблиці немає, чинної версії
/// немає або хоч одна колонка прихована від читача).
/// </param>
/// <param name="FormulaErrors">
/// ✎ C-1 (D-475): група «Помилки формул» — ОДИН запис на КОРІНЬ помилки (власна помилка комірки) з кількістю
/// залежних комірок, «не оновлених» через нього (самі залежні позначає сітка, не панель). Залежні, чий корінь у
/// переліку не показаний (закритий читачеві, інший період чи копія), — один запис на таке джерело. Не більше
/// <see cref="MaxFormulaErrors"/> записів; <c>null</c> — помилок немає.
/// </param>
/// <param name="FormulaErrorTotal">✎ C-1: скільки видимих комірок з помилкою (корені й залежні) всього; <c>null</c> — помилок немає.</param>
/// <param name="SourceIssues">
/// ✎ B80 N4 (R3.2): проблеми документа-джерела (HSE400) для споживача зв'язки в стані <c>approvedOnly</c> — місяць
/// споживача не затверджено, а місяць джерела не затверджено; або місяць споживача затверджено, а джерело відтоді
/// змінилося. <c>null</c> — проблем немає, а також ЗАВЖДИ за стану зв'язки <c>any</c>, без споживача чи без
/// документа-джерела за рік.
/// </param>
/// <param name="WaitingValues">Values of sources that wait for an approved period, with what to do about them; <c>null</c> — none.</param>
/// <param name="Compositions">
/// Gas compositions the months were calculated with although their components do not add up to 100 %: one entry for each composition of a
/// month; <c>null</c> — none.
/// </param>
/// <param name="Notes">
/// What the last calculation told about numbers it gave all the same (F400): one entry for each table, month and note. Not problems, nothing counts
/// them; <c>null</c> — none.
/// </param>
public sealed record CalculationIssuesDto(
    IReadOnlyList<CalculationIssueDto> Items,
    IReadOnlyList<CalculationIssueTableHintDto>? Tables = null,
    IReadOnlyList<FormulaErrorIssueDto>? FormulaErrors = null,
    int? FormulaErrorTotal = null,
    IReadOnlyList<SourceIssueDto>? SourceIssues = null,
    IReadOnlyList<Documents.Waiting.WaitingIssueDto>? WaitingValues = null,
    IReadOnlyList<CompositionIssueDto>? Compositions = null,
    IReadOnlyList<RegistryNoteDto>? Notes = null)
{
    /// <summary>✎ C-1: стеля групи «Помилки формул» у відповіді (~150 КБ на найгірший рядок).</summary>
    public const int MaxFormulaErrors = 500;
}

/// <summary>How numbers of a table came about that were given all the same: the entry that owns the rows is not in force, or none is chosen.</summary>
/// <param name="PeriodKey">The month.</param>
/// <param name="Note">Which one: <c>RegistryNote</c>.</param>
/// <param name="TableCode">Table.</param>
/// <param name="SheetCopyId">Copy of the sheet; <c>null</c> — the original.</param>
/// <param name="Rows">How many rows of the table it is about.</param>
public sealed record RegistryNoteDto(int PeriodKey, string Note, string TableCode, long? SheetCopyId, int Rows);

/// <summary>A gas composition a month was calculated with, whose components do not add up to 100 %.</summary>
/// <param name="PeriodKey">The month.</param>
/// <param name="CaseEntryId">The version of the composition; <c>null</c> — the entry stands for the ones that are only counted.</param>
/// <param name="Sum">Sum of the components at the last calculation, mol %; 0 — it has none; <c>null</c> — not one composition.</param>
/// <param name="Count">How many compositions the entry stands for; more than one: at least so many.</param>
/// <param name="StreamName">Name of the stream; <c>null</c> — it has none, or the reader may not see the compositions.</param>
/// <param name="CaseName">Name of the case; <c>null</c> — the reader may not see the compositions.</param>
/// <param name="ValidFrom">First day of the version; <c>null</c> — no limit, or the reader may not see the compositions.</param>
public sealed record CompositionIssueDto(
    int PeriodKey,
    long? CaseEntryId,
    decimal? Sum,
    int Count,
    string? StreamName = null,
    string? CaseName = null,
    DateOnly? ValidFrom = null);

/// <summary>✎ B80 N4 (R3.2): проблема документа-джерела для місяця документа-споживача.</summary>
/// <param name="Kind">
/// <c>SourceMonthNotApproved</c> — місяць споживача не затверджено, а місяць джерела не затверджено (подання й
/// затвердження заблоковано, <c>sourceMonthNotApproved</c>); <c>SourceChangedAfterApproval</c> — місяць споживача
/// затверджено, а місяць джерела зараз не затверджено або затверджено пізніше за споживача (консервативно: і тоді,
/// коли числа ті самі). ✎ land-gas-silent-zero: <c>SourceMonthEmpty</c> — у джерелі за місяць введено самі нулі (складу газу
/// немає), а рядки (<c>Rows</c>) пораховано на ньому; подання не блокує. ✎ no-hardcode PR5: <c>SourceStreamAmbiguous</c> — те саме,
/// але формула рядка обирає таблицю джерела умовою, з якої потік за текстом рядка однозначно не виводиться: названо рядок і
/// всі порожні потоки місяця; подання не блокує.
/// </param>
/// <param name="MonthNumber">Місяць (1–12) документа-споживача, який читає місяць джерела.</param>
/// <param name="SourcePeriodKey">Period of the source document that has the month (J17): 202602 is February or the second quarter.</param>
/// <param name="SourceDocumentId">Документ-джерело; <c>null</c> — читач не може відкрити документ-джерело.</param>
/// <param name="SourceProjectCode">Код проєкту документа-джерела; <c>null</c> — читач не може відкрити документ-джерело.</param>
/// <param name="SourceDocumentKey">Бізнес-ключ документа-джерела; <c>null</c> — читач не може відкрити документ-джерело.</param>
/// <param name="SourceApprovedAt">
/// Коли затверджено місяць джерела (UTC); <c>null</c> — зараз не затверджено або читач не може відкрити документ-джерело.
/// </param>
/// <param name="ApprovedAt">Коли затверджено місяць споживача (UTC, найраніший аркуш); <c>null</c> — не затверджено.</param>
/// <param name="SourceChangedAt">
/// ✎ F5-R (D-570): зв'язка в стані <c>Any</c> — коли востаннє змінено дані місяця джерела після затвердження цього місяця
/// (UTC; вид <c>SourceChangedAfterApproval</c>). Момент не розкриває документа-джерела, тож віддається й читачеві, що його
/// не бачить. <c>null</c> — рядок <c>ApprovedOnly</c>.
/// </param>
/// <param name="Streams">✎ Лише <c>SourceMonthEmpty</c> і <c>SourceStreamAmbiguous</c>: потоки без складу; <c>null</c> — читач не може відкрити джерело.</param>
/// <param name="Rows">✎ Лише <c>SourceMonthEmpty</c> і <c>SourceStreamAmbiguous</c>: зачеплені рядки видимих читачеві таблиць; інакше <c>null</c>.</param>
/// <param name="ApprovedSheets">Names of the approved sheets that hold the older numbers (only <c>SourceChangedAfterApproval</c>); <c>null</c> — the row is about the month as a whole.</param>
/// <param name="SourcePeriodKind">Name of the <c>PeriodKind</c> of the project of the source; <c>null</c> - not known, the key is a month.</param>
public sealed record SourceIssueDto(
    string Kind,
    int MonthNumber,
    int SourcePeriodKey,
    long? SourceDocumentId,
    string? SourceProjectCode,
    string? SourceDocumentKey,
    DateTime? SourceApprovedAt,
    DateTime? ApprovedAt,
    DateTime? SourceChangedAt = null,
    IReadOnlyList<string>? Streams = null,
    IReadOnlyList<SourceIssueRowDto>? Rows = null,
    IReadOnlyList<LocalizedText>? ApprovedSheets = null,
    string? SourcePeriodKind = null);

/// <summary>✎ land-gas-silent-zero: рядок документа-споживача, порахований на місяці джерела без складу.</summary>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="SheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
/// <param name="RowKey">Ключ рядка.</param>
public sealed record SourceIssueRowDto(string TableCode, long? SheetCopyId, string RowKey);

/// <summary>✎ C-1 (D-475): запис групи «Помилки формул» — корінь помилки (або джерело «не оновлено», якого не видно).</summary>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="SheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="RowNumber">Порядковий номер рядка (<c>doc.TableRow.Ordinal</c>) — для підпису «Рядок N».</param>
/// <param name="RowLabelL10n">Назва фіксованого рядка шаблону; <c>null</c> — динамічний рядок (підпис «Рядок N»).</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="ColumnHeaderL10n">Заголовок колонки.</param>
/// <param name="Kind">
/// <c>Error</c> — власна помилка комірки (корінь); <c>Blocked</c> — комірки, не оновлені через помилку в
/// <paramref name="Source"/>, корінь якої в переліку не показаний (адреса — перша з таких комірок).
/// </param>
/// <param name="ErrorCode">Код помилки (для Blocked — код кореня).</param>
/// <param name="Formula">Вираз формули; <c>null</c> — хоч один вхід читачеві закритий.</param>
/// <param name="Inputs">Вхідні значення, що дали помилку (лише видимі колонки); <c>null</c> — для Blocked.</param>
/// <param name="Source">Комірка-причина для Blocked; <c>null</c> — для Error або джерело закрите.</param>
/// <param name="Since">Відколи (UTC).</param>
/// <param name="DependentCount">
/// Error — скільки видимих комірок не оновлено через цей корінь; Blocked — скільки видимих комірок не оновлено через
/// <paramref name="Source"/> (включно з адресою запису).
/// </param>
/// <param name="MonthNumber">
/// ✎ LAND-YEAR L6: місяць (1..12) періоду, у якому лежить помилка, — лише документ річної розкладки
/// (<c>YearWithMonthColumns</c>); <c>null</c> — інша розкладка.
/// </param>
/// <param name="SourceTemplateCode">
/// ✎ no-hardcode-templates PR9d: формула читає документ шаблону-джерела напряму (ребро DOCVALUE) — код цього шаблону;
/// клієнт показує причину «дані джерела» і веде до документа цього шаблону. <c>null</c> — формула документа-джерела не
/// читає або хоч один вхід читачеві закритий (як і <paramref name="Formula"/>).
/// </param>
/// <param name="Miss">The registry search that found nothing (<c>#N/A</c>); <c>null</c> - as in the slice of the table.</param>
public sealed record FormulaErrorIssueDto(
    string TableCode, long? SheetCopyId, string RowKey, int RowNumber, LocalizedText? RowLabelL10n,
    string ColumnCode, LocalizedText ColumnHeaderL10n, string Kind, string ErrorCode, string? Formula,
    IReadOnlyList<FormulaErrorInputDto>? Inputs, Documents.Dto.FormulaErrorSourceDto? Source, DateTime Since,
    int DependentCount, int? MonthNumber = null, string? SourceTemplateCode = null, Documents.Dto.RegistryMissDto? Miss = null);

/// <summary>✎ C-1 (D-475): вхідне значення помилки формули.</summary>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="PeriodOffset">0 — поточний період; −1 — попередній тощо.</param>
/// <param name="Value">Значення текстом (інваріантна культура); <c>null</c> — порожньо.</param>
public sealed record FormulaErrorInputDto(string TableCode, string RowKey, string ColumnCode, int PeriodOffset, string? Value);

/// <summary>Що приймають правила методологій таблиці (UAT 08.11 b3).</summary>
/// <param name="TableCode">Код таблиці шаблону.</param>
/// <param name="SheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
/// <param name="Methodologies">Методології, чиї правила дали варіанти: код і назва (людині показується назва).</param>
/// <param name="Columns">Колонки, які згадують правила, у порядку колонок таблиці.</param>
/// <param name="Options">
/// Допустимі комбінації: кожен елемент — значення в порядку <paramref name="Columns"/>; порожній рядок у позиції —
/// правило цю колонку не обмежує. Без повторів, за зростанням.
/// </param>
/// <param name="UnrecognizedCondition">
/// ✎ integ-ms-script-rules: текст умови <c>where</c> версії-скрипта, з якої правил не виведено (не рівності) — тоді
/// <paramref name="Columns"/> і <paramref name="Options"/> порожні, а клієнт чесно каже «умову не розпізнано»;
/// <c>null</c> — підказка з правил.
/// </param>
/// <param name="OptionsPart"><paramref name="Options"/> are a part; <c>null</c> - whole.</param>
public sealed record CalculationIssueTableHintDto(
    string TableCode,
    long? SheetCopyId,
    IReadOnlyList<CalculationIssueMethodologyDto> Methodologies,
    IReadOnlyList<CalculationIssueColumnDto> Columns,
    IReadOnlyList<IReadOnlyList<string>> Options,
    string? UnrecognizedCondition = null,
    Common.ListPart? OptionsPart = null);

/// <summary>Методологія підказки таблиці.</summary>
/// <param name="Code">Код методології.</param>
/// <param name="NameL10n">Назва мовами каталогу; <c>null</c> — невідома (показується код).</param>
public sealed record CalculationIssueMethodologyDto(string Code, LocalizedText? NameL10n);

/// <summary>Колонка, яку згадують правила методології.</summary>
/// <param name="Code">Код колонки.</param>
/// <param name="NameL10n">Заголовок колонки мовами каталогу.</param>
public sealed record CalculationIssueColumnDto(string Code, LocalizedText NameL10n);

/// <summary>Одна поточна проблема розрахунку: рядок, який правило методології не охопило (AN-69).</summary>
/// <remarks>
/// Значення комірок — лише в колонках, які згадують правила (<see cref="CalculationIssuesDto.Tables"/>), і лише коли
/// читач бачить ці колонки (UAT 08.11 b3).
/// </remarks>
/// <param name="TableCode">Код таблиці шаблону.</param>
/// <param name="SheetCopyId">Копія аркуша; <c>null</c> — оригінал.</param>
/// <param name="RowNumber">Номер рядка, з 1, у порядку створення.</param>
/// <param name="RowKey">Публічний ключ рядка.</param>
/// <param name="Kind">
/// Вид проблеми: <c>NoMatchingRule</c>, <c>CategoryRuleRejected</c> (✎ 10.11) або <c>MissingInputs</c> (AN-164: правило
/// закрило рядок, але формулам бракує входів — жодного результату); ✎ B66: <c>StepError</c> (вихід методики рядка без
/// результату через помилку формули — <c>#VALUE</c>, <c>#ARG</c>…; одна проблема на рядок) і <c>RowInactive</c> (рядки,
/// відсіяні фільтром активності D-425;
/// ОДИН підсумок на таблицю: перший рядок і кількість). Перелік відкритий — невідомий вид клієнт показує як «без правила».
/// </param>
/// <param name="MethodologyCode">Методологія прив'язки таблиці; <c>null</c> — невідома.</param>
/// <param name="DetectedAt">Коли виявлено (UTC).</param>
/// <param name="CurrentValues">
/// Значення рядка в колонках підказки таблиці (<c>tables[].columns</c>, той самий порядок);
/// <c>null</c> — підказки для таблиці немає; порожній рядок у позиції — комірка порожня.
/// </param>
/// <param name="RuleCode">
/// ✎ 10.11: лише для <c>CategoryRuleRejected</c> і <c>MissingInputs</c> — правило методології, що закрило рядок;
/// <c>null</c> — невідоме.
/// </param>
/// <param name="Columns">
/// ✎ 10.11: лише для <c>CategoryRuleRejected</c> і <c>MissingInputs</c> — порожні колонки рядка, які треба заповнити (для
/// <c>CategoryRuleRejected</c> — ті, що читає правило категорії; для <c>MissingInputs</c> — ті, що читають формули версії),
/// у порядку колонок таблиці; <c>null</c> — назвати не вдалося або колонка прихована від читача.
/// </param>
/// <param name="MonthNumber">
/// ✎ LAND-YEAR L6: місяць (1..12) періоду прогону, якому належить проблема, — лише документ річної розкладки
/// (<c>YearWithMonthColumns</c>): рядок річного аркуша один, а прогони методологій — по місяцях. <c>null</c> — інша
/// розкладка.
/// </param>
/// <param name="StepCode">✎ B66: лише для <c>StepError</c> — код першого виходу методики без результату; інакше <c>null</c>.</param>
/// <param name="ErrorCode">✎ B66: лише для <c>StepError</c> — код помилки цього виходу (<c>#VALUE</c>…); інакше <c>null</c>.</param>
/// <param name="AffectedCount">
/// ✎ B66: <c>StepError</c> — скільки різних виходів рядка без результату; <c>RowInactive</c> — скільки рядків таблиці відсіяно
/// фільтром активності; інакше <c>null</c>.
/// </param>
/// <param name="MethodologyId">✎ D-565: методологія проблеми — для переходу до її прапора трасування; <c>null</c> — невідома.</param>
/// <param name="TraceSteps">
/// ✎ D-565: лише для <c>StepError</c> — чи записав ПРОГІН, що дав проблему, кроки цієї методології
/// (<see cref="TraceStepsRecorded"/> — показати крок, що впав, і його входи; <see cref="TraceStepsNotRecorded"/> — трасування
/// було вимкнено, кроків немає); <c>null</c> — не <c>StepError</c> або факт невідомий.
/// </param>
/// <param name="RowKeys">Only for <c>YearResultMissing</c> - every row that has no number of the year; otherwise <c>null</c>.</param>
public sealed record CalculationIssueDto(
    string TableCode,
    long? SheetCopyId,
    int RowNumber,
    string RowKey,
    string Kind,
    string? MethodologyCode,
    DateTime DetectedAt,
    IReadOnlyList<string>? CurrentValues = null,
    string? RuleCode = null,
    IReadOnlyList<CalculationIssueColumnDto>? Columns = null,
    int? MonthNumber = null,
    string? StepCode = null,
    string? ErrorCode = null,
    int? AffectedCount = null,
    int? MethodologyId = null,
    string? TraceSteps = null,
    IReadOnlyList<string>? RowKeys = null)
{
    /// <summary>✎ D-565: прогін записав кроки методології.</summary>
    public const string TraceStepsRecorded = "Recorded";

    /// <summary>✎ D-565: прогін кроків методології не записав (трасування вимкнено).</summary>
    public const string TraceStepsNotRecorded = "NotRecorded";
}
