using Ecr.Application.Common;

namespace Ecr.Application.Ports;

/// <summary>Зміна комірки в журналі, як її бачить читач аудиту.</summary>
/// <param name="ChangedAt">Момент зміни в UTC.</param>
/// <param name="PeriodKey">Звітний період.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="RowKey">Ключ рядка — щоб журнал читався без join.</param>
/// <param name="ColumnDefId">Колонка.</param>
/// <param name="OldValue">Старе значення.</param>
/// <param name="NewValue">Нове значення.</param>
/// <param name="ChangedByUserId">Автор — <b>UserId</b>, не SID (R-A2, D-86).</param>
/// <param name="Origin">Звідки зміна: правка, імпорт, перерахунок, міграція.</param>
/// <param name="IsLateEdit">Зміна в <c>Grace</c> або після <c>Reopen</c> (D-70).</param>
/// <param name="IsOutOfWindow">Правка за політикою <c>Warn</c> поза вікном доступу (<c>ФВ-2.16</c>, <c>D-239</c>).</param>
/// <param name="ChangedByDisplayName">
/// Ім'я автора (<c>sec.User.DisplayName</c>); <c>null</c> — запису користувача
/// вже немає (`R-18`). ⛔ Не логін: логін і SID показувати людині заборонено
/// (R-A2, D-86). Журнал показував «By user 3» — число, з яким аудитор нічого
/// не зробить.
/// </param>
/// <param name="DocumentBusinessKey">Бізнес-ключ документа; <c>null</c> — документа вже немає.</param>
/// <param name="DocumentNameL10n">Людська назва документа, якщо її задано.</param>
/// <param name="ColumnCode">Код колонки; <c>null</c> — колонки вже немає.</param>
/// <param name="ColumnHeaderL10n">Заголовок колонки мовами каталогу.</param>
/// <param name="ColumnDataType">
/// Тип колонки (<c>Decimal</c>, <c>Date</c>…) — щоб клієнт показав значення
/// за правилом показу (U-05/U-24), а не у форматі сховища
/// (<c>53.1771000000000000</c>).
/// </param>
/// <param name="SheetCode">Код аркуша колонки (UI-38, C1); <c>null</c> — колонки вже немає.</param>
/// <param name="SheetNameL10n">Назва аркуша мовами каталогу.</param>
/// <param name="TableCode">Код таблиці колонки.</param>
/// <param name="TableNameL10n">Назва таблиці мовами каталогу.</param>
/// <param name="RowLabelL10n">
/// Підпис фіксованого рядка (<c>cfg.RowDef.LabelL10n</c>) за ключем рядка; <c>null</c> — рядок динамічний
/// або визначення вже немає. Лише структура, значень комірок тут немає.
/// </param>
/// <param name="FromArchive">
/// НФ-8.9.6 / D-247: рядок прочитано з архіву аудиту (<c>arc.AuditCellChange</c>, партиція перенесена
/// <c>arc.usp_ArchiveAudit</c>), а не з гарячої <c>aud.CellChange</c>. Лише позначка джерела: значення, автор і
/// межі читання ті самі, що в гарячого рядка.
/// </param>
/// <param name="IsOverwrite">
/// ✎ D-447: правка свідомо перезаписала рядок, змінений кимось іншим після експорту книги
/// (<c>aud.CellChange.IsOverwrite</c>). Окремо від <paramref name="Origin"/>: у погоджувача
/// <c>Origin = ApproverEdit</c>, і перезапис видно лише з цього прапорця.
/// </param>
/// <param name="Id">Ідентифікатор рядка журналу (другий складник курсора); у відповідь API не потрапляє.</param>
/// <param name="Reason">
/// ✎ D-461: причина ручного значення замість формули (<c>aud.CellChange.Reason</c>, <c>Origin = FormulaOverride</c>);
/// <c>null</c> — інші походження.
/// </param>
/// <param name="ColumnScale">
/// Масштаб колонки (<c>cfg.ColumnDef.Scale</c>): клієнт показує число з НЕ МЕНШЕ стількома знаками після коми, як
/// сітка (U-05); <c>null</c> — масштабу не задано або колонки вже немає.
/// </param>
/// <param name="RowOrdinal">
/// ✎ AC-13 / ✎ DOCUX b19: номер рядка на екрані (від 1) — позиція в порядку зрізу (рядки шаблону за <c>RowDef.Ordinal</c>,
/// далі додані людиною за <c>TableRow.Id</c>), як «row N» у рядку формули; НЕ <c>doc.TableRow.Ordinal</c> (у доданого — 0) — щоб рядок, доданий людиною (без
/// мітки шаблону, ключ — GUID), читався «Row N». <c>null</c> — рядка вже немає в <c>doc.TableRow</c> (видалено фізично,
/// період в архіві).
/// </param>
/// <param name="OldValueLabelL10n">
/// ✎ DOCUX (огляд UI 27.11): довідникова колонка — назва запису старого значення (як у комірці); <c>null</c> — не
/// довідник, порожньо або запису вже немає. Сирий id — у значенні (CSV-експорт — лише він).
/// </param>
/// <param name="NewValueLabelL10n">Те саме для нового значення.</param>
/// <param name="TableInstanceId">
/// ✎ DOCUX (b19): екземпляр таблиці рядка (<c>doc.TableRow.TableInstanceId</c>) — лише для обчислення номера рядка на екрані
/// (<c>CellChangeRowPositions</c>); у відповідь не йде. <c>null</c> — рядка вже немає (архів, видалено).
/// </param>
/// <param name="RowAddedByUser">
/// ✎ Борги 27.11 (п. 5): ключ рядка не є рядком шаблону таблиці колонки (<c>cfg.RowDef</c>, і видалений теж) — рядок
/// додала людина (динамічний). Клієнт показує «рядок, доданий користувачем», коли ні мітки, ні номера на екрані немає
/// (рядок видалено, період в архіві), а не технічний ключ (GUID чи згенерований <c>p1-T3_00-0020</c>). Рядок шаблону
/// лишає свій код; колонки вже немає — <c>false</c> (невідомо).
/// </param>
/// <param name="PeriodKind">Name of the <c>PeriodKind</c> of the project (J17), filled by the list; <c>null</c> - not known.</param>
/// <param name="InPlaceOfDisplayName">
/// The owner of the document in whose place the author was working in it at that moment, filled by the list; <c>null</c> - in nobody's, or a recalculation.
/// </param>
/// <param name="AuthorStoodIn">Whether the author has ever had an entry in place of the present owner of the document; not in the answer.</param>
public sealed record CellChangeView(
    DateTime ChangedAt,
    int PeriodKey,
    long DocumentId,
    string RowKey,
    int ColumnDefId,
    string? OldValue,
    string? NewValue,
    int ChangedByUserId,
    string Origin,
    bool IsLateEdit,
    string? ChangedByDisplayName = null,
    string? DocumentBusinessKey = null,
    Ecr.Domain.ValueObjects.LocalizedText? DocumentNameL10n = null,
    string? ColumnCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? ColumnHeaderL10n = null,
    string? ColumnDataType = null,
    bool IsOutOfWindow = false,
    string? SheetCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? SheetNameL10n = null,
    string? TableCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? TableNameL10n = null,
    Ecr.Domain.ValueObjects.LocalizedText? RowLabelL10n = null,
    bool FromArchive = false,
    bool IsOverwrite = false,
    [property: System.Text.Json.Serialization.JsonIgnore] long Id = 0,
    string? Reason = null,
    int? ColumnScale = null,
    int? RowOrdinal = null,
    Ecr.Domain.ValueObjects.LocalizedText? OldValueLabelL10n = null,
    Ecr.Domain.ValueObjects.LocalizedText? NewValueLabelL10n = null,
    [property: System.Text.Json.Serialization.JsonIgnore] long? TableInstanceId = null,
    bool RowAddedByUser = false,
    string? PeriodKind = null,
    string? InPlaceOfDisplayName = null,
    [property: System.Text.Json.Serialization.JsonIgnore] bool AuthorStoodIn = false);

