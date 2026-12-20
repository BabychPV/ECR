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
/// <param name="Id">Identifier.</param>
/// <param name="ProjectId">Project.</param>
/// <param name="BusinessKey">Business key, unique within a project.</param>
/// <param name="CreatedAt">Creation moment.</param>
/// <param name="SheetCount">How many sheets are in the composition.</param>
/// <param name="SheetStates">Workflow state: sheet → status.</param>
/// <param name="NameL10n">
/// Людське ім'я документа мовами каталогу; <c>null</c> — не задано
/// (директива "людське ім'я документа"). Показується ПОРУЧ із
/// <paramref name="BusinessKey"/>, не замість нього.
/// </param>
/// <param name="ModifiedAt">Last change (UTC); <c>null</c> — the read path does not carry it.</param>
/// <param name="ModifiedByDisplayName">Who changed it; <c>null</c> — the user no longer exists.</param>
/// <param name="ErrorCount">
/// Помилки з ОСТАННЬОГО збереженого підсумку перевірки за період (<c>BE-09</c>).
/// ⛔ <c>null</c> — документ за цей період не перевіряли (або період не
/// задано); це НЕ нуль: «0 зауважень» під неперевіреним документом — та сама
/// неправда, що <c>A7-28</c>.
/// </param>
/// <param name="WarningCount">Попередження звідти ж; <c>null</c> — за тим самим правилом.</param>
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
/// ✎ P-1129-ACCESS: за що читач бачить документ — <c>Owner</c>, <c>ViewAll</c>, <c>Participant</c> (передачі) або <c>Role</c>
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
    /// <summary>Document template — only for slicing the reader's bounds (<see cref="DocumentSlice"/>); in the response — <c>TemplateCode</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? TemplateId { get; init; }
}

/// <summary>
/// ✎ 10.11 (слово людини через координатора): закритий місяць, відкритий для ЦЬОГО документа
/// (<c>doc.DocumentPeriodReopen</c>), який діє зараз — не закритий і строк не минув. Перелік несе їх у
/// <c>reopenedPeriods</c> рядка (смуга року показує «Reopened for this document» замість «Locked»).
/// </summary>
/// <param name="PeriodKey">Month; `Year*100 + Number`.</param>
/// <param name="OpenUntil">Until when (UTC) it is open; the client shows it in the site's time zone.</param>
public sealed record DocumentReopenedPeriod(int PeriodKey, DateTime OpenUntil);

/// <summary>Стан погодження документа за один період (смуга року, ✎ 2026-11-07 Period clarity).</summary>
/// <param name="PeriodKey">Період; `Рік*100 + Номер`.</param>
/// <param name="State">
/// `Rejected` / `Draft` / `PartlySubmitted` / `Submitted` / `Approved`; ✎ B147 — `NoApproval`: версія шаблону документа
/// за цей період без подання й затвердження (стани аркушів за нього не враховуються).
/// </param>
public sealed record DocumentPeriodState(int PeriodKey, string State);

/// <summary>
/// ✎ D-446: why the staleness of the document's results is not determined for the reader
/// (<see cref="DocumentSummary.ResultsStaleUndetermined"/>).
/// </summary>
public enum ResultsStaleUndeterminedReason
{
    /// <summary>
    /// Part of the document is closed to the reader (a sheet, table or column): a participant's grant document (D-443) with hidden
    /// parts, or a reader with a narrowed role in the project. Staleness is computed over ALL inputs of the document, and
    /// "stale per the visible inputs" does not prove that the visible output is stale (<c>DocumentSheetVisibility.For</c>).
    /// </summary>
    PartiallyHidden = 0,
}

/// <summary>Document composition sheet in the list: code, name, state for the period.</summary>
/// <param name="Code">Sheet code (<c>SheetDef.Code</c>); also the key in <c>DocumentSummary.SheetStates</c>.</param>
/// <param name="NameL10n">Sheet name in the catalog languages.</param>
/// <param name="State">Workflow state; a sheet without a state row — <c>Draft</c>.</param>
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
    bool RecalculatedAfterInputClosed = false);

