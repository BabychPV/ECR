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
    bool RowAddedByUser = false);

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
/// ⚠ Лічильника пізніх правок (<c>late</c>) тут немає навмисно — рішення координатора. Фільтрований індекс
/// <c>IX_CellChange_LateEdit</c> (<c>IsLateEdit = 1</c>) у <c>aud.CellChange</c> УЖЕ існує
/// (<c>11-audit-tables.sql</c>); окремий <c>COUNT</c> по <c>IsLateEdit = 1</c> — ~8 мс на 6 млн рядків (вимір AN-55),
/// але підрахунок у розрізі колонки (він же <c>totalCount</c> першої сторінки) дорожчий — ~40 тис. читань.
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
/// ⚠ Чому запис, а не сім позиційних параметрів. Сигнатура
/// <c>(from, to, documentId, rowKey, columnDefId, userId, origin, lateOnly, page, ct)</c>
/// складається з чотирьох підряд «необов'язкових ідентифікаторів», два з яких
/// цілі числа: переставлені місцями <c>columnDefId</c> і <c>changedByUserId</c>
/// компілюються мовчки і дають журнал ЧУЖОЇ комірки. Іменовані поля роблять
/// таку перестановку неможливою.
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
/// <param name="HumanOnly">Лише походження «людина» (<c>CellChangeOrigins.HumanOriginsSql</c>): без перерахунку, інтеграції, міграції.</param>
/// <param name="PeriodKey">
/// AN-98 (N3-07): звітний період змін; <c>null</c> — усі. Це вісь, відмінна від вікна <c>ChangedAt</c> (місяць зміни ≠
/// звітний період), тож без неї історія комірки збирала зміни ВСІХ періодів документа, а клієнт відсіював чужі вже
/// після того, як сервер віддав сторінку.
/// </param>
/// <param name="Sort">Порядок сторінок; типово найновіші першими (раніше загальний журнал ішов від найстаріших).</param>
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
/// <param name="AuthorKey">Ключ автора з адреси екрана (<c>AuditAuthorView.Key</c>, <c>system</c>, <c>anonymous</c>); обробник підставляє з нього <c>ChangedByUserId</c>.</param>
/// <param name="OtherPeriodKeys">
/// ✎ LAND-YEAR L6 (річний журнал аркуша): інші періоди (місяці року), зміни яких беруться разом з
/// <paramref name="PeriodKey"/> — лише ті, де читач бачить УСІ колонки <paramref name="VisibleColumnIds"/> (обробник
/// перевіряє межі кожного місяця; місяць із вужчими межами йде парами <paramref name="OwnerPeriodColumns"/>). Діє лише
/// разом із <paramref name="PeriodKey"/>; <c>null</c> або порожньо — як без нього.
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
    string? AuthorKey = null)
{
    /// <summary>Фільтр адресує РІВНО ОДНУ комірку — документ, рядок і колонку.</summary>
    /// <remarks>
    /// ⚠ Це не зручність, а МЕЖА ДОСТУПУ (D15-16): історію своєї комірки
    /// бачить той, хто бачить документ, а загальний журнал — лише
    /// <c>Security.ViewAudit</c>. Адреса комірки повна тоді й лише тоді, коли
    /// задані всі три складники: без <c>ColumnDefId</c> запит віддав би весь
    /// рядок, без <c>RowKey</c> — усю колонку документа.
    /// </remarks>
    public bool IsSingleCell
        => DocumentId is not null && RowKey is not null && ColumnDefId is not null;

    /// <summary>Фільтр згадує адресу комірки, але без документа — адреси немає.</summary>
    /// <remarks>
    /// <c>RowKey</c> унікальний у межах екземпляра таблиці, а не системи:
    /// «R1» є в кожному документі. Пошук за ним без <c>DocumentId</c> зібрав
    /// би рядки з чужих документів і виглядав би як відповідь.
    /// </remarks>
    public bool IsCellAddressWithoutDocument
        => DocumentId is null && (RowKey is not null || ColumnDefId is not null);

}