/// <summary>
/// ✎ AC-8: колонка, яку змінювали в документі у вікні, — варіант фільтра «Column» (незалежно від завантажених сторінок
/// журналу). Лише структура: значень тут немає.
/// </summary>
/// <param name="ColumnDefId">Колонка — значення фільтра.</param>
/// <param name="ColumnCode">Код колонки; <c>null</c> — колонки вже немає.</param>
/// <param name="ColumnHeaderL10n">Заголовок колонки мовами каталогу.</param>
/// <param name="SheetCode">Код аркуша колонки.</param>
/// <param name="SheetNameL10n">Назва аркуша мовами каталогу.</param>
/// <param name="TableCode">Код таблиці колонки.</param>
/// <param name="TableNameL10n">Назва таблиці мовами каталогу.</param>
public sealed record CellChangeColumnView(
    int ColumnDefId,
    string? ColumnCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? ColumnHeaderL10n = null,
    string? SheetCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? SheetNameL10n = null,
    string? TableCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? TableNameL10n = null);

/// <summary>Підсумок журналу змін комірок за вікном (UI-38, C2) — лише те, що читач бачить.</summary>
/// <param name="Total">Усього змін у вікні й за фільтром.</param>
/// <param name="Today">З них — за поточну добу UTC (зміни вікна, що припали на сьогодні).</param>
/// <param name="ByImport">З них — імпортом (<c>Origin = Import</c>).</param>
/// <param name="ByRecalculation">З них — перерахунком (<c>Origin = Recalculation</c>).</param>
/// <remarks>
/// ⚠ There is deliberately no counter of late edits (<c>late</c>) here — coordinator decision. The filtered index
/// <c>IX_CellChange_LateEdit</c> (<c>IsLateEdit = 1</c>) in <c>aud.CellChange</c> ALREADY exists
/// (<c>11-audit-tables.sql</c>); a separate <c>COUNT</c> over <c>IsLateEdit = 1</c> costs ~8 ms on 6 million rows (measurement AN-55),
/// but counting per column (which is also the first page's <c>totalCount</c>) is more expensive — ~40 thousand reads.
/// </remarks>
public sealed record CellChangeSummaryView(long Total, long Today, long ByImport, long ByRecalculation);