/// <summary>Document list filters (<c>BE-09b</c>); <c>default</c> — no filters.</summary>
/// <param name="State">
/// Aggregate document state for the period; <c>null</c> — any. ✎ UAT-recalc-ux: <c>Draft</c> — no visible sheet
/// is submitted/approved (partially submitted ones — <paramref name="PartlySubmitted"/>).
/// </param>
/// <param name="PartlySubmitted">
/// ✎ UAT-recalc-ux: only partially submitted documents (there is a submitted/approved and a non-submitted visible sheet, and none
/// rejected); not set together with <paramref name="State"/>.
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
/// Only documents with (<c>true</c>) or without (<c>false</c>) the <see cref="DocumentSummary.HasLateEdits"/> mark
/// for the same period; <c>null</c> — no filter. The same predicate
/// (<c>aud.CellChange.IsLateEdit = 1</c>, <c>D-70</c>) that computes the mark in
/// the row (<c>BE-09b</c>) — not a second definition of "late edit".
/// ✎ D-446: the filter does not exclude a participant's grant documents — it counts them within the participant's own bounds
/// (<see cref="DocumentParticipationFilter.HiddenSheets"/> etc.).
/// </param>
/// <param name="HiddenSheetDefIds">
/// Sheets the reader does not see, as "project, sheet" PAIRS: the aggregate state for <paramref name="State"/> is computed
/// only over the rest (otherwise the state filter finds a document by the state of a hidden sheet —
/// an oracle). <c>null</c> — a reader without restrictions.
/// ⛔ N1-01: a template version is shared by several projects, but the reader's bounds are per project (<c>Deny Sheet</c> may
/// be set only in A). A flat list of Ids would remove the sheet from B's documents too; a pair applies only to documents of its own
/// project.
/// </param>
/// <param name="HiddenTableDefIds">
/// Tables the reader does not see ("project, table" pairs, as for sheets): a late edit of their columns does not give the
/// <see cref="DocumentSummary.HasLateEdits"/> mark and does not get into the <paramref name="HasLateEdits"/> filter
/// (otherwise the mark discloses the activity of a hidden sheet, R-7). <c>null</c> — none.
/// </param>
/// <param name="HiddenColumnDefIds">Columns the reader does not see ("project, column" pairs): the same as for tables.</param>
/// <param name="Query">
/// Search (UI-18): substring in the code (<c>BusinessKey</c>) or document name, case
/// insensitive; <c>null</c> — no search. Searches ONLY the fields of the
/// document itself — not sheets and tables, so it does not disclose anything hidden. The <c>LIKE</c>
/// metacharacters are escaped by the store; length and emptiness are normalized by the handler.
/// </param>
/// <param name="ResultsStale">
/// Only documents with (<c>true</c>) stale or without (<c>false</c>) <see cref="DocumentSummary.ResultsStale"/>
/// for the period; <c>null</c> — no filter. The same predicate that gives the mark in the row. Requires a period or (✎ g4)
/// a year <paramref name="Year"/> — then stale in at least one period of the year; without both the store ignores the filter and
/// the handler rejects with 422. Documents of the <paramref name="NarrowedSlices"/> slices
/// are excluded in both directions (not an oracle); ✎ D-446 — likewise grant documents from
/// <see cref="DocumentParticipationFilter.NarrowedDocumentIds"/> (fully visible to the participant — in the filter as usual).
/// </param>
/// <param name="StaleByUserId">Only stale because of this user's edits (<c>ChangedByUserId</c>); works together with <paramref name="ResultsStale"/>.</param>
/// <param name="NarrowedSlices">"Project × template" slices where the reader does not see something (a sheet, table, column): their documents are outside the <paramref name="ResultsStale"/> filter.</param>
/// <param name="Participation">
/// D-443: documents opened by a participant's grant — IN ADDITION to projects with a grant; <c>null</c> — projects only.
/// </param>
/// <param name="OwnerUserId">
/// ✎ D-450: only documents of this owner (<c>CreatedByUserId</c>); <c>null</c> — any. ⛔ Documents where something is closed
/// to the reader (the same bounds from which <c>DocumentSheetVisibility.For</c> removes <see cref="DocumentSummary.OwnerDisplayName"/>)
/// do not get into the filter: the owner name is not given there, and a filter by it would be an oracle of "whose document this is".
/// Not combined with <paramref name="MineUserId"/> (the handler rejects with 422).
/// </param>
/// <param name="TemplateVersions">
/// ✎ Template version in the list: only documents whose template version (for the period, as in the "Version" column — typical or from
/// <see cref="DocumentSummary.TemplateVersionByPeriod"/>) equals one of those listed (exact match); <c>null</c> — no
/// filter. Works as a QUERY before <c>Take</c>, next to the visibility bound, not as a post-filter: it does not change document visibility.
/// </param>
/// <param name="VersionSort">✎ Sort by template version (for the period); <c>null</c> — by <c>Id</c>. The second key is always <c>Id</c>.</param>
/// <param name="ReaderUserId">
/// ✎ 10.11 (P2, live): who is reading. The reader's own documents (<c>CreatedByUserId</c> = them) pass the
/// <paramref name="OwnerUserId"/> filter and the owner choice even with narrowed access: their own name is given to them
/// (<c>DocumentSheetVisibility.For</c>), so this is not an oracle. <c>null</c> — no exception.
/// </param>
/// <param name="HasReopenedMonths">
/// ✎ 10.11: only documents with (<c>true</c>) or without (<c>false</c>) an active "month opened for the document" exception
/// (<see cref="DocumentSummary.ReopenedPeriods"/>) — for the period, for the year <paramref name="Year"/> without a period, with neither — for
/// any month (like <paramref name="HasLateEdits"/>). <c>null</c> — no filter. Works as a QUERY before <c>Take</c>, next to
/// the visibility bound (an <c>IN</c> subquery), not as a post-filter.
/// </param>
/// <param name="AsOfUtc">Moment at which the exception is "in effect" (for deadline tests); <c>null</c> — the store clock.</param>
/// <param name="TemplateCode">
/// ✎ B109: only documents whose template version belongs to the template with this code (<c>cfg.Template.Code</c>, exact match by the database
/// collation). The version is the one IN EFFECT in the period: for a period, without it for the year (<paramref name="Year"/>, the last version of the scale with
/// <c>fromPeriodKey</c> ≤ end of year), with neither — the current one; the scale is the document template's (<c>fn_TemplateVersionOf</c>), a document
/// without a template — the project's main template (<c>fn_VersionOf</c>, D-502). An unknown code — an empty list, not an error.
/// Works as a QUERY before <c>Take</c>, next to the visibility bound (a subquery in the same page query, with no additional round trips).
/// <c>null</c> — no filter.
/// </param>
/// <param name="NoApproval">
/// ✎ B147 (B75): only "no approval" documents — the template version for the period has no submission and approval
/// (<c>WorkflowMode.None</c>; for the year <paramref name="Year"/> without a period — all started periods of the year are such). Not set together with
/// <paramref name="State"/> and <paramref name="PartlySubmitted"/>. Such a document falls into none of the five states
/// (<paramref name="State"/>, <paramref name="PartlySubmitted"/>) — the same rule as in the counter strip.
/// </param>
/// <param name="OwnedProjectIds">
/// ✎ P-1129-ACCESS (3a): owner-mode projects where the reader sees only THEIR OWN documents — they enter the visibility bound
/// as the pair "project from the list ∧ <c>CreatedByUserId</c> = <paramref name="ReaderUserId"/>" (without a reader — nothing). <c>null</c>
/// or empty — exactly the previous query (Legacy).
/// </param>
/// <param name="WideHiddenSlices">
/// ✎ P-1201-VERIFY-LIVE: "project × template" slices where a table or column is hidden from the reader: in EVERY document of such a slice the owner
/// name is not given, so the owner choice and filter do not take them. <c>null</c> — not computed: then the whole project is closed in
/// which there is at least one <paramref name="HiddenTableDefIds"/> or <paramref name="HiddenColumnDefIds"/> pair.
/// </param>
/// <param name="RoleScope">✎ P-1201-LIMITS (R3): bound of a narrowed deputy or supervisor role; <c>null</c> — none.</param>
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
/// ✎ P-1201-LIMITS (R3): projects whose others' documents are opened to the reader only by a deputy or supervisor role narrowed by sheets
/// or periods: a document of such a project passes only if its composition has a sheet of the scope (or it is the reader's own document in
/// an "own only" project). One bound for the list, the summary and the search.
/// </summary>
/// <param name="ProjectIds">Such projects; outside them the bound does not apply.</param>
/// <param name="Sheets">"Project, sheet code" pairs; a <c>null</c> code — any composition sheet. A project without pairs — others' documents are closed.</param>
/// <param name="OwnedProjectIds">Projects where the reader's own documents are visible under their own access.</param>
/// <param name="ReaderUserId">Reader.</param>
public sealed record DocumentRoleScope(
    IReadOnlyCollection<int> ProjectIds,
    IReadOnlyCollection<(int ProjectId, string? SheetCode)> Sheets,
    IReadOnlyCollection<int> OwnedProjectIds,
    int ReaderUserId);