/// <summary>Q-17: колонки, зміни яких для періоду перегляду лежать у періоді-власнику (<see cref="CellChangeFilter.OwnerPeriodColumns"/>).</summary>
/// <param name="PeriodKey">Період-власник (ключ <c>aud.CellChange.PeriodKey</c>).</param>
/// <param name="ColumnDefIds">Колонки цього власника.</param>
public sealed record CellChangeOwnerColumns(int PeriodKey, IReadOnlyList<int> ColumnDefIds);

/// <summary>Фільтр загального журналу структурних змін (<c>BE-16</c>).</summary>
/// <remarks>
/// ⛔ Вікно часу — ОБОВ'ЯЗКОВІ поля, з тієї самої причини, що в
/// <see cref="CellChangeFilter"/>: <c>aud.StructureChange</c> лежить на
/// <c>ps_AuditByMonth(ChangedAt)</c> з кластерним ключем <c>(ChangedAt, Id)</c>
/// (<c>11-audit-tables.sql</c>), тож саме вікно відсікає партиції й воно ж є
/// єдиним індексним доступом до таблиці.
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

/// <summary>Остання зміна однієї комірки — хто і коли (<c>BE-06</c>).</summary>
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
/// Походження: <c>UserEdit</c>, <c>Import</c>, <c>ImportOverwrite</c>,
/// <c>Recalculation</c>, <c>Migration</c>. Людина — <c>UserEdit</c>,
/// <c>Import</c>, <c>ImportOverwrite</c>
/// (<see cref="Ecr.Application.Documents.CellChangeOrigins.IsHuman"/>); решта — система.
/// </param>
public sealed record LastCellChange(
    DateTime ChangedAt,
    int ChangedByUserId,
    string? ChangedByDisplayName,
    string Origin);