/// <summary>Лічильники журналу в розрізі колонки: сирі, ще БЕЗ відсіву за межами читання.</summary>
/// <param name="ColumnDefId">Колонка.</param>
/// <param name="Total">Усього змін.</param>
/// <param name="Today">За поточну добу UTC.</param>
/// <param name="ByImport">Імпортом.</param>
/// <param name="ByRecalculation">Перерахунком.</param>
public sealed record CellChangeColumnCount(int ColumnDefId, long Total, long Today, long ByImport, long ByRecalculation);

/// <summary>Структурна зміна в журналі, як її бачить читач.</summary>
/// <param name="ChangedAt">Момент зміни в UTC.</param>
/// <param name="EntityType">Сутність: <c>cfg.RegistryDef</c>, <c>cfg.RegistryRuleDef</c>.</param>
/// <param name="EntityId">Ідентифікатор сутності; <c>0</c> — операція над набором.</param>
/// <param name="Operation">Що зробили: <c>SaveRules</c>, <c>SwitchSourceSet</c>.</param>
/// <param name="OldJson">Стан до зміни.</param>
/// <param name="NewJson">Стан після зміни.</param>
/// <param name="ChangeReason">Причина, якщо її вимагала операція.</param>
/// <param name="ChangedByUserId">Автор — <b>UserId</b>, не SID (R-A2, D-86).</param>
/// <param name="ChangedByDisplayName">Ім'я автора (`R-18`); <c>null</c> — запису користувача вже немає.</param>
/// <param name="EntityLabel">Читабельний підпис сутності (код/назва на цей момент); <c>null</c> — не визначено або сутність видалено: показується ідентифікатор.</param>
public sealed record StructureChangeView(
    DateTime ChangedAt,
    string EntityType,
    int EntityId,
    string Operation,
    string? OldJson,
    string? NewJson,
    string? ChangeReason,
    int ChangedByUserId,
    string? ChangedByDisplayName = null,
    string? EntityLabel = null);