/// <summary>
/// "Project × document template" slice (B74: a project may have documents of several templates) — the document structure is the same in it,
/// so the reader's role-based bounds are shared by all documents of the slice and are NOT shared across the project.
/// </summary>
/// <param name="ProjectId">Project.</param>
/// <param name="TemplateId">Document template (<c>Document.TemplateId</c>); <c>null</c> — a document without a template.</param>
public readonly record struct DocumentSlice(int ProjectId, int? TemplateId);

/// <summary>Sort direction of the document list by template version.</summary>
public enum DocumentVersionSort
{
    /// <summary>From the lower version to the higher; documents without a version — at the end.</summary>
    Ascending,

    /// <summary>From the higher to the lower; documents without a version — at the end.</summary>
    Descending,
}

/// <summary>✎ D-450: document owner for selection in the list filter.</summary>
/// <param name="UserId">User (<c>Document.CreatedByUserId</c>).</param>
/// <param name="DisplayName">Display name (<c>D-86</c>), not a login.</param>
/// <param name="DocumentCount">How many documents VISIBLE to the reader (those where the owner name is given to them) belong to this person.</param>
public sealed record DocumentOwnerOption(int UserId, string DisplayName, int DocumentCount);

/// <summary>Template version among the documents visible to the reader — a "Version" filter option.</summary>
/// <param name="Version">Version (as in the list column).</param>
/// <param name="Count">How many documents visible to the reader have this version.</param>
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
/// D-444 (AN-131): "document, sheet" pairs the participant does not see in THIS grant document — for the
/// <see cref="DocumentListFilter.State"/> filter (aggregate state over visible sheets only, as in the summary strip); <c>null</c> —
/// bounds not computed.
/// ✎ D-446: the same pairs also narrow the late-edit predicate (the row mark and the
/// <see cref="DocumentListFilter.HasLateEdits"/> filter) — like the project pairs <see cref="DocumentListFilter.HiddenSheetDefIds"/>.
/// </param>
/// <param name="HiddenTables">✎ D-446: "document, table" pairs hidden from the participant in a grant document (late edits).</param>
/// <param name="HiddenColumns">✎ D-446: "document, column" pairs hidden from the participant in a grant document (late edits).</param>
/// <param name="NarrowedDocumentIds">
/// ✎ D-446: grant documents where the participant does not see something (a sheet, table or column): staleness of results is
/// over the WHOLE document, so it is not defined for it, and the <see cref="DocumentListFilter.ResultsStale"/> filter
/// excludes such documents in both directions (like <see cref="DocumentListFilter.NarrowedSlices"/>). <c>null</c> —
/// no staleness filter.
/// </param>
/// <param name="DocumentIds">
/// ✎ D-446: grant documents for which the handler COMPUTED the participant's bounds: outside projects with a grant the list takes only them
/// (closed by default — a grant that appeared in the middle of a request is visible with the next request, not without bounds).
/// <c>null</c> — no restriction.
/// </param>
public sealed record DocumentParticipationFilter(
    int UserId, DateTime AsOfUtc, IReadOnlyCollection<int> DeniedProjectIds,
    IReadOnlyCollection<(long DocumentId, int SheetDefId)>? HiddenSheets = null,
    IReadOnlyCollection<(long DocumentId, int TableDefId)>? HiddenTables = null,
    IReadOnlyCollection<(long DocumentId, int ColumnDefId)>? HiddenColumns = null,
    IReadOnlyCollection<long>? NarrowedDocumentIds = null,
    IReadOnlyCollection<long>? DocumentIds = null);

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
    /// Whether the document has a late edit (<c>D-70</c>) outside what the reader does not see: columns of hidden
    /// sheets, tables and columns are not counted (R-7).
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Period of the mark.</param>
    /// <param name="hidden">What is hidden from the reader — sheets, tables, columns.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<bool> HasVisibleLateEditsAsync(
        long documentId, PeriodKeyFilter period, DocumentListFilter hidden, CancellationToken ct);

    /// <summary>Page of project documents.</summary>
    /// <param name="projectId">Filter by project; <c>null</c> — all.</param>
    /// <param name="period">Period for the aggregate sheet state.</param>
    /// <param name="filter">
    /// State, "mine" and late-edit filters. ⛔ Applied as a QUERY before the page
    /// ceiling: a post-filter would return an incomplete page with a live <c>NextCursor</c>.
    /// The <c>State</c> filter without a period is ignored — the state outside a period is not defined
    /// (<c>D-93</c>); <c>HasLateEdits</c> without a period works for ANY period, like
    /// the mark in the row itself.
    /// </param>
    /// <param name="page">Cursor pagination.</param>
    /// <param name="visibleProjectIds">
    /// Projects on which the user has a read grant. <c>null</c> — no
    /// filter by grants (only for integration checks of the query itself).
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
    /// ✎ D-450: distinct owners of documents visible to the reader — for the "Owner" list filter selection.
    /// </summary>
    /// <param name="projectId">Filter by project; <c>null</c> — all visible.</param>
    /// <param name="filter">
    /// Reader bounds — THE SAME as in <see cref="ListAsync"/> (hidden pairs, participant grants with computed bounds);
    /// state, search etc. filters do not apply.
    /// </param>
    /// <param name="visibleProjectIds">Projects with a read grant — the same bound as in <see cref="ListAsync"/>.</param>
    /// <param name="nameQuery">Name substring (case-insensitive); <c>null</c> — all.</param>
    /// <param name="limit">Row count ceiling.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Visibility — by the same base query as the list, not a separate "simpler" one: a selection that named the owners
    /// of invisible documents would be an oracle (who works in someone else's project). Documents where something is closed to the reader
    /// are not counted — the owner name is not given there, nor in the list row.
    /// </remarks>
    public Task<IReadOnlyList<DocumentOwnerOption>> ListOwnersAsync(
        int? projectId,
        DocumentListFilter filter,
        IReadOnlyCollection<int> visibleProjectIds,
        string? nameQuery,
        int limit,
        CancellationToken ct);

    /// <summary>
    /// ✎ All template versions among the documents visible to the reader — for the "Version" list filter selection. The version is the
    /// same as in the list column and filter (for a period; without a period — the project's current version).
    /// </summary>
    /// <param name="projectId">Filter by project; <c>null</c> — all visible.</param>
    /// <param name="period">Period by which the version is taken.</param>
    /// <param name="filter">Reader bounds — the same as in <see cref="ListAsync"/>; other filters do not apply.</param>
    /// <param name="visibleProjectIds">Projects with a read grant — the same bound as in <see cref="ListAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Visibility — by the base list query: a version that exists only in documents invisible to the reader is not named.
    /// </remarks>
    public Task<DocumentTemplateVersionOptions> ListTemplateVersionsAsync(
        int? projectId,
        PeriodKeyFilter period,
        DocumentListFilter filter,
        IReadOnlyCollection<int> visibleProjectIds,
        CancellationToken ct);

    /// <summary>
    /// ✎ b27 documents-years: years of the list's "Year" filter — years of the periods of the projects of documents visible to the reader (the year of a
    /// document is the same as in the <see cref="DocumentListFilter.Year"/> filter: the period of its project), newest first.
    /// </summary>
    /// <param name="filter">Reader bounds — the same as in <see cref="ListAsync"/> (own, grants, narrowed role); other filters do not apply.</param>
    /// <param name="visibleProjectIds">Projects with a read grant — the same bound as in <see cref="ListAsync"/>.</param>
    /// <param name="fullProjectIds">
    /// Projects with FULL read (ReadableProjects): a project grant and legacy D-214 roles, narrowed by sheets/periods (MayOwnDocumentsIn);
    /// without owner mode, without Document.ViewAll and without a narrowed deputy/supervisor: their years are named even without documents —
    /// the project of the next year after a transition has no documents yet, but the year with the project is in the list.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>⛔ Visibility — by the base list query: a year that exists only in documents invisible to the reader is not named.</remarks>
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

    /// <summary>Next free business key within a project.</summary>
    public Task<string> NextBusinessKeyAsync(int projectId, int templateVersionId, CancellationToken ct);

    /// <summary>
    /// ✎ B74 P3 (D-576): next free document key in a multi-template project — <c>{template code}-P{project}-{number}</c>;
    /// numbering per project × template pair, the number only grows.
    /// </summary>
    public Task<string> NextTemplateBusinessKeyAsync(int projectId, string templateCode, CancellationToken ct)
        => throw new NotSupportedException("Ключ із кодом шаблону (B74) не реалізовано цим сховищем.");

    /// <summary>Whether the sheet is part of the COMPOSITION of this document.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Asks `doc.DocumentSheet` (the composition fixed when the
    /// document was created), not `wf.ApprovalState` (the submission history): a sheet that has
    /// NEVER been submitted has no state row, and that is why submitting a
    /// non-existent sheet passed without any rejection — there was nothing
    /// to check against (directive No. 09 §6.4, `S-17`).
    /// </remarks>
    public Task<bool> HasSheetAsync(long documentId, int sheetDefId, CancellationToken ct);

    /// <summary>
    /// RS: whether <paramref name="sheetCopyId"/> is a COPY of the sheet <paramref name="sheetDefId"/> (the same code in any
    /// template version) in the document composition.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="sheetCopyId">Copy (<c>doc.DocumentSheet.Id</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>⚠ The default implementation (test substitutes) does not know copies; the real one — <c>DocumentStore</c>.</remarks>
    public Task<bool> HasSheetCopyAsync(long documentId, int sheetDefId, long sheetCopyId, CancellationToken ct)
        => throw new NotSupportedException("Копії аркушів не реалізовано цим сховищем.");

    /// <summary>All sheets that are part of the document composition (RC15, P2-A).</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Identifiers of the composition sheets; empty — no document or no composition.</returns>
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
    /// <param name="documentIds">Documents.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Composition sheets per document.</returns>
    /// <remarks>The default implementation goes one by one (test stubs); the real one — <c>DocumentStore</c>, a single query.</remarks>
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

    /// <summary>Project of the document; <c>null</c> — no such document.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ A separate method rather than <see cref="FindAsync"/>: submission and approval
    /// need EXACTLY the project — to find the reporting snapshots for the same
    /// period (<c>H-23b</c>). Pulling the sheet composition and their
    /// states for one number would mean paying with three queries for one that reads a single column.
    /// </remarks>
    public Task<int?> FindProjectIdAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ B2 L0 (A-1): document template (<c>Document.TemplateId</c>) — for the version scale of the (project, template) pair;
    /// <c>null</c> — a document of the project's main template or no such document.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int?> FindTemplateIdAsync(long documentId, CancellationToken ct);

    /// <summary>Template version the document lives on.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="Errors.NotFoundException">No such document.</exception>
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
    /// RPT-STABLE B2: template version of the document for a PERIOD (the project's version scale). Default implementation (wrappers in tests) -
    /// the project's current version.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int> GetTemplateVersionIdForPeriodAsync(long documentId, int periodKey, CancellationToken ct)
        => GetTemplateVersionIdAsync(documentId, ct);

    /// <summary>
    /// ✎ B75: approval mode of the document's template version for a PERIOD (the same scale as
    /// <see cref="GetTemplateVersionIdForPeriodAsync"/>). Default implementation (test doubles) — with submission.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<Domain.Enums.WorkflowMode> GetWorkflowModeForPeriodAsync(long documentId, int periodKey, CancellationToken ct)
        => Task.FromResult(Domain.Enums.WorkflowMode.SubmitApprove);

    /// <summary>
    /// ✎ D-6: <see cref="GetWorkflowModeForPeriodAsync"/> for SEVERAL periods (months of an annual sheet) — in one query;
    /// default implementation (test doubles) — a loop of one-by-one calls.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Periods.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Periods whose template version has no submission and approval (<see cref="Domain.Enums.WorkflowMode.None"/>).</returns>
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

    /// <summary>Template version of the PROJECT; <c>null</c> — no such project.</summary>
    /// <remarks>
    /// ⛔ `V-11`: a document's version is the version of its project (the document does not store
    /// its own version; <see cref="GetTemplateVersionIdAsync"/> and
    /// <c>RowStore</c> read it from the project). So document creation takes
    /// the version FROM HERE, not from the request body.
    /// </remarks>
    public Task<int?> FindProjectTemplateVersionIdAsync(int projectId, CancellationToken ct);

    /// <summary>B74 PT01: template version from the <c>cfg.TemplateVersion</c> row; <c>null</c> — no such version.</summary>
    /// <remarks>
    /// ⚠ Precisely the version row, not the template entity from another path: <c>doc.Document.TemplateId</c> and the scale hold
    /// an FK to the same (version, template) pair, so the source of truth is one.
    /// </remarks>
    /// <param name="templateVersionId">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int?> FindTemplateIdOfVersionAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// ✎ B151: existing document of the template in the project, if the template allows only ONE document per project;
    /// <c>null</c> — the template allows several or there is no document yet.
    /// </summary>
    /// <remarks>Only in a transaction, after locking the project row (<see cref="LockProjectTemplateVersionAsync"/>).</remarks>
    /// <param name="projectId">Project.</param>
    /// <param name="templateId">Template of the document being created.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<long?> FindDocumentBlockingSingleTemplateAsync(int projectId, int templateId, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3b, AC-7): the template's per-project document limit (<c>MaxDocumentsPerProject</c>; without it, the Boolean
    /// B151 = 1) is reached — the limit and the existing documents (at most the limit); <c>null</c> — no limit or it is not reached.
    /// </summary>
    /// <remarks>Only in a transaction, after locking the project row (<see cref="LockProjectTemplateVersionAsync"/>).</remarks>
    /// <param name="projectId">Project.</param>
    /// <param name="templateId">Template of the document being created.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<TemplateLimitBlock?> FindTemplateLimitBlockAsync(int projectId, int templateId, CancellationToken ct);

    /// <summary>
    /// Template version of the PROJECT, read UNDER its row lock until the end of the transaction; <c>null</c> —
    /// no such project.
    /// </summary>
    /// <remarks>
    /// ⛔ L6-02 / N1-04. Document creation determines its composition by the project's version, and moving
    /// the project to another version (<c>IDocumentVersionMigrationStore.LockProjectVersionAsync</c>) takes
    /// the same lock — so a document is not committed with the composition of the old version under a project on the new one.
    /// Called only inside a transaction: outside it the lock would be released immediately.
    /// </remarks>
    public Task<int?> LockProjectTemplateVersionAsync(int projectId, CancellationToken ct);

    /// <summary>State of the PROJECT; <c>null</c> — no such project.</summary>
    /// <remarks>
    /// ⛔ F-11: document creation did not ask for the project state at all, and
    /// <c>POST /documents</c> in an ARCHIVED project answered <c>201</c>.
    /// A separate narrow query rather than the project entity: creation needs a single
    /// field, while <c>IPeriodStore.FindProjectAsync</c> also pulls all the periods.
    /// </remarks>
    public Task<Domain.Enums.ProjectStatus?> FindProjectStatusAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// Records a document change: <c>ModifiedAt</c> and <c>ModifiedByUserId</c>.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="userId">Who changed it.</param>
    /// <param name="utcNow">Moment of the change in UTC.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Before <c>H-23d</c> NOBODY called <c>Document.Touch</c>: both dates
    /// of the document forever remained the creation moment. In the document list
    /// they are visible to everyone, and that is why this costs more than it seems — a column that
    /// shows a falsehood devalues the neighbouring, truthful ones too.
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
    /// <param name="documentIds">Documents; duplicates do not matter.</param>
    /// <param name="userId">Who changed it.</param>
    /// <param name="utcNow">Moment of the change.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Completion.</returns>
    /// <remarks>The default body is <see cref="TouchAsync"/> for each (test doubles).</remarks>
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

/// <summary>✎ P-1129-ACCESS (3b, AC-7): the template's per-project document limit is reached.</summary>
/// <param name="Limit">Limit (<c>MaxDocumentsPerProject</c>, or 1 under the Boolean B151).</param>
/// <param name="ExistingDocumentIds">Existing documents of the template in the project (at most the limit, ascending Id).</param>
public sealed record TemplateLimitBlock(int Limit, IReadOnlyList<long> ExistingDocumentIds);
