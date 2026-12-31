using Ecr.Application.Common;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>Документ у переліку.</summary>
/// <remarks>
/// ⛔ There is no status here (<c>D-93</c>). The aggregate state is computed by a query to
/// <c>wf.ApprovalState</c> and returned as a separate field
/// <paramref name="SheetStates"/>: a scalar status would be a second source
/// of truth and sooner or later would show <c>Approved</c> on a document, half of
/// whose sheets are still in <c>Draft</c>.
/// </remarks>
/// <param name="Id">Ідентифікатор.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="BusinessKey">Бізнес-ключ, унікальний у межах проєкту.</param>
/// <param name="CreatedAt">Момент створення.</param>
/// <param name="SheetCount">Скільки аркушів у складі.</param>
/// <param name="SheetStates">Стан робочого процесу: аркуш → статус.</param>
/// <param name="NameL10n">
/// Людське ім'я документа мовами каталогу; <c>null</c> — не задано
/// (директива "людське ім'я документа"). Показується ПОРУЧ із
/// <paramref name="BusinessKey"/>, не замість нього.
/// </param>
/// <param name="ModifiedAt">Остання зміна (UTC); <c>null</c> — шлях читання її не несе.</param>
/// <param name="ModifiedByDisplayName">Хто змінив; <c>null</c> — користувача вже немає.</param>
/// <param name="ErrorCount">
/// Issues of the document that block submission, for the month or — when only a year is asked for — for all months of the year
/// together. With <c>warningCount</c> it is what the Issues panel shows as «Whole document»: findings of the latest saved
/// check of each month and the current calculation problems.
/// ⛔ <c>null</c> — nothing was checked in these months (or neither month nor year is given), or the reader does not see the whole
/// document. This is NOT zero (<c>A7-28</c>).
/// </param>
/// <param name="WarningCount">The other issues of the same months; <c>null</c> — by the same rule.</param>
/// <param name="HasLateEdits">
/// Чи є в журналі правки з позначкою <c>IsLateEdit</c> (<c>D-70</c>) — за період,
/// якщо його задано, інакше за будь-який (<c>BE-09b</c>).
/// </param>
/// <param name="Sheets">
/// Аркуші складу з назвою і станом — ті самі рядки, що в
/// <paramref name="SheetStates"/>, але В ПОРЯДКУ аркушів (<c>SheetDef.Ordinal</c>)
/// і з людською назвою. Потрібне переліку: без назви в колонці «State» стояв
/// внутрішній код аркуша (<c>S99819007</c>). ⚠ Адитивне поле: словник
/// <paramref name="SheetStates"/> лишається як був. <c>null</c> — шлях читання
/// його не несе (сховище заповнює завжди; як і стан — порожньо без періоду).
/// </param>
/// <param name="IncludedSheetCodes">
/// Codes of the composition sheets (and without a period when <paramref name="Sheets"/> is empty). Only for the
/// handler that cuts off from the reader the sheets outside their bounds (<c>DocumentSheetVisibility</c>);
/// does NOT get into the response (<c>JsonIgnore</c>) — it is not part of the contract.
/// </param>
/// <param name="OwnerDisplayName">
/// Автор документа (<c>CreatedBy</c>): відображуване ім'я, не логін (<c>D-86</c>); <c>null</c> — автора
/// вже немає. ⛔ Для читача, чий доступ звужено нижче проєкту, — <c>null</c> (<c>DocumentSheetVisibility.For</c>):
/// ім'я людини — окреме розкриття, його не віддаємо там, де документ показано частково.
/// </param>
/// <param name="ApproverDisplayName">
/// К6: «хто затвердив» — відображуване ім'я (<c>D-86</c>) того, хто останнім затвердив аркуш документа
/// (остання подія <c>Approve</c>/<c>ApproveStep</c> журналу, інакше <c>ApprovalState.ApprovedByUserId</c>);
/// <c>null</c> — затвердження ще не було. Це те саме розкриття, що й <c>GET /workflow/history</c>; складу
/// ролі кроку («хто може») не розкриває. ⛔ Для звуженого читача — <c>null</c> (<c>DocumentSheetVisibility.For</c>), як і автор.
/// </param>
/// <param name="ResultsStale">
/// Чи застаріли результати методологій документа за період: після початку актуального прогону хтось правив
/// вхідну комірку (або довідник, який читає методологія). ВИВОДИТЬСЯ запитом, не зберігається. Документ без
/// результатів — <c>false</c>. ⛔ <c>null</c> — період не задано, або читач має обмеження нижче проєкту
/// (<c>DocumentSheetVisibility.For</c>): «застаріло за видимими входами» не доводить, що застарів видимий вихід.
/// ✎ D-446: другий випадок називає <paramref name="ResultsStaleUndetermined"/>.
/// </param>
/// <param name="ResultsStaleSince">Відколи застаріло (перша правка входу після прогону, UTC); <c>null</c> — не застаріло чи невідомо.</param>
/// <param name="TemplateVersion">
/// RC15: версія шаблону проєкту документа (<c>TemplateVersion.Version</c>, рядок). Адитивне поле; метадані шаблону не секрет,
/// тож звуження читача його не знімає. ~~Заповнює лише шлях картки (<c>FindAsync</c>); перелік віддає <c>null</c>.~~
/// ✎ RPT-STABLE: заповнюють і картка, і перелік (колонка «Версія» переліку документів) — це ТИПОВА версія документа;
/// періоди, що відрізняються, називає <paramref name="TemplateVersionByPeriod"/>.
/// </param>
/// <param name="TemplateVersionByPeriod">
/// ✎ RPT-STABLE (Part A, контракт під Part B «міграція з обраного місяця»): РІДКА карта «ключ періоду → версія шаблону»
/// лише для періодів, версія яких ВІДРІЗНЯЄТЬСЯ від <paramref name="TemplateVersion"/> (ключ — рядок <c>YYYYMM</c>, значення —
/// <c>TemplateVersion.Version</c>). <c>null</c> = усі періоди документа на <paramref name="TemplateVersion"/> (так є зараз:
/// версія живе лише в проєкті); непорожня карта = документ «змішаний». Версія періоду = карта[період] ?? <paramref name="TemplateVersion"/>.
/// Адитивне; метадані шаблону не секрет — звуження читача не знімає.
/// </param>
/// <param name="OwnerUserId">
/// EA-C: ідентифікатор автора документа (<c>CreatedByUserId</c>) — поруч з <paramref name="OwnerDisplayName"/> тим самим розкриттям,
/// тож для звуженого читача — <c>null</c> (<c>DocumentSheetVisibility.For</c>). ~~Заповнює лише шлях картки (<c>FindAsync</c>).~~
/// ✎ D-450: заповнюють і картка, і перелік — клієнт за ним підписує обраного власника у фільтрі «Власник».
/// </param>
/// <param name="CanManageEditAccess">
/// EA-C: чи може поточний користувач керувати передачами місяця — рішення СЕРВЕРА (автор ∨ <c>Manage</c> проєкту,
/// та сама функція, що в обробниках <c>edit-assignments</c>). Клієнт показує пункт меню лише за ним. Лише картка.
/// </param>
/// <param name="ProjectIsReadOnly">Project is being archived/archived; not part of the contract (<c>JsonIgnore</c>), needed for <paramref name="CanManageEditAccess"/>.</param>
/// <param name="PeriodKind">
/// AN-63: періодичність проєкту документа — ім'я <c>Project.PeriodKind</c>: Monthly/Quarterly/Yearly/Custom (рядок, а не enum:
/// nullable-enum у схемі додає <c>null</c> у спільний <c>PeriodKind</c> і ламає типи клієнта) — адитивне поле;
/// метадані проєкту не секрет, звуження читача його не знімає. Документ власної періодичності не має; <c>periodKey</c> не віддається
/// (це вісь запиту). Заповнюють і картка, і перелік; <c>null</c> лише коли проєкт не знайдено.
/// </param>
/// <param name="ResultsStaleUndetermined">
/// ✎ D-446: ЧОМУ <paramref name="ResultsStale"/> = <c>null</c>, коли застарілість за період порахована, але читачеві не
/// віддається (<see cref="ResultsStaleUndeterminedReason"/>) — клієнт пояснює це, а не мовчить. <c>null</c> — застарілість
/// відома, або періоду немає (тоді <c>null</c> і <paramref name="ResultsStale"/>; цей випадок клієнт пояснює сам).
/// Ставить <c>DocumentSheetVisibility.For</c> — однаково для рядка переліку й картки, за тієї самої умови, що знімає
/// <paramref name="ResultsStale"/>. Сама причина нічого не розкриває понад це: вона залежить лише від меж читача, а не
/// від того, чи результати справді застаріли.
/// </param>
/// <param name="StepApproverNames">
/// AN-59 (варіант C, D-466): відображувані імена (<c>D-86</c>) тих, хто МОЖЕ діяти на ПОТОЧНОМУ кроці погодження
/// кожного поданого (<c>Submitted</c>) аркуша документа за запитаний період, копії аркушів включно: об'єднання,
/// без повторів, за іменем (інваріантна культура), не більше 20. Лише імена: ні id, ні логінів, ні пошти.
/// <c>null</c> — немає поданих аркушів, період не задано, або читач звужений нижче проєкту
/// (<c>DocumentSheetVisibility.For</c>, як <paramref name="OwnerDisplayName"/>). Рахується ЛИШЕ для картки одного
/// документа (<c>GET /documents/{id}</c>), перелік поле не несе. Склад — те саме рішення, що й затвердження кроку
/// (<c>CanApproveAsync</c>), а не друга копія правил.
/// </param>
/// <param name="StepApproverNamesTruncated">
/// <c>true</c> — список обрізано (понад 20 імен або понад 100 кандидатів): справжніх погоджувачів може бути більше.
/// </param>
/// <param name="PeriodStates">
/// ✎ 2026-11-07 Period clarity (п. e2): стан погодження документа за КОЖЕН період проєкту в запитаному році
/// (`GET /documents?year=`), за зростанням ключа; `null` — рік не запитано. Визначення — те саме, що у фільтра`state`:
/// `Rejected` / `Draft` / `PartlySubmitted` / `Submitted` / `Approved` за аркушами складу, ВИДИМИМИ читачеві (S18).
/// Рахується ОДНИМ запитом на сторінку (`DocumentStore.PeriodStatesBatchAsync`).
/// </param>
/// <param name="ReopenedPeriods">
/// ✎ 10.11: діючі винятки «закритий місяць відкрито для цього документа» (<see cref="DocumentReopenedPeriod"/>), за
/// зростанням місяця. Як і <paramref name="PeriodStates"/>, — лише з роком (`GET /documents?year=`): тоді масив (порожній,
/// якщо немає), ОДНИМ запитом на сторінку і лише для документів сторінки, тобто вже відібраних межею видимості переліку;
/// без року і в картці (<c>GET /documents/{id}</c>) — <c>null</c> (виняток місяця картка читає окремо).
/// </param>
/// <param name="TemplateLayout">
/// D-474: розкладка типової версії шаблону проєкту (<c>PerMonthCopies</c> | <c>YearWithMonthColumns</c>) — рядком, як
/// <paramref name="PeriodKind"/> (nullable-enum ламає типи клієнта). <c>null</c> — проєкту або версії немає. За
/// <c>YearWithMonthColumns</c> клієнт не показує вибір місяця: документ має одне подання на рік.
/// </param>
/// <param name="WorkflowMode">
/// ✎ B75: режим погодження версії шаблону документа (<c>SubmitApprove</c> | <c>None</c>) — рядком, як
/// <paramref name="TemplateLayout"/>. За <c>None</c> клієнт не показує подання, затвердження й відкликання, а стан
/// документа — «без погодження». ✎ B147: з періодом — режим версії документа ЗА ЦЕЙ ПЕРІОД (власний шаблон документа
/// першим), і заповнюють його і картка, і перелік (<c>GET /documents?periodKey=</c>); аркуші такого документа віддаються
/// <c>Draft</c> — старі стани після переносу версії не діють. Без періоду: картка — режим типової версії проєкту,
/// перелік — <c>null</c> (за рік режим несе кожна клітинка <paramref name="PeriodStates"/>: <c>NoApproval</c>).
/// </param>
/// <param name="CanLockRows">
/// ✎ B143 (D-538): чи може поточний користувач блокувати рядки документа за запитаний період — рішення СЕРВЕРА, те саме, що
/// приймає <c>POST /documents/{id}/row-locks</c> (<c>RowLockRules.LockDenial</c>: носій права <c>Document.RowLock</c>
/// або власник документа з рівнем Write на таблицю; архів, архівація й закритий період — ні). <c>true</c> — є хоч одна
/// таблиця, рядки якої він може блокувати; клієнт показує «Заблокувати рядки…» лише за ним (власника документа клієнт
/// не знає). Лише картка (<c>GET /documents/{id}?periodKey=</c>); <c>null</c> — період не задано або це рядок переліку.
/// </param>
/// <param name="ProjectStatus">
/// ✎ PSS-19a: стан проєкту документа (<c>Draft</c> | <c>Active</c> | <c>Archived</c>) — рядком, як <paramref name="PeriodKind"/>.
/// Сторінка документа читала заради нього ВЕСЬ перелік проєктів (до 20 сторінок по 500, послідовно), щоб замкнути дії в
/// архівованому проєкті. Метадані проєкту не секрет — звуження читача не знімає. Лише картка (<c>GET /documents/{id}</c>);
/// перелік — <c>null</c>; <c>null</c> і тоді, коли проєкту не знайдено.
/// </param>
/// <param name="SourceChangedPeriods">
/// ✎ F5-R (D-570): ЗАТВЕРДЖЕНІ періоди документа (<c>yyyyMM</c>, за зростанням), чий документ-джерело (склад HSE400, зв'язка
/// будь-якого стану) змінився після затвердження — затверджений місяць каскад не переписує (D-493/D-510), тож числа можуть
/// бути застарілими: переглянути, повернути в роботу чи перерахувати «з затвердженими» (B80 N5). Лише перелік: з періодом
/// — цей період, з роком — затверджені місяці смуги. <c>null</c> — таких немає (чи шлях читання поле не несе); документа-
/// джерела не розкриває.
/// </param>
/// <param name="TemplateCode">
/// ✎ B74 P3 (D-576): код шаблону документа (<c>Document.TemplateId</c>) — колонка «Template» переліку й картка; у
/// проєкті «рік · об'єкт» документи різних шаблонів. <c>null</c> — документ без шаблону (до ремонту 99-epilogue).
/// Метадані шаблону не секрет — звуження читача не знімає.
/// </param>
/// <param name="DocumentAccessMode">
/// ✎ P-1129-ACCESS (порція 4): режим доступу проєкту документа (<c>Legacy</c> | <c>OwnerScoped</c>) — рядком, як
/// <paramref name="PeriodKind"/>. Лише картка (<c>GET /documents/{id}</c>); перелік — <c>null</c>.
/// </param>
/// <param name="MyAccess">
/// ✎ P-1129-ACCESS: за що читач бачить документ — <c>Owner</c>, <c>ViewAll</c>, <c>Participant</c> (передачі), <c>StandIn</c> (у дні заміни власника) або <c>Role</c>
/// (Legacy). Клієнт бере з нього: роль у чужому документі режиму власника прав не дає. Лише картка.
/// </param>
/// <param name="CanReviewEditAccess">
/// ✎ P-1129-ACCESS: погоджувати й повертати надіслане за передачами — рішення СЕРВЕРА (власник або суперкористувач; та
/// сама функція, що в <c>validate</c>/<c>return</c>). Лише картка.
/// </param>
/// <param name="CanApproveSheets">
/// ✎ P-1129-ACCESS: режим власника — чи затверджує й повертає аркуші цей читач (власник або суперкористувач погодження);
/// Legacy — <c>null</c>: рішення за маршрутом і рівнем, як доти. Лише картка.
/// </param>
/// <param name="CanDelete">
/// ✎ P-1129-ACCESS: чи показувати «Видалити» — рішення СЕРВЕРА за правом (власник з <c>Document.Create</c> чи носій
/// <c>Document.Delete</c>); стан документа перевіряє сама дія. Лише картка.
/// </param>
/// <param name="AdministersAll">
/// ✎ P-1130-ADMIN-ALL (AC-44, AC-45): читач — адміністратор документів, якого тут не обмежують ні власник, ні закритий період,
/// ні заборона; клієнт показує йому всі дії. Симуляція — <c>false</c>. Лише картка.
/// </param>
/// <param name="ActsAsDeputy">
/// ✎ P-1201-DEPUTY: читач — заступник власника в цьому проєкті (режим власника): заповнює й подає аркуші замість власника.
/// Рішення СЕРВЕРА; симуляція, архівний проєкт і Legacy — <c>false</c>. Лише картка.
/// </param>
/// <param name="CanReopenSheets">
/// ✎ P-1201-DEPUTY: режим власника — чи повертає цей читач подані й затверджені аркуші в роботу (власник або погоджувач із
/// <c>Document.Reopen</c> у ЦЬОМУ проєкті: право з ролі з областю <c>/me</c> не показує); Legacy — <c>null</c>. Лише картка.
/// </param>
public sealed record DocumentSummary(
    long Id,
    int ProjectId,
    string BusinessKey,
    DateTime CreatedAt,
    int SheetCount,
    IReadOnlyDictionary<string, string> SheetStates,
    LocalizedText? NameL10n = null,
    DateTime? ModifiedAt = null,
    string? ModifiedByDisplayName = null,
    int? ErrorCount = null,
    int? WarningCount = null,
    bool HasLateEdits = false,
    IReadOnlyList<DocumentSheetState>? Sheets = null,
    [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<string>? IncludedSheetCodes = null,
    string? OwnerDisplayName = null,
    string? ApproverDisplayName = null,
    bool? ResultsStale = null,
    DateTime? ResultsStaleSince = null,
    string? TemplateVersion = null,
    int? OwnerUserId = null,
    bool? CanManageEditAccess = null,
    [property: System.Text.Json.Serialization.JsonIgnore] bool ProjectIsReadOnly = false,
    string? PeriodKind = null,
    ResultsStaleUndeterminedReason? ResultsStaleUndetermined = null,
    IReadOnlyDictionary<string, string>? TemplateVersionByPeriod = null,
    IReadOnlyList<string>? StepApproverNames = null,
    bool StepApproverNamesTruncated = false,
    IReadOnlyList<DocumentPeriodState>? PeriodStates = null,
    IReadOnlyList<DocumentReopenedPeriod>? ReopenedPeriods = null,
    string? TemplateLayout = null,
    string? WorkflowMode = null,
    bool? CanLockRows = null,
    string? ProjectStatus = null,
    IReadOnlyList<int>? SourceChangedPeriods = null,
    string? TemplateCode = null,
    string? DocumentAccessMode = null,
    string? MyAccess = null,
    bool? CanReviewEditAccess = null,
    bool? CanApproveSheets = null,
    bool? CanDelete = null,
    bool? AdministersAll = null,
    bool? ActsAsDeputy = null,
    bool? CanReopenSheets = null)
{
    /// <summary>Шаблон документа — лише для зрізу меж читача (<see cref="DocumentSlice"/>); у відповіді — <c>TemplateCode</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? TemplateId { get; init; }

    /// <summary>
    /// The number <c>errorCount + warningCount</c> is «at least»: the source document or the results changed after the last check, or the
    /// source changed after an approval; the document's Issues panel shows all of it. <c>null</c> — no number. Only the list.
    /// </summary>
    public bool? IssuesAtLeast { get; init; }

    /// <summary>The reader works in this document in place of its owner today; <c>null</c> - no. Only the card.</summary>
    public DocumentInPlaceOf? InPlaceOf { get; init; }
}

/// <summary>In whose place the reader works in the document.</summary>
/// <param name="StandInId">The entry.</param>
/// <param name="OwnerDisplayName">Name of the owner.</param>
/// <param name="LastDay">Last day, included, in the time zone of the project.</param>
/// <param name="MayApprove">The reader may approve as well.</param>
public sealed record DocumentInPlaceOf(int StandInId, string OwnerDisplayName, DateOnly LastDay, bool MayApprove);

/// <summary>
/// ✎ 10.11 (слово людини через координатора): закритий місяць, відкритий для ЦЬОГО документа
/// (<c>doc.DocumentPeriodReopen</c>), який діє зараз — не закритий і строк не минув. Перелік несе їх у
/// <c>reopenedPeriods</c> рядка (смуга року показує «Reopened for this document» замість «Locked»).
/// </summary>
/// <param name="PeriodKey">Місяць; `Рік*100 + Номер`.</param>
/// <param name="OpenUntil">До якого моменту (UTC) відкрито; клієнт показує його в поясі майданчика.</param>
public sealed record DocumentReopenedPeriod(int PeriodKey, DateTime OpenUntil);

/// <summary>Стан погодження документа за один період (смуга року, ✎ 2026-11-07 Period clarity).</summary>
/// <param name="PeriodKey">Період; `Рік*100 + Номер`.</param>
/// <param name="State">
/// `Rejected` / `Draft` / `PartlySubmitted` / `Submitted` / `Approved`; ✎ B147 — `NoApproval`: версія шаблону документа
/// за цей період без подання й затвердження (стани аркушів за нього не враховуються).
/// </param>
public sealed record DocumentPeriodState(int PeriodKey, string State);

/// <summary>
/// ✎ D-446: чому застарілість результатів документа читачеві не визначається
/// (<see cref="DocumentSummary.ResultsStaleUndetermined"/>).
/// </summary>
public enum ResultsStaleUndeterminedReason
{
    /// <summary>
    /// Частина документа читачеві закрита (аркуш, таблиця чи колонка): документ-надання учасника (D-443) зі схованими
    /// частинами або читач зі звуженням ролі в проєкті. Застарілість рахується по ВСІХ входах документа, а
    /// «застаріло за видимими входами» не доводить, що застарів видимий вихід (<c>DocumentSheetVisibility.For</c>).
    /// </summary>
    PartiallyHidden = 0,
}

/// <summary>Аркуш складу документа в переліку: код, назва, стан за період.</summary>
/// <param name="Code">Код аркуша (<c>SheetDef.Code</c>); він же ключ у <c>DocumentSummary.SheetStates</c>.</param>
/// <param name="NameL10n">Назва аркуша мовами каталогу.</param>
/// <param name="State">Стан робочого процесу; аркуш без рядка стану — <c>Draft</c>.</param>
/// <param name="RecalculatedAfterSubmission">
/// ✎ UAT-recalc-ux (07.11, слово людини: «тільки погоджені не мають перераховуватися»): аркуш у стані
/// <c>Submitted</c>, який перерахунок змінив ПІСЛЯ останнього подання — погоджувач має знати, що числа зрушили.
/// Виводиться з журналу (<c>aud.StructureChange</c>, <c>SheetRecalc/RecalculatedAfterSubmission</c> пізніше за
/// <c>SubmittedAt</c>), без окремого стовпця; зникає з повторним поданням або затвердженням. Лише картка документа
/// (<c>GET /documents/{id}</c>); у переліку — <c>false</c>.
/// </param>
/// <param name="RecalculatedAfterInputClosed">
/// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §6 п. 4): аркуш НЕ поданий і НЕ затверджений, чиї числа
/// перерахунок змінив у місяці, закритому для вводу (вікно проєкту ще відкрите) — слід того, що числа закритого місяця
/// зрушили. З журналу (<c>aud.StructureChange</c>, <c>SheetRecalc/RecalculatedAfterInputClosed</c>), без окремого
/// стовпця; зникає з поданням аркуша. Лише картка документа (<c>GET /documents/{id}</c>); у переліку — <c>false</c>.
/// </param>
public sealed record DocumentSheetState(
    string Code, LocalizedText NameL10n, string State, bool RecalculatedAfterSubmission = false,
    bool RecalculatedAfterInputClosed = false)
{
    /// <summary>
    /// The months of the year of the card that were closed for input when a recalculation changed this sheet in them, with what changed; empty in
    /// the list of documents. <c>recalculatedAfterInputClosed</c> says it of the month of the card only.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<InputClosedMark>? InputClosedMarks { get; init; }
}

/// <summary>"Recalculated after input closed": the month, and what happened in it.</summary>
/// <param name="PeriodKey">Month closed for input.</param>
/// <param name="Kind">
/// <c>month</c>: a number of the month itself changed, or it may have; <c>yearTotal</c>: only figures of the year kept in it; <c>null</c>: an older entry, not known.
/// </param>
/// <param name="CausePeriodKey">For <c>yearTotal</c>: the one other month whose change moved them; <c>null</c>: not one, or not known.</param>
public sealed record InputClosedMark(int PeriodKey, string? Kind, int? CausePeriodKey)
{
    /// <summary>A number of the closed month itself changed.</summary>
    public const string MonthKind = "month";

    /// <summary>Only figures of the year that are kept in the month changed: its total, for example.</summary>
    public const string YearTotalKind = "yearTotal";
}

/// <summary>Document list filters (<c>BE-09b</c>); <c>default</c> — no filters.</summary>
/// <param name="State">
/// Зведений стан документа за період; <c>null</c> — будь-який. ✎ UAT-recalc-ux: <c>Draft</c> — жоден видимий аркуш
/// не поданий/затверджений (частково подані — <paramref name="PartlySubmitted"/>).
/// </param>
/// <param name="PartlySubmitted">
/// ✎ UAT-recalc-ux: лише частково подані документи (є поданий/затверджений і є неподаний видимий аркуш, жодного
/// відхиленого); разом із <paramref name="State"/> не задається.
/// </param>
/// <param name="Year">
/// ✎ 2026-11-07 Period clarity: year of the state strip (<see cref="DocumentSummary.PeriodStates"/>). Without a period the state filter
/// (<paramref name="State"/>/<paramref name="PartlySubmitted"/>) is computed over the YEAR: the same five-state rule over all
/// cells "visible sheet × started period of the year" (the period state is not <c>Scheduled</c>).
/// </param>
/// <param name="MineUserId">
/// Only documents where this user is the author (<c>CreatedByUserId</c>) or submitted
/// at least one sheet (<c>ApprovalState.SubmittedByUserId</c>); <c>null</c> — all.
/// </param>
/// <param name="HasLateEdits">
/// Лише документи з (<c>true</c>) або без (<c>false</c>) позначки <see cref="DocumentSummary.HasLateEdits"/>
/// за той самий період; <c>null</c> — без фільтра. Той самий предикат
/// (<c>aud.CellChange.IsLateEdit = 1</c>, <c>D-70</c>), що обчислює позначку в
/// рядку (<c>BE-09b</c>) — не друге визначення «пізньої правки».
/// ✎ D-446: документи-надання учасника фільтр не виключає — рахує їх у власних межах учасника
/// (<see cref="DocumentParticipationFilter.HiddenSheets"/> та ін.).
/// </param>
/// <param name="HiddenSheetDefIds">
/// Аркуші, яких читач не бачить, ПАРАМИ «проєкт, аркуш»: зведений стан для <paramref name="State"/> рахується
/// лише по решті (інакше фільтр за станом знаходить документ за станом схованого аркуша —
/// оракул). <c>null</c> — читач без обмежень.
/// ⛔ N1-01: версія шаблону спільна для кількох проєктів, а межі читача — по проєкту (<c>Deny Sheet</c> може
/// стояти лише в A). Плаский перелік Id прибирав би аркуш і з документів B; пара діє лише на документи свого
/// проєкту.
/// </param>
/// <param name="HiddenTableDefIds">
/// Таблиці, яких читач не бачить (пари «проєкт, таблиця», як і для аркушів): пізня правка їхніх колонок не дає позначку
/// <see cref="DocumentSummary.HasLateEdits"/> і не потрапляє у фільтр <paramref name="HasLateEdits"/>
/// (інакше позначка розкриває активність схованого аркуша, R-7). <c>null</c> — немає.
/// </param>
/// <param name="HiddenColumnDefIds">Columns the reader does not see ("project, column" pairs): the same as for tables.</param>
/// <param name="Query">
/// Пошук (UI-18): підрядок у коді (<c>BusinessKey</c>) або назві документа, без
/// урахування регістру; <c>null</c> — без пошуку. Шукає ЛИШЕ по полях самого
/// документа — не по аркушах і таблицях, тож не розкриває прихованого. Метасимволи
/// <c>LIKE</c> екранує сховище; довжину й порожнечу нормалізує обробник.
/// </param>
/// <param name="ResultsStale">
/// Лише документи зі (<c>true</c>) застарілими або без (<c>false</c>) <see cref="DocumentSummary.ResultsStale"/>
/// за період; <c>null</c> — без фільтра. Той самий предикат, що дає позначку в рядку. Потребує періоду або (✎ g4)
/// року <paramref name="Year"/> — тоді застарілий хоч в одному періоді року; без обох сховище фільтр ігнорує, а
/// обробник відмовляє 422. Документи зрізів <paramref name="NarrowedSlices"/>
/// виключаються в обох напрямках (не оракул); ✎ D-446 — так само документи-надання з
/// <see cref="DocumentParticipationFilter.NarrowedDocumentIds"/> (видимі учасникові цілком — у фільтрі як звичайно).
/// </param>
/// <param name="StaleByUserId">Лише застарілі через правки цього користувача (<c>ChangedByUserId</c>); діє разом із <paramref name="ResultsStale"/>.</param>
/// <param name="NarrowedSlices">Зрізи «проєкт × шаблон», де читач не бачить хоч щось (аркуш, таблицю, колонку): їхні документи поза фільтром <paramref name="ResultsStale"/>.</param>
/// <param name="Participation">
/// D-443: documents opened by a participant's grant — IN ADDITION to projects with a grant; <c>null</c> — projects only.
/// </param>
/// <param name="OwnerUserId">
/// ✎ D-450: лише документи цього власника (<c>CreatedByUserId</c>); <c>null</c> — будь-якого. ⛔ Документи, де читачеві
/// закрито хоч щось (ті самі межі, з яких <c>DocumentSheetVisibility.For</c> знімає <see cref="DocumentSummary.OwnerDisplayName"/>),
/// у фільтр не потрапляють: ім'я власника там не віддається, і фільтр за ним був би оракулом «чий це документ».
/// З <paramref name="MineUserId"/> не поєднується (обробник відмовляє 422).
/// </param>
/// <param name="TemplateVersions">
/// ✎ Версія шаблону у списку: лише документи, версія шаблону яких (за період, як у колонці «Version» — типова або з
/// <see cref="DocumentSummary.TemplateVersionByPeriod"/>) дорівнює одній з перелічених (точний збіг); <c>null</c> — без
/// фільтра. Діє ЗАПИТОМ до <c>Take</c>, поруч з межею видимості, а не постфільтром: видимість документів не змінює.
/// </param>
/// <param name="VersionSort">✎ Сортування за версією шаблону (за період); <c>null</c> — за <c>Id</c>. Другий ключ — завжди <c>Id</c>.</param>
/// <param name="ReaderUserId">
/// ✎ 10.11 (P2, live): хто читає. Власні документи читача (<c>CreatedByUserId</c> = він) проходять у фільтр
/// <paramref name="OwnerUserId"/> і вибір власників і за звуженого доступу: власне ім'я йому віддається
/// (<c>DocumentSheetVisibility.For</c>), тож оракулом це не є. <c>null</c> — винятку немає.
/// </param>
/// <param name="HasReopenedMonths">
/// ✎ 10.11: лише документи з (<c>true</c>) або без (<c>false</c>) діючого винятку «місяць відкрито для документа»
/// (<see cref="DocumentSummary.ReopenedPeriods"/>) — за період, за рік <paramref name="Year"/> без періоду, без обох — за
/// будь-який місяць (як <paramref name="HasLateEdits"/>). <c>null</c> — без фільтра. Діє ЗАПИТОМ до <c>Take</c>, поруч із
/// межею видимості (підзапит <c>IN</c>), а не постфільтром.
/// </param>
/// <param name="AsOfUtc">Момент, на який виняток «діє» (для тестів строку); <c>null</c> — годинник сховища.</param>
/// <param name="TemplateCode">
/// ✎ B109: лише документи, чия версія шаблону — шаблону з цим кодом (<c>cfg.Template.Code</c>, точний збіг за колацією
/// бази). Версія — ЧИННА в періоді: за період, без нього за рік (<paramref name="Year"/>, остання версія шкали з
/// <c>fromPeriodKey</c> ≤ кінця року), без обох — поточна; шкала — шаблону документа (<c>fn_TemplateVersionOf</c>), документ
/// без шаблону — основного шаблону проєкту (<c>fn_VersionOf</c>, D-502). Невідомий код — порожній перелік, не помилка.
/// Діє ЗАПИТОМ до <c>Take</c>, поруч із межею видимості (підзапит у тому самому запиті сторінки, без додаткових звернень).
/// <c>null</c> — без фільтра.
/// </param>
/// <param name="NoApproval">
/// ✎ B147 (B75): лише документи «без погодження» — версія шаблону за період без подання й затвердження
/// (<c>WorkflowMode.None</c>; за рік <paramref name="Year"/> без періоду — усі розпочаті періоди року такі). Разом із
/// <paramref name="State"/> і <paramref name="PartlySubmitted"/> не задається. Такий документ у жоден із п'яти станів
/// (<paramref name="State"/>, <paramref name="PartlySubmitted"/>) не потрапляє — те саме правило, що в смузі лічильників.
/// </param>
/// <param name="OwnedProjectIds">
/// ✎ P-1129-ACCESS (3a): проєкти режиму власника, де читач бачить лише ВЛАСНІ документи — у межі видимості вони входять
/// парою «проєкт з переліку ∧ <c>CreatedByUserId</c> = <paramref name="ReaderUserId"/>» (без читача — нічого). <c>null</c>
/// чи порожньо — запит рівно попередній (Legacy).
/// </param>
/// <param name="WideHiddenSlices">
/// ✎ P-1201-VERIFY-LIVE: зрізи «проєкт × шаблон», де читачеві схована таблиця чи колонка: у КОЖНОМУ документі такого зрізу ім'я
/// власника не віддається, тож вибір і фільтр власника їх не беруть. <c>null</c> — не пораховано: тоді закрито весь проєкт, у
/// якому є хоч одна пара <paramref name="HiddenTableDefIds"/> чи <paramref name="HiddenColumnDefIds"/>.
/// </param>
/// <param name="RoleScope">✎ P-1201-LIMITS (R3): межа звуженої ролі заступника чи супервізора; <c>null</c> — немає.</param>
public readonly record struct DocumentListFilter(
    DocumentStatus? State, int? MineUserId, bool? HasLateEdits = null,
    IReadOnlyCollection<(int ProjectId, int Id)>? HiddenSheetDefIds = null,
    IReadOnlyCollection<(int ProjectId, int Id)>? HiddenTableDefIds = null,
    IReadOnlyCollection<(int ProjectId, int Id)>? HiddenColumnDefIds = null,
    string? Query = null,
    bool? ResultsStale = null,
    int? StaleByUserId = null,
    IReadOnlyCollection<DocumentSlice>? NarrowedSlices = null,
    DocumentParticipationFilter? Participation = null,
    int? OwnerUserId = null,
    IReadOnlyCollection<string>? TemplateVersions = null,
    DocumentVersionSort? VersionSort = null,
    bool PartlySubmitted = false,
    int? Year = null,
    int? ReaderUserId = null,
    bool? HasReopenedMonths = null,
    DateTime? AsOfUtc = null,
    string? TemplateCode = null,
    bool NoApproval = false,
    IReadOnlyCollection<int>? OwnedProjectIds = null,
    IReadOnlyCollection<DocumentSlice>? WideHiddenSlices = null,
    DocumentRoleScope? RoleScope = null);

/// <summary>
/// ✎ P-1201-LIMITS (R3): проєкти, чужі документи яких читачеві відкриває лише роль заступника чи супервізора, звужена аркушами
/// чи періодами: документ такого проєкту проходить, лише якщо в його складі є аркуш області (або це власний документ читача в
/// проєкті «лише власні»). Одна межа для переліку, зведення й пошуку.
/// </summary>
/// <param name="ProjectIds">Такі проєкти; поза ними межа не діє.</param>
/// <param name="Sheets">Пари «проєкт, код аркуша»; <c>null</c>-код — будь-який аркуш складу. Проєкт без пар — чужі закрито.</param>
/// <param name="OwnedProjectIds">Проєкти, де власні документи читача видно за його власним доступом.</param>
/// <param name="ReaderUserId">Читач.</param>
public sealed record DocumentRoleScope(
    IReadOnlyCollection<int> ProjectIds,
    IReadOnlyCollection<(int ProjectId, string? SheetCode)> Sheets,
    IReadOnlyCollection<int> OwnedProjectIds,
    int ReaderUserId);

/// <summary>
/// Зріз «проєкт × шаблон документа» (B74: у проєкті бувають документи кількох шаблонів) — у ньому структура документів одна,
/// тож межі читача за ролями спільні для всіх документів зрізу й НЕ спільні для проєкту.
/// </summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="TemplateId">Шаблон документа (<c>Document.TemplateId</c>); <c>null</c> — документ без шаблону.</param>
public readonly record struct DocumentSlice(int ProjectId, int? TemplateId);

/// <summary>Напрямок сортування переліку документів за версією шаблону.</summary>
public enum DocumentVersionSort
{
    /// <summary>From the lower version to the higher; documents without a version — at the end.</summary>
    Ascending,

    /// <summary>From the higher to the lower; documents without a version — at the end.</summary>
    Descending,
}

/// <summary>✎ D-450: власник документів для вибору у фільтрі переліку.</summary>
/// <param name="UserId">Користувач (<c>Document.CreatedByUserId</c>).</param>
/// <param name="DisplayName">Відображуване ім'я (<c>D-86</c>), не логін.</param>
/// <param name="DocumentCount">Скільки ВИДИМИХ читачеві документів (тих, де ім'я власника йому віддається) належать цій людині.</param>
public sealed record DocumentOwnerOption(int UserId, string DisplayName, int DocumentCount);

/// <summary>Версія шаблону серед видимих читачеві документів — варіант фільтра «Version».</summary>
/// <param name="Version">Версія (як у колонці переліку).</param>
/// <param name="Count">Скільки видимих читачеві документів мають цю версію.</param>
public sealed record DocumentTemplateVersionOption(string Version, int Count);

/// <summary>"Version" filter options: versions in natural order and the number of documents without a version.</summary>
/// <param name="Items">Versions from lower to higher ("2.9" before "2.10"); at most 200.</param>
/// <param name="WithoutVersionCount">How many visible documents have no version (the "—" row in the column).</param>
public sealed record DocumentTemplateVersionOptions(IReadOnlyList<DocumentTemplateVersionOption> Items, int WithoutVersionCount);

/// <summary>D-443: which of a participant's documents get into the list outside projects with a grant.</summary>
/// <param name="UserId">Participant (handover assignee).</param>
/// <param name="AsOfUtc">Moment of checking the grant's validity period.</param>
/// <param name="DeniedProjectIds">Projects with a role prohibition: none of their documents is opened by any grant.</param>
/// <param name="HiddenSheets">
/// D-444 (AN-131): пари «документ, аркуш», яких учасник у ЦЬОМУ документі-наданні не бачить, — для фільтра
/// <see cref="DocumentListFilter.State"/> (зведений стан лише по видимих аркушах, як у смузі зведення); <c>null</c> —
/// межі не пораховані.
/// ✎ D-446: ті самі пари звужують і предикат пізньої правки (позначка в рядку й фільтр
/// <see cref="DocumentListFilter.HasLateEdits"/>) — як пари проєкту <see cref="DocumentListFilter.HiddenSheetDefIds"/>.
/// </param>
/// <param name="HiddenTables">✎ D-446: пари «документ, таблиця», схованих від учасника в документі-наданні (пізні правки).</param>
/// <param name="HiddenColumns">✎ D-446: пари «документ, колонка», схованих від учасника в документі-наданні (пізні правки).</param>
/// <param name="NarrowedDocumentIds">
/// ✎ D-446: документи-надання, де учасник не бачить хоч щось (аркуш, таблицю чи колонку): застарілість результатів —
/// по ВСЬОМУ документу, тож для нього вона не визначена, і фільтр <see cref="DocumentListFilter.ResultsStale"/>
/// виключає такі документи в обох напрямках (як <see cref="DocumentListFilter.NarrowedSlices"/>). <c>null</c> —
/// фільтра застарілості немає.
/// </param>
/// <param name="DocumentIds">
/// ✎ D-446: документи-надання, для яких обробник ПОРАХУВАВ межі учасника: поза проєктами з грантом перелік бере лише їх
/// (закрито за замовчуванням — надання, що з'явилось посеред запиту, видно з наступним запитом, а не без меж).
/// <c>null</c> — без обмеження.
/// </param>
/// <param name="StandInDocumentIds">Documents the reader works in today in place of their owners; <c>null</c> - none.</param>
public sealed record DocumentParticipationFilter(
    int UserId, DateTime AsOfUtc, IReadOnlyCollection<int> DeniedProjectIds,
    IReadOnlyCollection<(long DocumentId, int SheetDefId)>? HiddenSheets = null,
    IReadOnlyCollection<(long DocumentId, int TableDefId)>? HiddenTables = null,
    IReadOnlyCollection<(long DocumentId, int ColumnDefId)>? HiddenColumns = null,
    IReadOnlyCollection<long>? NarrowedDocumentIds = null,
    IReadOnlyCollection<long>? DocumentIds = null,
    IReadOnlyCollection<long>? StandInDocumentIds = null);

/// <summary>Violation of a document composition rule.</summary>
/// <param name="SheetGroup">Sheet group.</param>
/// <param name="RuleKind">Rule kind: 0 <c>RequiresAll</c>, 1 <c>RequiresOne</c>, 2 <c>Optional</c>.</param>
/// <param name="Detail">What exactly is wrong.</param>
public sealed record CompositionViolation(string SheetGroup, byte RuleKind, string Detail);

/// <summary>
/// Raw document composition rule — without checking a specific selection
/// of sheets (the "live warning about SheetGroupRule violation" directive).
/// </summary>
/// <param name="SheetGroup">Група, якої стосується правило.</param>
/// <param name="RuleKind">
/// Вид правила: <c>0 RequiresAll</c>, <c>1 RequiresOne</c>, <c>2 Excludes</c>.
/// </param>
/// <param name="TargetGroup">Група-ціль; заповнена лише для <c>Excludes</c>.</param>
/// <remarks>
/// ⚠ Returned as a RAW rule, not a ready verdict
/// (<see cref="CompositionViolation"/>): the verdict depends on the selection
/// of sheets, which the client has not yet made at the time the structure is read.
/// The client (<c>CreateDocumentModal.tsx</c>) computes the violations locally on
/// every checkbox change — the server remains the last line of truth
/// via <see cref="IDocumentStore.ValidateCompositionAsync"/>.
/// </remarks>
public sealed record SheetGroupRuleSummary(string SheetGroup, byte RuleKind, string? TargetGroup);

/// <summary>Reading and creating documents.</summary>
public interface IDocumentStore
{
    /// <summary>Adds a document together with its sheet composition.</summary>
    public Task AddAsync(Document document, CancellationToken ct);

    /// <summary>Document by identifier; <c>null</c> — does not exist.</summary>
    public Task<DocumentSummary?> FindAsync(long documentId, PeriodKeyFilter period, CancellationToken ct);

    /// <summary>
    /// The same without the staleness of the results (<see cref="DocumentSummary.ResultsStale"/> is <c>null</c>): for the card, which
    /// takes it from the state of the months.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Period of the sheet states.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<DocumentSummary?> FindWithoutStalenessAsync(long documentId, PeriodKeyFilter period, CancellationToken ct);

    /// <summary>
    /// Чи є в документі пізня правка (<c>D-70</c>) поза тим, чого читач не бачить: колонки схованих
    /// аркушів, таблиць і колонок не враховуються (R-7).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="period">Період позначки.</param>
    /// <param name="hidden">Що схована від читача — аркуші, таблиці, колонки.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<bool> HasVisibleLateEditsAsync(
        long documentId, PeriodKeyFilter period, DocumentListFilter hidden, CancellationToken ct);

    /// <summary>Сторінка документів проєкту.</summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі.</param>
    /// <param name="period">Період для зведеного стану аркушів.</param>
    /// <param name="filter">
    /// State, "mine" and late-edit filters. ⛔ Applied as a QUERY before the page
    /// ceiling: a post-filter would return an incomplete page with a live <c>NextCursor</c>.
    /// The <c>State</c> filter without a period is ignored — the state outside a period is not defined
    /// (<c>D-93</c>); <c>HasLateEdits</c> without a period works for ANY period, like
    /// the mark in the row itself.
    /// </param>
    /// <param name="page">Cursor pagination.</param>
    /// <param name="visibleProjectIds">
    /// Проєкти, на які в користувача є грант читання. <c>null</c> — без
    /// фільтра за грантами (лише для інтеграційних перевірок самого запиту).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Grants are applied by the QUERY, not only by a post-filter in the handler, and this is
    /// not an optimization. The post-filter gave two holes at once (audit 2026-09-16,
    /// §3.3): <c>TotalCount</c> was counted over ALL projects of the system — i.e. a
    /// user with a grant on one project saw the total number of documents
    /// in others' projects — and the page returned fewer than <c>page.Limit</c> visible
    /// items while <c>NextCursor</c> pointed further into the UNfiltered
    /// sequence: "N of TotalCount" is both wrong and dangerous.
    /// </remarks>
    public Task<PagedResult<DocumentSummary>> ListAsync(
        int? projectId,
        PeriodKeyFilter period,
        DocumentListFilter filter,
        CursorRequest page,
        IReadOnlyCollection<int>? visibleProjectIds,
        CancellationToken ct);

    /// <summary>
    /// ✎ D-450: різні власники документів, видимих читачеві, — для вибору у фільтрі переліку «Власник».
    /// </summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі видимі.</param>
    /// <param name="filter">
    /// Reader bounds — THE SAME as in <see cref="ListAsync"/> (hidden pairs, participant grants with computed bounds);
    /// state, search etc. filters do not apply.
    /// </param>
    /// <param name="visibleProjectIds">Projects with a read grant — the same bound as in <see cref="ListAsync"/>.</param>
    /// <param name="nameQuery">Name substring (case-insensitive); <c>null</c> — all.</param>
    /// <param name="limit">Row count ceiling.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Видимість — тим самим базовим запитом, що й перелік, а не окремим «простішим»: вибір, що називав би власників
    /// невидимих документів, був би оракулом (хто працює в чужому проєкті). Документи, де читачеві закрито хоч щось,
    /// не рахуються — там ім'я власника не віддається і в рядку переліку.
    /// </remarks>
    public Task<IReadOnlyList<DocumentOwnerOption>> ListOwnersAsync(
        int? projectId,
        DocumentListFilter filter,
        IReadOnlyCollection<int> visibleProjectIds,
        string? nameQuery,
        int limit,
        CancellationToken ct);

    /// <summary>
    /// ✎ Усі версії шаблону серед документів, видимих читачеві, — для вибору у фільтрі переліку «Version». Версія — та
    /// сама, що в колонці і фільтрі переліку (за період; без періоду — чинна версія проєкту).
    /// </summary>
    /// <param name="projectId">Фільтр за проєктом; <c>null</c> — усі видимі.</param>
    /// <param name="period">Період, за яким береться версія.</param>
    /// <param name="filter">Межі читача — ті самі, що у <see cref="ListAsync"/>; інші фільтри не діють.</param>
    /// <param name="visibleProjectIds">Проєкти з грантом читання — та сама межа, що в <see cref="ListAsync"/>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Видимість — базовим запитом переліку: версія, що є лише в невидимих читачеві документах, не називається.
    /// </remarks>
    public Task<DocumentTemplateVersionOptions> ListTemplateVersionsAsync(
        int? projectId,
        PeriodKeyFilter period,
        DocumentListFilter filter,
        IReadOnlyCollection<int> visibleProjectIds,
        CancellationToken ct);

    /// <summary>
    /// ✎ b27 documents-years: роки фільтра «Year» переліку — роки періодів проєктів документів, видимих читачеві (рік
    /// документа — той самий, що у фільтрі <see cref="DocumentListFilter.Year"/>: період його проєкту), від новішого.
    /// </summary>
    /// <param name="filter">Reader bounds — the same as in <see cref="ListAsync"/> (own, grants, narrowed role); other filters do not apply.</param>
    /// <param name="visibleProjectIds">Projects with a read grant — the same bound as in <see cref="ListAsync"/>.</param>
    /// <param name="fullProjectIds">
    /// Проєкти з ПОВНИМ читанням (ReadableProjects): грант проєкту і legacy-ролі D-214, звужені аркушами/періодами (MayOwnDocumentsIn);
    /// без режиму власника без Document.ViewAll і без звуженого заступника/супервізора: їхні роки називаються і без документів —
    /// проєкт наступного року після переходу ще без документів, але рік із проєктом у списку є.
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⛔ Видимість — базовим запитом переліку: рік, що є лише в невидимих читачеві документах, не називається.</remarks>
    public Task<IReadOnlyList<int>> ListYearsAsync(
        DocumentListFilter filter,
        IReadOnlyCollection<int> visibleProjectIds,
        IReadOnlyCollection<int> fullProjectIds,
        CancellationToken ct);

    /// <summary>
    /// Checks the composition against <c>SheetGroupRule</c> (FR-3.2).
    /// </summary>
    /// <returns>An empty list — the composition is correct.</returns>
    public Task<IReadOnlyList<CompositionViolation>> ValidateCompositionAsync(
        int templateVersionId, IReadOnlyList<int> sheetDefIds, CancellationToken ct);

    /// <summary>
    /// All composition rules of a version, without checking a specific selection
    /// (the "live warning about SheetGroupRule violation" directive).
    /// </summary>
    public Task<IReadOnlyList<SheetGroupRuleSummary>> GetGroupRulesAsync(
        int templateVersionId, CancellationToken ct);

    /// <summary>Наступний вільний бізнес-ключ у межах проєкту.</summary>
    public Task<string> NextBusinessKeyAsync(int projectId, int templateVersionId, CancellationToken ct);

    /// <summary>
    /// ✎ B74 P3 (D-576): next free document key in a multi-template project — <c>{template code}-P{project}-{number}</c>;
    /// numbering per project × template pair, the number only grows.
    /// </summary>
    public Task<string> NextTemplateBusinessKeyAsync(int projectId, string templateCode, CancellationToken ct)
        => throw new NotSupportedException("Ключ із кодом шаблону (B74) не реалізовано цим сховищем.");

    /// <summary>Чи входить аркуш у СКЛАД цього документа.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Asks `doc.DocumentSheet` (the composition fixed when the
    /// document was created), not `wf.ApprovalState` (the submission history): a sheet that has
    /// NEVER been submitted has no state row, and that is why submitting a
    /// non-existent sheet passed without any rejection — there was nothing
    /// to check against (directive No. 09 §6.4, `S-17`).
    /// </remarks>
    public Task<bool> HasSheetAsync(long documentId, int sheetDefId, CancellationToken ct);

    /// <summary>
    /// RS: чи є <paramref name="sheetCopyId"/> КОПІЄЮ аркуша <paramref name="sheetDefId"/> (той самий код у будь-якій
    /// версії шаблону) у складі документа.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="sheetCopyId">Копія (<c>doc.DocumentSheet.Id</c>).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⚠ Типова реалізація (тестові підміни) копій не знає; справжня — <c>DocumentStore</c>.</remarks>
    public Task<bool> HasSheetCopyAsync(long documentId, int sheetDefId, long sheetCopyId, CancellationToken ct)
        => throw new NotSupportedException("Копії аркушів не реалізовано цим сховищем.");

    /// <summary>
    /// fx-names-in-refusals: the name of the sheet as the person sees it in the document: the name given in the document or the one of
    /// the template, with the number when the sheet has copies. One statement, for refusals only.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="sheetCopyId">Copy; <c>null</c> - the original.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>null</c> - no such sheet, or it has no name. The default (test doubles) knows no names.</returns>
    public Task<LocalizedText?> FindSheetDisplayNameAsync(long documentId, int sheetDefId, long? sheetCopyId, CancellationToken ct)
        => Task.FromResult<LocalizedText?>(null);

    /// <summary>Усі аркуші, що входять у склад документа (RC15, P2-A).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатори аркушів складу; порожньо — документа немає або складу немає.</returns>
    /// <remarks>
    /// ⚠ The composition (`doc.DocumentSheet`), not `wf.ApprovalState`: a sheet that has never been submitted has no state
    /// row, so "all sheets submitted" cannot be determined from the states alone. There is no reader visibility here — it returns
    /// the decision about the composition for an internal check, not a list for display.
    /// </remarks>
    public Task<IReadOnlyList<int>> GetIncludedSheetIdsAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ integ-calc-trigger-batch (D-118, batch): <see cref="GetIncludedSheetIdsAsync"/> for many documents in one
    /// call. The key is present for every requested document (empty — no composition).
    /// </summary>
    /// <param name="documentIds">Документи.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Аркуші складу за документом.</returns>
    /// <remarks>Типова реалізація — по одному (тестові заглушки); справжня — <c>DocumentStore</c>, один запит.</remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<int>>> GetIncludedSheetIdsOfDocumentsAsync(
        IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var included = new Dictionary<long, IReadOnlyList<int>>();
        foreach (var documentId in documentIds.Distinct())
        {
            included[documentId] = await GetIncludedSheetIdsAsync(documentId, ct).ConfigureAwait(false);
        }

        return included;
    }

    /// <summary>Проєкт документа; <c>null</c> — документа немає.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ A separate method rather than <see cref="FindAsync"/>: submission and approval
    /// need EXACTLY the project — to find the reporting snapshots for the same
    /// period (<c>H-23b</c>). Pulling the sheet composition and their
    /// states for one number would mean paying with three queries for one that reads a single column.
    /// </remarks>
    public Task<int?> FindProjectIdAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ B2 L0 (A-1): шаблон документа (<c>Document.TemplateId</c>) — для шкали версій пари (проєкт, шаблон);
    /// <c>null</c> — документ основного шаблону проєкту або документа немає.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int?> FindTemplateIdAsync(long documentId, CancellationToken ct);

    /// <summary>Версія шаблону, за якою живе документ.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="Errors.NotFoundException">Документа немає.</exception>
    /// <remarks>
    /// ⛔ Introduced because <c>SubmissionSnapshot.TemplateVersionId</c>
    /// was written as ZERO (directive No. 09 `W8` item 5): an immutable submission snapshot
    /// is the answer to the question "under what structure was this submitted", and without the version
    /// it does not answer it. A zero is not noticeable from anywhere: it
    /// looks like a value and turns out to be false only when the snapshot
    /// is needed — i.e. a year later, at reconciliation.
    ///
    /// ⚠ One query through the document → project chain: the version lives on the PROJECT,
    /// not on the document (the same chain as in
    /// <c>IRowStore.ResolveTableInstanceAsync</c>).
    /// </remarks>
    public Task<int> GetTemplateVersionIdAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// RPT-STABLE B2: версія шаблону документа за ПЕРІОД (шкала версій проєкту). Типова реалізація (обгортки у тестах) -
    /// чинна версія проєкту.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int> GetTemplateVersionIdForPeriodAsync(long documentId, int periodKey, CancellationToken ct)
        => GetTemplateVersionIdAsync(documentId, ct);

    /// <summary>
    /// ✎ B75: режим погодження версії шаблону документа за ПЕРІОД (та сама шкала, що й
    /// <see cref="GetTemplateVersionIdForPeriodAsync"/>). Типова реалізація (двійники в тестах) — з поданням.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<Domain.Enums.WorkflowMode> GetWorkflowModeForPeriodAsync(long documentId, int periodKey, CancellationToken ct)
        => Task.FromResult(Domain.Enums.WorkflowMode.SubmitApprove);

    /// <summary>
    /// ✎ D-6: <see cref="GetWorkflowModeForPeriodAsync"/> for SEVERAL periods (months of an annual sheet) — in one query;
    /// default implementation (test doubles) — a loop of one-by-one calls.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKeys">Періоди.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Періоди, версія шаблону яких — без подання й затвердження (<see cref="Domain.Enums.WorkflowMode.None"/>).</returns>
    public async Task<IReadOnlySet<int>> GetWorkflowNonePeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);

        var none = new HashSet<int>();
        foreach (var key in periodKeys.Distinct())
        {
            if (await GetWorkflowModeForPeriodAsync(documentId, key, ct).ConfigureAwait(false) == Domain.Enums.WorkflowMode.None)
            {
                none.Add(key);
            }
        }

        return none;
    }

    /// <summary>Версія шаблону ПРОЄКТУ; <c>null</c> — проєкту немає.</summary>
    /// <remarks>
    /// ⛔ `V-11`: a document's version is the version of its project (the document does not store
    /// its own version; <see cref="GetTemplateVersionIdAsync"/> and
    /// <c>RowStore</c> read it from the project). So document creation takes
    /// the version FROM HERE, not from the request body.
    /// </remarks>
    public Task<int?> FindProjectTemplateVersionIdAsync(int projectId, CancellationToken ct);

    /// <summary>B74 PT01: шаблон версії з рядка <c>cfg.TemplateVersion</c>; <c>null</c> — версії немає.</summary>
    /// <remarks>
    /// ⚠ Precisely the version row, not the template entity from another path: <c>doc.Document.TemplateId</c> and the scale hold
    /// an FK to the same (version, template) pair, so the source of truth is one.
    /// </remarks>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int?> FindTemplateIdOfVersionAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// ✎ B151: наявний документ шаблону в проєкті, якщо шаблон дозволяє лише ОДИН документ на проєкт;
    /// <c>null</c> — шаблон дозволяє кілька або документа ще немає.
    /// </summary>
    /// <remarks>Лише в транзакції, після блоку рядка проєкту (<see cref="LockProjectTemplateVersionAsync"/>).</remarks>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateId">Шаблон документа, що створюється.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<long?> FindDocumentBlockingSingleTemplateAsync(int projectId, int templateId, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3b, AC-7): ліміт документів шаблону на проєкт (<c>MaxDocumentsPerProject</c>; без нього — булеве
    /// B151 = 1) досягнуто — ліміт і наявні документи (не більше ліміту); <c>null</c> — ліміту немає або він не досягнутий.
    /// </summary>
    /// <remarks>Лише в транзакції, після блоку рядка проєкту (<see cref="LockProjectTemplateVersionAsync"/>).</remarks>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateId">Шаблон документа, що створюється.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<TemplateLimitBlock?> FindTemplateLimitBlockAsync(int projectId, int templateId, CancellationToken ct);

    /// <summary>
    /// Версія шаблону ПРОЄКТУ, прочитана ПІД блоком його рядка до кінця транзакції; <c>null</c> —
    /// проєкту немає.
    /// </summary>
    /// <remarks>
    /// ⛔ L6-02 / N1-04. Створення документа визначає його склад за версією проєкту, а перенос
    /// проєкту на іншу версію (<c>IDocumentVersionMigrationStore.LockProjectVersionAsync</c>) бере
    /// той самий блок — тож документ не комітиться зі складом старої версії під проєктом нової.
    /// Викликається лише всередині транзакції: поза нею блок звільнився б одразу.
    /// </remarks>
    public Task<int?> LockProjectTemplateVersionAsync(int projectId, CancellationToken ct);

    /// <summary>Стан ПРОЄКТУ; <c>null</c> — проєкту немає.</summary>
    /// <remarks>
    /// ⛔ F-11: document creation did not ask for the project state at all, and
    /// <c>POST /documents</c> in an ARCHIVED project answered <c>201</c>.
    /// A separate narrow query rather than the project entity: creation needs a single
    /// field, while <c>IPeriodStore.FindProjectAsync</c> also pulls all the periods.
    /// </remarks>
    public Task<Domain.Enums.ProjectStatus?> FindProjectStatusAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// F328: is the project of the document archived (or being moved to the archive), asked so that the answer holds until the end of
    /// the transaction. The one question for every write that must not land in an archived year.
    /// </summary>
    /// <remarks>
    /// The row of the project stays under a shared lock: an archiving that has written waits for nobody and is seen here, one that comes
    /// later waits for this write. Call it after the locks of the document (structure, sheet) and after those of the periods; writes of
    /// one project don't wait for each other. Outside a transaction it throws.
    /// </remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<bool> IsProjectArchivedUnderLockAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// Records a document change: <c>ModifiedAt</c> and <c>ModifiedByUserId</c>.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="userId">Хто змінив.</param>
    /// <param name="utcNow">Момент зміни в UTC.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ До <c>H-23d</c> <c>Document.Touch</c> не кликав НІХТО: обидві дати
    /// документа назавжди лишалися моментом створення. У переліку документів
    /// їх видно кожному, і саме тому це дорожче, ніж здається, — колонка, яка
    /// показує неправду, знецінює й сусідні, правдиві.
    ///
    /// ⚠ Executed immediately (<c>ExecuteUpdateAsync</c>), not on
    /// <c>SaveChangesAsync</c> (L6-13: here it used to say "does not save itself").
    /// In the same commit as the change, the "touch" lands only if the caller
    /// calls it inside its transaction
    /// (<c>IUnitOfWork.ExecuteInTransactionAsync</c>, like <c>PatchCellsHandler</c>);
    /// outside it — autocommit.
    /// </remarks>
    public Task TouchAsync(long documentId, int userId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// ✎ D-118 / D-603 (batch cell write): <see cref="TouchAsync"/> for several documents — in a single statement.
    /// </summary>
    /// <param name="documentIds">Документи; повтори не мають значення.</param>
    /// <param name="userId">Хто змінив.</param>
    /// <param name="utcNow">Мить зміни.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Завершення.</returns>
    /// <remarks>Тіло за замовчуванням — <see cref="TouchAsync"/> на кожен (тестові двійники).</remarks>
    public async Task TouchManyAsync(IReadOnlyCollection<long> documentIds, int userId, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);

        foreach (var documentId in documentIds.Distinct())
        {
            await TouchAsync(documentId, userId, utcNow, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>Period for which to show sheet states; <c>null</c> — do not show.</summary>
/// <param name="Value">Period key.</param>
public readonly record struct PeriodKeyFilter(int? Value);

/// <summary>✎ P-1129-ACCESS (3b, AC-7): ліміт документів шаблону на проєкт досягнуто.</summary>
/// <param name="Limit">Ліміт (<c>MaxDocumentsPerProject</c>, або 1 за булевим B151).</param>
/// <param name="ExistingDocumentIds">Наявні документи шаблону в проєкті (не більше ліміту, за зростанням Id).</param>
public sealed record TemplateLimitBlock(int Limit, IReadOnlyList<long> ExistingDocumentIds);