/// <summary>Фільтр журналу змін комірок.</summary>
/// <remarks>
/// ⛔ Вікно часу — ОБОВ'ЯЗКОВІ поля запису, а не необов'язкові параметри:
/// <c>aud.CellChange</c> партиційована за <c>ChangedAt</c>, і запит без меж
/// пішов би по всіх партиціях, включно з архівними. Решта полів лише звужує
/// вже відсічений вікном набір і тому має значення за замовчуванням.
///
/// ⚠ Why a record and not seven positional parameters. The signature
/// <c>(from, to, documentId, rowKey, columnDefId, userId, origin, lateOnly, page, ct)</c>
/// consists of four optional identifiers in a row, two of which are
/// integers: <c>columnDefId</c> and <c>changedByUserId</c> swapped
/// compile silently and yield the journal of ANOTHER cell. Named fields make
/// such a swap impossible.
/// </remarks>
/// <param name="From">Початок вікна в UTC, включно.</param>
/// <param name="To">Кінець вікна в UTC, виключно.</param>
/// <param name="DocumentId">Фільтр за документом; <c>null</c> — усі.</param>
/// <param name="RowKey">Ключ рядка; має сенс лише разом із <paramref name="DocumentId"/>.</param>
/// <param name="ColumnDefId">Колонка; має сенс лише разом із <paramref name="DocumentId"/>.</param>
/// <param name="ChangedByUserId">Автор зміни — <b>UserId</b>, не SID (R-A2, D-86).</param>
/// <param name="Origin">Походження: <c>UserEdit</c>, <c>Import</c>, <c>Recalculation</c>, <c>Migration</c>.</param>
/// <param name="LateOnly">Лише пізні правки (<c>Grace</c>/після <c>Reopen</c>, D-70).</param>
/// <param name="Query">
/// Пошук (UI-38, C3): підрядок бізнес-ключа документа, ключа рядка або коду колонки; обробник обрізає його
/// до 100 знаків. <c>null</c> — без пошуку. Спецсимволи <c>LIKE</c> (<c>% _ [ \</c>) — буквальні.
/// </param>
/// <param name="VisibleColumnIds">
/// R-11 (S6): колонки, зміни яких читач БАЧИТЬ; <c>null</c> — без обмеження (наскрізний журнал без документа).
/// Застосовується в SQL ДО <c>TOP</c>/курсора, тож сторінка, <c>nextCursor</c> і підрахунок рахуються по видимих;
/// порожній перелік — жодного рядка. Колонка, якої немає в переліку, невидима (закрито за замовчуванням).
/// </param>
/// <param name="HumanOnly">Only the "human" origins (<c>CellChangeOrigins.HumanOriginsSql</c>): without recalculation, integration, migration.</param>
/// <param name="PeriodKey">
/// AN-98 (N3-07): звітний період змін; <c>null</c> — усі. Це вісь, відмінна від вікна <c>ChangedAt</c> (місяць зміни ≠
/// звітний період), тож без неї історія комірки збирала зміни ВСІХ періодів документа, а клієнт відсіював чужі вже
/// після того, як сервер віддав сторінку.
/// </param>
/// <param name="Sort">Page order; newest first by default (the general journal used to go oldest first).</param>
/// <param name="ColumnLineage">
/// V-4: Id тієї самої колонки в інших версіях шаблону (<c>IColumnPathMapper.LineageAsync</c>); з <paramref name="ColumnDefId"/>
/// фільтр — <c>IN</c> по цьому переліку, бо журнал до переносу проєкту лишається на Id старої версії. <c>null</c> або
/// один елемент — звичайна рівність.
/// </param>
/// <param name="OwnerPeriodColumns">
/// Q-17 (LAND-YEAR G1/G2): пари «період-власник → колонки», зміни яких для періоду перегляду <paramref name="PeriodKey"/>
/// лежать В ІНШОМУ періоді (не-місячна колонка таблиці «місяці в колонках» — якір року, місячна M{m} — період m; туди їх
/// пише PATCH). Діє лише разом із <paramref name="PeriodKey"/>: умова періоду стає «<c>PeriodKey</c> перегляду АБО пара
/// (період, колонка) з переліку». Решта звужень (<paramref name="VisibleColumnIds"/>, документ, автор…) діють на обидві
/// гілки. <c>null</c> або порожньо — умова періоду дослівно як була. Перелік складає обробник ПІСЛЯ меж читання (логічна
/// адреса + межа D-214 періоду-власника), порт його не розширює.
/// </param>
/// <param name="AuthorKey">Author key from the screen address (<c>AuditAuthorView.Key</c>, <c>system</c>, <c>anonymous</c>); the handler derives <c>ChangedByUserId</c> from it.</param>
/// <param name="OtherPeriodKeys">
/// ✎ LAND-YEAR L6 (річний журнал аркуша): інші періоди (місяці року), зміни яких беруться разом з
/// <paramref name="PeriodKey"/> — лише ті, де читач бачить УСІ колонки <paramref name="VisibleColumnIds"/> (обробник
/// перевіряє межі кожного місяця; місяць із вужчими межами йде парами <paramref name="OwnerPeriodColumns"/>). Діє лише
/// разом із <paramref name="PeriodKey"/>; <c>null</c> або порожньо — як без нього.
/// </param>
/// <param name="MonthColumns">
/// The columns the reader sees, month by month, when they are not the same in every month: a change is found only by its own month and
/// column, a month outside every span has none. <paramref name="VisibleColumnIds"/> is then the union of all of them and does not
/// open anything by itself. <c>null</c> - the same columns in every month.
/// </param>
public sealed record CellChangeFilter(
    DateTime From,
    DateTime To,
    long? DocumentId = null,
    string? RowKey = null,
    int? ColumnDefId = null,
    int? ChangedByUserId = null,
    string? Origin = null,
    bool LateOnly = false,
    string? Query = null,
    IReadOnlyList<int>? VisibleColumnIds = null,
    int? PeriodKey = null,
    bool HumanOnly = false,
    AuditSort Sort = AuditSort.ChangedAtDesc,
    IReadOnlyList<int>? ColumnLineage = null,
    IReadOnlyList<CellChangeOwnerColumns>? OwnerPeriodColumns = null,
    IReadOnlyList<int>? OtherPeriodKeys = null,
    string? AuthorKey = null,
    IReadOnlyList<CellChangeMonthColumns>? MonthColumns = null)
{
    /// <summary>The filter addresses EXACTLY ONE cell — document, row and column.</summary>
    /// <remarks>
    /// ⚠ Це не зручність, а МЕЖА ДОСТУПУ (D15-16): історію своєї комірки
    /// бачить той, хто бачить документ, а загальний журнал — лише
    /// <c>Security.ViewAudit</c>. Адреса комірки повна тоді й лише тоді, коли
    /// задані всі три складники: без <c>ColumnDefId</c> запит віддав би весь
    /// рядок, без <c>RowKey</c> — усю колонку документа.
    /// </remarks>
    public bool IsSingleCell
        => DocumentId is not null && RowKey is not null && ColumnDefId is not null;

    /// <summary>The filter mentions a cell address but without a document — there is no address.</summary>
    /// <remarks>
    /// <c>RowKey</c> унікальний у межах екземпляра таблиці, а не системи:
    /// «R1» є в кожному документі. Пошук за ним без <c>DocumentId</c> зібрав
    /// би рядки з чужих документів і виглядав би як відповідь.
    /// </remarks>
    public bool IsCellAddressWithoutDocument
        => DocumentId is null && (RowKey is not null || ColumnDefId is not null);

}