/// <summary>
/// Читання аудиту. Журнал **тільки читається**: методів зміни тут немає і не
/// буде — журнал, який можна відредагувати, не є доказом.
/// </summary>
public interface IAuditReader
{
    /// <summary>
    /// Історія змін комірок у вікні часу.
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
    /// <param name="filter">Вікно й звуження журналу.</param>
    /// <param name="page">Курсорна пагінація.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<PagedResult<CellChangeView>> ReadCellChangesAsync(
        CellChangeFilter filter, CursorRequest page, CancellationToken ct);

    /// <summary>
    /// Лічильники змін комірок у вікні в розрізі колонки (UI-38, C2/C4).
    /// </summary>
    /// <remarks>
    /// ⚠ Сирі лічильники по ВСІХ колонках вікна: відсів за межами читання (S6) робить виклик над словником
    /// колонок — читач ніколи не отримує суму з прихованих. Один прохід по вікну, без N+1.
    ///
    /// ⚠ НФ-8.9.6: рахується те саме, що віддає <see cref="ReadCellChangesAsync"/> — гарячий журнал плюс
    /// архів (<c>arc.AuditCellChange</c>) у межах вікна; сума сторінки й підсумок не розходяться на межі архіву.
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
    /// <param name="filter">Вікно й звуження журналу (курсор не застосовується).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<CellChangeColumnView>> ReadChangedColumnsAsync(CellChangeFilter filter, CancellationToken ct);

    /// <summary>
    /// Історія структурних змін однієї сутності конфігурації.
    /// </summary>
    /// <remarks>
    /// ⚠ Ключ пошуку — пара «тип + ідентифікатор», і типів передається
    /// <b>кілька</b>: історія довідника складається зі змін самого
    /// <c>cfg.RegistryDef</c> і його правил. Питати їх окремими запитами
    /// означало б зшивати два впорядкованих потоки в застосунку і
    /// перемішувати сторінки.
    ///
    /// ⚠ Вікно тут не обов'язкове, хоч <c>aud.StructureChange</c> і лежить на
    /// <c>ps_AuditByMonth</c>, як <c>aud.CellChange</c>: структурних змін
    /// одиниці на день. Обмежує обсяг <paramref name="limit"/>.
    /// </remarks>
    /// <param name="entityTypes">Типи сутностей; порожній набір — нічого.</param>
    /// <param name="entityId">Ідентифікатор сутності.</param>
    /// <param name="limit">Скільки останніх записів віддати.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<StructureChangeView>> ReadStructureChangesAsync(
        IReadOnlyList<string> entityTypes, int entityId, int limit, CancellationToken ct);

    /// <summary>
    /// Перемикання джерела наборів (<c>SwitchSourceSet</c>, <c>ФВ-13.10</c>), що називають довідник.
    /// </summary>
    /// <remarks>
    /// ⛔ S18: фільтр за кодом — у ЗАПИТІ, до <paramref name="limit"/>. Перемикання пишеться одним
    /// записом на весь набір із <c>EntityId = 0</c>, і «останні N, потім фільтр» губило перемикання
    /// довідника, щойно за ним набиралось N чужих.
    /// </remarks>
    /// <param name="registryCode">Код довідника в <c>NewJson.registryCodes</c> (точний збіг елемента, не підрядок).</param>
    /// <param name="limit">Скільки останніх записів віддати.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<StructureChangeView>> ReadRegistrySetSwitchesAsync(
        string registryCode, int limit, CancellationToken ct);

    /// <summary>
    /// Загальний журнал структурних змін у вікні часу (<c>BE-16</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Окремий метод, а не розширення <see cref="ReadStructureChangesAsync"/>:
    /// той відповідає на «історія ЦІЄЇ сутності» (останні N, без вікна), цей —
    /// на «що змінювали в системі за тиждень» (вікно + курсор). Злити їх
    /// означало б зробити вікно необов'язковим для обох.
    /// </remarks>
    /// <param name="filter">Вікно й звуження журналу.</param>
    /// <param name="page">Курсорна пагінація.</param>
    /// <param name="ct">Токен скасування.</param>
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

    /// <summary>Журнал подій погодження (<c>wf.ApprovalEvent</c>) у вікні часу, курсорна пагінація, порядок з фільтра.</summary>
    /// <param name="filter">Вікно й звуження журналу.</param>
    /// <param name="page">Курсорна пагінація.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<PagedResult<WorkflowEventView>> ReadWorkflowEventsAsync(
        WorkflowEventFilter filter, CursorRequest page, CancellationToken ct);

    /// <summary>Журнал подій безпеки (<c>aud.SecurityEvent</c>) у вікні часу, курсорна пагінація.</summary>
    /// <param name="filter">Вікно й звуження журналу.</param>
    /// <param name="page">Курсорна пагінація.</param>
    /// <param name="ct">Токен скасування.</param>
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
    /// Остання зміна кожної названої комірки — ОДНИМ запитом на весь перелік
    /// (<c>BE-06</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Вікно <paramref name="since"/> — ОБОВ'ЯЗКОВИЙ параметр, а не
    /// необов'язковий, і з тієї самої причини, що в
    /// <see cref="ReadCellChangesAsync"/>: <c>aud.CellChange</c> партиційована за
    /// <c>ChangedAt</c>, індекс <c>IX_CellChange_Cell</c> вирівняний по тій самій
    /// схемі, тож засічка за <c>(DocumentId, TableRowId, ColumnDefId)</c> без
    /// межі часу пробиває КОЖНУ партицію, включно з архівними. Адреса комірки
    /// партицію не звужує — її звужує лише час.
    ///
    /// ⚠ Комірок — перелік, а не одна: конфлікт паралельного редагування
    /// стосується батчу, і питати журнал по одній комірці означало б сотню
    /// походів у базу на одну відмову.
    ///
    /// ⚠ Комірка, яку в межах вікна ніхто не міняв, у результаті ВІДСУТНЯ.
    /// Порожнього <see cref="LastCellChange"/> тут немає навмисно: «змін не
    /// знайдено» і «змінив ніхто о нульовій даті» — різні твердження, і друге
    /// було б вигадкою.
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
    /// ⛔ Потрібне зрізу (<c>GetTableSliceHandler</c>): значок «поза вікном»
    /// ставився лише з відповіді <c>PATCH</c> і зникав після перезавантаження
    /// сторінки, хоча позначка давно лежить у <c>aud.CellChange.IsOutOfWindow</c>.
    ///
    /// ⚠ «Остання», а не «хоч раз»: пізніша звичайна зміна (імпорт, правка в
    /// перевідкритому вікні) означає, що в комірці вже інше значення, і значок
    /// про нього збрехав би.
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