/// <summary>Q-17: columns whose changes for the view period lie in the owner period (<see cref="CellChangeFilter.OwnerPeriodColumns"/>).</summary>
/// <param name="PeriodKey">Owner period (key of <c>aud.CellChange.PeriodKey</c>).</param>
/// <param name="ColumnDefIds">Columns of this owner.</param>
public sealed record CellChangeOwnerColumns(int PeriodKey, IReadOnlyList<int> ColumnDefIds);

/// <summary>Months with the same visible columns (<see cref="CellChangeFilter.MonthColumns"/>).</summary>
/// <param name="Spans">First and last month of each span, both included.</param>
/// <param name="ColumnDefIds">Columns the reader sees in them.</param>
public sealed record CellChangeMonthColumns(IReadOnlyList<(int From, int To)> Spans, IReadOnlyList<int> ColumnDefIds)
{
    /// <summary>Whether a change of this month and column may be shown.</summary>
    /// <param name="periodKey">Month of the change.</param>
    /// <param name="columnDefId">Its column.</param>
    public bool Holds(int periodKey, int columnDefId)
        => Spans.Any(s => periodKey >= s.From && periodKey <= s.To) && ColumnDefIds.Contains(columnDefId);
}

/// <summary>Filter of the general journal of structural changes (<c>BE-16</c>).</summary>
/// <remarks>
/// ⛔ The time window consists of REQUIRED fields, for the same reason as in
/// <see cref="CellChangeFilter"/>: <c>aud.StructureChange</c> lies on
/// <c>ps_AuditByMonth(ChangedAt)</c> with the clustered key <c>(ChangedAt, Id)</c>
/// (<c>11-audit-tables.sql</c>), so the window cuts the partitions and is also
/// the only indexed access to the table.
/// </remarks>
/// <param name="From">Початок вікна в UTC, включно.</param>
/// <param name="To">Кінець вікна в UTC, виключно.</param>
/// <param name="EntityType">Тип сутності (<c>cfg.RegistryDef</c> тощо); <c>null</c> — усі.</param>
/// <param name="ChangedByUserId">Автор зміни — <b>UserId</b>, не SID (R-A2, D-86).</param>
/// <param name="Sort">Порядок сторінок (типово — найновіші першими).</param>
public sealed record StructureChangeFilter(
    DateTime From,
    DateTime To,
    string? EntityType = null,
    int? ChangedByUserId = null,
    AuditSort Sort = AuditSort.ChangedAtDesc);

/// <summary>Last change of one cell — who and when (<c>BE-06</c>).</summary>
/// <remarks>
/// ⛔ Це ВІДПОВІДЬ НА ПИТАННЯ КОРИСТУВАЧА «чия правка і коли», а не рядок
/// журналу: значення комірки сюди не входить навмисно. Чинне значення живе в
/// <c>doc.CellValue</c>, і взяти його з <c>NewValue</c> аудиту означало б
/// показати те, що записали ОСТАННІМ разом у вікні, а не те, що в комірці
/// лежить зараз. Різниця видна рівно тоді, коли вона найдорожча: зміна поза
/// вікном або запис в обхід журналу.
/// </remarks>
/// <param name="ChangedAt">Момент зміни в UTC.</param>
/// <param name="ChangedByUserId">Автор — <b>UserId</b>, не SID (R-A2, D-86).</param>
/// <param name="ChangedByDisplayName">
/// Відображуване ім'я автора (<c>sec.User.DisplayName</c>); <c>null</c> —
/// запису користувача вже немає. ⛔ Саме <c>DisplayName</c>, не <c>UserName</c>:
/// логін і SID показувати людині заборонено (R-A2, D-86), а «чия це правка»
/// логіном не відповідається — у діалозі конфлікту має стояти ім'я.
/// </param>
/// <param name="Origin">
/// Origin: <c>UserEdit</c>, <c>Import</c>, <c>ImportOverwrite</c>,
/// <c>Recalculation</c>, <c>Migration</c>. A person is <c>UserEdit</c>,
/// <c>Import</c>, <c>ImportOverwrite</c>
/// (<see cref="Ecr.Application.Documents.CellChangeOrigins.IsHuman"/>); the rest is the system.
/// </param>
public sealed record LastCellChange(
    DateTime ChangedAt,
    int ChangedByUserId,
    string? ChangedByDisplayName,
    string Origin);

/// <summary>
/// Audit reads. The journal is **read only**: there are no mutating methods here and there
/// will not be — a journal that can be edited is not evidence.
/// </summary>
public interface IAuditReader
{
    /// <summary>
    /// History of cell changes in a time window.
    /// </summary>
    /// <remarks>
    /// ⚠ Вікно <see cref="CellChangeFilter.From"/>…<see cref="CellChangeFilter.To"/>
    /// **обов'язкове**: <c>aud.CellChange</c> партиційована за <c>ChangedAt</c>,
    /// і запит без меж пішов би по всіх партиціях, включно з архівними. Місяць
    /// зміни і звітний період — різні осі: правка за січень може статися в березні.
    ///
    /// ⛔ НФ-8.9.6 / D-247: читач бачить і ГАРЯЧИЙ журнал (<c>aud.CellChange</c>), і АРХІВ
    /// (<c>arc.AuditCellChange</c>, партиції, перенесені <c>arc.usp_ArchiveAudit</c>): зміни, які вікно
    /// захоплює з обох таблиць, йдуть ОДНІЄЮ видачею за ключем <c>(ChangedAt, Id)</c> (Id в архіві ті самі, що були
    /// в гарячій таблиці, — SWITCH їх зберігає), тож курсор не помічає межі «гаряче/архів». Усі звуження фільтра,
    /// включно з <see cref="CellChangeFilter.VisibleColumnIds"/>, застосовуються до обох таблиць ОДНИМ текстом
    /// умови: архів не може бути слабшим за гарячий журнал. Рядок з архіву несе <see cref="CellChangeView.FromArchive"/>.
    /// </remarks>
    /// <param name="filter">Window and narrowing of the journal.</param>
    /// <param name="page">Cursor pagination.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PagedResult<CellChangeView>> ReadCellChangesAsync(
        CellChangeFilter filter, CursorRequest page, CancellationToken ct);

    /// <summary>
    /// Лічильники змін комірок у вікні в розрізі колонки (UI-38, C2/C4).
    /// </summary>
    /// <remarks>
    /// ⚠ Сирі лічильники по ВСІХ колонках вікна: відсів за межами читання (S6) робить виклик над словником
    /// колонок — читач ніколи не отримує суму з прихованих. Один прохід по вікну, без N+1.
    ///
    /// ⚠ NFR-8.9.6: counts the same as <see cref="ReadCellChangesAsync"/> returns — the hot journal plus the
    /// archive (<c>arc.AuditCellChange</c>) within the window; the page sum and the total do not diverge at the archive boundary.
    /// </remarks>
    /// <param name="filter">Вікно й звуження журналу (курсор не застосовується).</param>
    /// <param name="todayStartUtc">Початок поточної доби UTC.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<CellChangeColumnCount>> CountCellChangesByColumnAsync(
        CellChangeFilter filter, DateTime todayStartUtc, CancellationToken ct);

    /// <summary>
    /// ✎ AC-8: різні колонки журналу змін комірок у вікні й за фільтром (гаряче + архів) з підписами — варіанти фільтра
    /// «Column».
    /// </summary>
    /// <remarks>
    /// ⛔ Межі читання <see cref="CellChangeFilter.VisibleColumnIds"/> — у ЗАПИТІ тим самим текстом умови, що й у
    /// сторінці (<c>@visibleSet</c>): прихована колонка не потрапляє в перелік навіть підписом. Порожній перелік — жодної.
    /// </remarks>
    /// <param name="filter">Window and narrowing of the journal (the cursor is not applied).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<CellChangeColumnView>> ReadChangedColumnsAsync(CellChangeFilter filter, CancellationToken ct);

    /// <summary>
    /// History of structural changes of one configuration entity.
    /// </summary>
    /// <remarks>
    /// ⚠ The lookup key is a "type + identifier" pair, and
    /// <b>several</b> types are passed: the history of a registry consists of changes of the
    /// <c>cfg.RegistryDef</c> itself and of its rules. Asking for them in separate queries
    /// would mean stitching two ordered streams in the application and
    /// shuffling the pages.
    ///
    /// ⚠ The window is not required here, although <c>aud.StructureChange</c> lies on
    /// <c>ps_AuditByMonth</c>, like <c>aud.CellChange</c>: structural changes
    /// are a handful per day. The volume is limited by <paramref name="limit"/>.
    /// </remarks>
    /// <param name="entityTypes">Типи сутностей; порожній набір — нічого.</param>
    /// <param name="entityId">Ідентифікатор сутності.</param>
    /// <param name="limit">Скільки останніх записів віддати.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<StructureChangeView>> ReadStructureChangesAsync(
        IReadOnlyList<string> entityTypes, int entityId, int limit, CancellationToken ct);

    /// <summary>
    /// B18: whether the archive of the journal holds a change of this entity since a moment. <see cref="ReadStructureChangesAsync"/> reads only what is not
    /// archived yet, so its caller has to say that the list is not whole.
    /// </summary>
    /// <param name="entityType">Type of the entity.</param>
    /// <param name="entityId">Entity.</param>
    /// <param name="since">The moment, UTC.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>false</c> also when the account of the service may not read the archive; that is in the log of the service.</returns>
    public Task<bool> HasArchivedStructureChangeAsync(string entityType, int entityId, DateTime since, CancellationToken ct);

    /// <summary>
    /// Source set switches (<c>SwitchSourceSet</c>, <c>FR-13.10</c>) that name a registry.
    /// </summary>
    /// <remarks>
    /// ⛔ S18: фільтр за кодом — у ЗАПИТІ, до <paramref name="limit"/>. Перемикання пишеться одним
    /// записом на весь набір із <c>EntityId = 0</c>, і «останні N, потім фільтр» губило перемикання
    /// довідника, щойно за ним набиралось N чужих.
    /// </remarks>
    /// <param name="registryCode">Registry code in <c>NewJson.registryCodes</c> (exact element match, not a substring).</param>
    /// <param name="limit">How many latest records to return.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<StructureChangeView>> ReadRegistrySetSwitchesAsync(
        string registryCode, int limit, CancellationToken ct);

    /// <summary>
    /// General journal of structural changes in a time window (<c>BE-16</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ A separate method, not an extension of <see cref="ReadStructureChangesAsync"/>:
    /// that one answers "the history of THIS entity" (last N, no window), this one —
    /// "what was changed in the system over a week" (window + cursor). Merging them
    /// would make the window optional for both.
    /// </remarks>
    /// <param name="filter">Window and narrowing of the journal.</param>
    /// <param name="page">Cursor pagination.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PagedResult<StructureChangeView>> ReadStructureJournalAsync(
        StructureChangeFilter filter, CursorRequest page, CancellationToken ct);

    /// <summary>Кількість записів журналу за тим самим фільтром — для стелі експорту.</summary>
    /// <param name="filter">Вікно й звуження журналу.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int> CountStructureJournalAsync(StructureChangeFilter filter, CancellationToken ct);

    /// <summary>Кількість подій безпеки за тим самим фільтром — для стелі експорту.</summary>
    /// <param name="filter">Вікно й звуження журналу.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int> CountSecurityEventsAsync(SecurityEventFilter filter, CancellationToken ct);

    /// <summary>Кількість подій погодження за тим самим фільтром — для стелі експорту.</summary>
    /// <param name="filter">Вікно й звуження журналу.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int> CountWorkflowEventsAsync(WorkflowEventFilter filter, CancellationToken ct);

    /// <summary>Journal of approval events (<c>wf.ApprovalEvent</c>) in a time window, cursor pagination, order from the filter.</summary>
    /// <param name="filter">Window and narrowing of the journal.</param>
    /// <param name="page">Cursor pagination.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PagedResult<WorkflowEventView>> ReadWorkflowEventsAsync(
        WorkflowEventFilter filter, CursorRequest page, CancellationToken ct);

    /// <summary>Journal of security events (<c>aud.SecurityEvent</c>) in a time window, cursor pagination.</summary>
    /// <param name="filter">Window and narrowing of the journal.</param>
    /// <param name="page">Cursor pagination.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PagedResult<SecurityEventView>> ReadSecurityEventsAsync(
        SecurityEventFilter filter, CursorRequest page, CancellationToken ct);

    /// <summary>
    /// ✎ P-1124-4: різні типи подій безпеки у вікні — для вибору у фільтрі «Event type» (точний збіг коду замість
    /// вільного тексту, якого людина не знає).
    /// </summary>
    /// <param name="from">Початок вікна в UTC, включно.</param>
    /// <param name="to">Кінець вікна в UTC, виключно.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<string>> ReadSecurityEventTypesAsync(DateTime from, DateTime to, CancellationToken ct);

    /// <summary>✎ P-1124-4: різні типи сутностей журналу структурних змін у вікні — для вибору у фільтрі «Entity type».</summary>
    /// <param name="from">Початок вікна в UTC, включно.</param>
    /// <param name="to">Кінець вікна в UTC, виключно.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<string>> ReadStructureEntityTypesAsync(DateTime from, DateTime to, CancellationToken ct);

    /// <summary>
    /// ✎ P-1124-4: усі користувачі (Id + ім'я; логін — лише за збігу імені, AC-7; SID — ніколи) — для фільтра «By user» журналів аудиту за правом
    /// <c>Security.ViewAudit</c>, без <c>Security.ManageUsers</c>.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<AuditAuthorView>> ReadAuditAuthorsAsync(CancellationToken ct);

    /// <summary>
    /// Last change of every named cell — in ONE query for the whole list
    /// (<c>BE-06</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ The window <paramref name="since"/> is a REQUIRED parameter, not an
    /// optional one, and for the same reason as in
    /// <see cref="ReadCellChangesAsync"/>: <c>aud.CellChange</c> is partitioned by
    /// <c>ChangedAt</c>, the index <c>IX_CellChange_Cell</c> is aligned to the same
    /// scheme, so a probe by <c>(DocumentId, TableRowId, ColumnDefId)</c> without a
    /// time bound hits EVERY partition, including archive ones. The cell address
    /// does not narrow the partition — only time does.
    ///
    /// ⚠ Cells are a list, not one: a parallel edit conflict
    /// concerns a batch, and asking the journal cell by cell would mean a hundred
    /// database round trips per one rejection.
    ///
    /// ⚠ A cell that nobody changed within the window is ABSENT from the result.
    /// There is deliberately no empty <see cref="LastCellChange"/> here: "no changes
    /// found" and "nobody changed it at the zero date" are different statements, and the second
    /// would be an invention.
    /// </remarks>
    /// <param name="documentId">Документ — перша колонка <c>IX_CellChange_Cell</c>.</param>
    /// <param name="cells">Адреси комірок у межах документа.</param>
    /// <param name="since">Початок вікна в UTC, включно.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyDictionary<(long TableRowId, int ColumnDefId), LastCellChange>> ReadLastChangesAsync(
        long documentId,
        IReadOnlyCollection<(long TableRowId, int ColumnDefId)> cells,
        DateTime since,
        CancellationToken ct);

    /// <summary>
    /// Комірки документа за період, чия ОСТАННЯ зміна в журналі — правка
    /// поза вікном доступу (<c>ФВ-2.16</c>, <c>D-239</c>), ОДНИМ запитом.
    /// </summary>
    /// <remarks>
    /// ⛔ Needed by the slice (<c>GetTableSliceHandler</c>): the "outside the window" badge
    /// was set only from the <c>PATCH</c> response and disappeared after the page was
    /// reloaded, although the mark has long been in <c>aud.CellChange.IsOutOfWindow</c>.
    ///
    /// ⚠ "Last", not "at least once": a later ordinary change (import, an edit in a
    /// reopened window) means the cell already holds another value, and the badge
    /// about it would lie.
    ///
    /// ⚠ Вікна часу тут немає, на відміну від <see cref="ReadLastChangesAsync"/>:
    /// межа твердження — «остання зміна взагалі», і вікно її обрізало б. Ціну
    /// тримає фільтрований індекс <c>IX_CellChange_OutOfWindow</c>
    /// (<c>11-audit-tables.sql</c>): такі правки рідкісні, тож у кожній партиції
    /// засічка по майже порожньому індексу.
    ///
    /// ⚠ Документ цілком, а не екземпляр таблиці: <c>aud.CellChange</c>
    /// екземпляра не знає. Відсікає чужі таблиці викликач — за рядками зрізу.
    /// </remarks>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Звітний період.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyCollection<(long TableRowId, int ColumnDefId)>> ReadOutOfWindowCellsAsync(
        long documentId, int periodKey, CancellationToken ct);
}
