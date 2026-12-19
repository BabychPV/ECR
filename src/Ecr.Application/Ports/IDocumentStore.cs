using Ecr.Application.Common;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>Документ у переліку.</summary>
/// <remarks>
/// ⛔ Статусу тут немає (<c>D-93</c>). Зведений стан рахується запитом до
/// <c>wf.ApprovalState</c> і віддається окремим полем
/// <paramref name="SheetStates"/>: скалярний статус був би другим джерелом
/// істини і рано чи пізно показав би <c>Approved</c> на документі, половина
/// аркушів якого ще в <c>Draft</c>.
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
/// Коди аркушів складу (і без періоду, коли <paramref name="Sheets"/> порожнє). Лише для
/// обробника, що відсікає від читача аркуші поза його межами (<c>DocumentSheetVisibility</c>);
/// у відповідь НЕ потрапляє (<c>JsonIgnore</c>) — це не контракт.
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
/// <param name="ProjectIsReadOnly">Проєкт архівується/в архіві; не контракт (<c>JsonIgnore</c>), потрібне для <paramref name="CanManageEditAccess"/>.</param>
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
    /// <summary>Шаблон документа — лише для зрізу меж читача (<see cref="DocumentSlice"/>); у відповіді — <c>TemplateCode</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? TemplateId { get; init; }
}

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
    bool RecalculatedAfterInputClosed = false);

/// <summary>Фільтри переліку документів (<c>BE-09b</c>); <c>default</c> — без фільтрів.</summary>
/// <param name="State">
/// Зведений стан документа за період; <c>null</c> — будь-який. ✎ UAT-recalc-ux: <c>Draft</c> — жоден видимий аркуш
/// не поданий/затверджений (частково подані — <paramref name="PartlySubmitted"/>).
/// </param>
/// <param name="PartlySubmitted">
/// ✎ UAT-recalc-ux: лише частково подані документи (є поданий/затверджений і є неподаний видимий аркуш, жодного
/// відхиленого); разом із <paramref name="State"/> не задається.
/// </param>
/// <param name="Year">
/// ✎ 2026-11-07 Period clarity: рік смуги станів (<see cref="DocumentSummary.PeriodStates"/>). Без періоду фільтр стану
/// (<paramref name="State"/>/<paramref name="PartlySubmitted"/>) рахується за РІК: те саме п'ятистанове правило над усіма
/// клітинками «видимий аркуш × розпочатий період року» (стан періоду не <c>Scheduled</c>).
/// </param>
/// <param name="MineUserId">
/// Лише документи, де цей користувач — автор (<c>CreatedByUserId</c>) або подавав
/// хоч один аркуш (<c>ApprovalState.SubmittedByUserId</c>); <c>null</c> — усі.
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
/// <param name="HiddenColumnDefIds">Колонки, яких читач не бачить (пари «проєкт, колонка»): те саме, що й для таблиць.</param>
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
/// D-443: документи, відкриті наданням учасника, — ДОДАТКОВО до проєктів із грантом; <c>null</c> — лише проєкти.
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
    /// <summary>Від меншої версії до більшої; документи без версії — в кінці.</summary>
    Ascending,

    /// <summary>Від більшої до меншої; документи без версії — в кінці.</summary>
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

/// <summary>Варіанти фільтра «Version»: версії за природним порядком і кількість документів без версії.</summary>
/// <param name="Items">Версії від меншої до більшої («2.9» перед «2.10»); не більше 200.</param>
/// <param name="WithoutVersionCount">Скільки видимих документів не мають версії (рядок «—» у колонці).</param>
public sealed record DocumentTemplateVersionOptions(IReadOnlyList<DocumentTemplateVersionOption> Items, int WithoutVersionCount);

/// <summary>D-443: що з документів учасника потрапляє в перелік поза проєктами з грантом.</summary>
/// <param name="UserId">Учасник (виконавець передачі).</param>
/// <param name="AsOfUtc">Момент перевірки строку дії надання.</param>
/// <param name="DeniedProjectIds">Проєкти з забороною ролі: їхні документи не відкриває жодне надання.</param>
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
public sealed record DocumentParticipationFilter(
    int UserId, DateTime AsOfUtc, IReadOnlyCollection<int> DeniedProjectIds,
    IReadOnlyCollection<(long DocumentId, int SheetDefId)>? HiddenSheets = null,
    IReadOnlyCollection<(long DocumentId, int TableDefId)>? HiddenTables = null,
    IReadOnlyCollection<(long DocumentId, int ColumnDefId)>? HiddenColumns = null,
    IReadOnlyCollection<long>? NarrowedDocumentIds = null,
    IReadOnlyCollection<long>? DocumentIds = null);

/// <summary>Порушення правила складу документа.</summary>
/// <param name="SheetGroup">Група аркушів.</param>
/// <param name="RuleKind">Вид правила: 0 <c>RequiresAll</c>, 1 <c>RequiresOne</c>, 2 <c>Optional</c>.</param>
/// <param name="Detail">Що саме не так.</param>
public sealed record CompositionViolation(string SheetGroup, byte RuleKind, string Detail);

/// <summary>
/// Сире правило складу документа — без перевірки конкретного вибору
/// аркушів (директива "live-попередження про порушення SheetGroupRule").
/// </summary>
/// <param name="SheetGroup">Група, якої стосується правило.</param>
/// <param name="RuleKind">
/// Вид правила: <c>0 RequiresAll</c>, <c>1 RequiresOne</c>, <c>2 Excludes</c>.
/// </param>
/// <param name="TargetGroup">Група-ціль; заповнена лише для <c>Excludes</c>.</param>
/// <remarks>
/// ⚠ Віддається СИРИМ правилом, а не готовим вердиктом
/// (<see cref="CompositionViolation"/>): вердикт залежить від вибору
/// аркушів, якого на момент читання структури клієнт ще не зробив.
/// Клієнт (<c>CreateDocumentModal.tsx</c>) рахує порушення локально при
/// кожній зміні чекбоксів — сервер лишається останньою лінією правди
/// через <see cref="IDocumentStore.ValidateCompositionAsync"/>.
/// </remarks>
public sealed record SheetGroupRuleSummary(string SheetGroup, byte RuleKind, string? TargetGroup);

/// <summary>Читання і створення документів.</summary>
public interface IDocumentStore
{
    /// <summary>Додає документ разом зі складом аркушів.</summary>
    public Task AddAsync(Document document, CancellationToken ct);

    /// <summary>Документ за ідентифікатором; <c>null</c> — не існує.</summary>
    public Task<DocumentSummary?> FindAsync(long documentId, PeriodKeyFilter period, CancellationToken ct);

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
    /// Фільтри стану, «мої» й пізніх правок. ⛔ Застосовуються ЗАПИТОМ до стелі
    /// сторінки: постфільтр віддав би неповну сторінку при живому <c>NextCursor</c>.
    /// Фільтр <c>State</c> без періоду ігнорується — стан поза періодом не визначений
    /// (<c>D-93</c>); <c>HasLateEdits</c> без періоду діє за БУДЬ-ЯКИЙ період, як і
    /// сама позначка в рядку.
    /// </param>
    /// <param name="page">Курсорна пагінація.</param>
    /// <param name="visibleProjectIds">
    /// Проєкти, на які в користувача є грант читання. <c>null</c> — без
    /// фільтра за грантами (лише для інтеграційних перевірок самого запиту).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Гранти враховуються ЗАПИТОМ, а не лише постфільтром у обробнику, і це
    /// не оптимізація. Постфільтр давав дві діри одночасно (аудит 2026-09-16,
    /// §3.3): <c>TotalCount</c> рахувався по ВСІХ проєктах системи — тобто
    /// користувач з грантом на один проєкт бачив загальну кількість документів
    /// у чужих, — і сторінка віддавала менше за <c>page.Limit</c> видимих
    /// елементів, поки <c>NextCursor</c> вказував далі в НЕфільтрованій
    /// послідовності: «N з TotalCount» водночас неправильне й небезпечне.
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
    /// Межі читача — ТІ САМІ, що у <see cref="ListAsync"/> (пари схованого, надання учасника з порахованими межами);
    /// фільтри стану, пошуку тощо не діють.
    /// </param>
    /// <param name="visibleProjectIds">Проєкти з грантом читання — та сама межа, що в <see cref="ListAsync"/>.</param>
    /// <param name="nameQuery">Підрядок імені (без регістру); <c>null</c> — усі.</param>
    /// <param name="limit">Стеля кількості рядків.</param>
    /// <param name="ct">Токен скасування.</param>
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
    /// <param name="filter">Межі читача — ті самі, що у <see cref="ListAsync"/> (власні, надання, звужена роль); інші фільтри не діють.</param>
    /// <param name="visibleProjectIds">Проєкти з грантом читання — та сама межа, що в <see cref="ListAsync"/>.</param>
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
    /// Перевіряє склад за <c>SheetGroupRule</c> (ФВ-3.2).
    /// </summary>
    /// <returns>Порожній перелік — склад коректний.</returns>
    public Task<IReadOnlyList<CompositionViolation>> ValidateCompositionAsync(
        int templateVersionId, IReadOnlyList<int> sheetDefIds, CancellationToken ct);

    /// <summary>
    /// Усі правила складу версії, без перевірки конкретного вибору
    /// (директива "live-попередження про порушення SheetGroupRule").
    /// </summary>
    public Task<IReadOnlyList<SheetGroupRuleSummary>> GetGroupRulesAsync(
        int templateVersionId, CancellationToken ct);

    /// <summary>Наступний вільний бізнес-ключ у межах проєкту.</summary>
    public Task<string> NextBusinessKeyAsync(int projectId, int templateVersionId, CancellationToken ct);

    /// <summary>
    /// ✎ B74 P3 (D-576): наступний вільний ключ документа в багатошаблонному проєкті — <c>{код шаблону}-P{проєкт}-{номер}</c>;
    /// нумерація на пару проєкт × шаблон, номер лише зростає.
    /// </summary>
    public Task<string> NextTemplateBusinessKeyAsync(int projectId, string templateCode, CancellationToken ct)
        => throw new NotSupportedException("Ключ із кодом шаблону (B74) не реалізовано цим сховищем.");

    /// <summary>Чи входить аркуш у СКЛАД цього документа.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Питає `doc.DocumentSheet` (склад, зафіксований при створенні
    /// документа), а не `wf.ApprovalState` (історію подань): аркуш, який іще
    /// НІКОЛИ не подавали, не має рядка стану, і саме тому подання
    /// неіснуючого аркуша минуло без жодної відмови — перевіряти було
    /// нічим (директива №09 §6.4, `S-17`).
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

    /// <summary>Усі аркуші, що входять у склад документа (RC15, P2-A).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатори аркушів складу; порожньо — документа немає або складу немає.</returns>
    /// <remarks>
    /// ⚠ Склад (`doc.DocumentSheet`), а не `wf.ApprovalState`: аркуш, якого ще ніколи не подавали, рядка стану
    /// не має, тож «усі аркуші подані» за самими станами не визначити. Видимості читача тут немає — повертається
    /// рішення про склад для внутрішньої перевірки, а не перелік для показу.
    /// </remarks>
    public Task<IReadOnlyList<int>> GetIncludedSheetIdsAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ integ-calc-trigger-batch (D-118, пакет): <see cref="GetIncludedSheetIdsAsync"/> для багатьох документів одним
    /// зверненням. Ключ є для кожного запитаного документа (порожньо — складу немає).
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
    /// ⚠ Окремий метод, а не <see cref="FindAsync"/>: подання і затвердження
    /// потребують РІВНО проєкту — щоб знайти зрізи звітності за той самий
    /// період (<c>H-23b</c>). Тягнути заради одного числа склад аркушів і їхні
    /// стани означало б платити трьома запитами за той, що читає одну колонку.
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
    /// ⛔ Заведений тому, що <c>SubmissionSnapshot.TemplateVersionId</c>
    /// писався НУЛЕМ (директива №09 `W8` п.5): іммутабельний зріз подання —
    /// це відповідь на питання «за якою структурою це подавали», і без версії
    /// він на нього не відповідає. Нуль при цьому не помітний нізвідки: він
    /// виглядає як значення, і виявиться неправдою лише тоді, коли зріз
    /// знадобиться — тобто через рік, при звірці.
    ///
    /// ⚠ Один запит через ланцюг документ → проєкт: версія живе на ПРОЄКТІ,
    /// а не на документі (той самий ланцюг, що в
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
    /// ✎ D-6: <see cref="GetWorkflowModeForPeriodAsync"/> для КІЛЬКОХ періодів (місяці річного аркуша) — одним запитом;
    /// типова реалізація (двійники в тестах) — цикл поштучних.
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
    /// ⛔ `V-11`: версія документа — це версія його проєкту (документ власної
    /// версії не зберігає; <see cref="GetTemplateVersionIdAsync"/> і
    /// <c>RowStore</c> читають її з проєкту). Тому створення документа бере
    /// версію ЗВІДСИ, а не з тіла запиту.
    /// </remarks>
    public Task<int?> FindProjectTemplateVersionIdAsync(int projectId, CancellationToken ct);

    /// <summary>B74 PT01: шаблон версії з рядка <c>cfg.TemplateVersion</c>; <c>null</c> — версії немає.</summary>
    /// <remarks>
    /// ⚠ Саме рядок версії, а не сутність шаблону з іншого шляху: <c>doc.Document.TemplateId</c> і шкала тримаються
    /// FK на ту саму пару (версія, шаблон), тож джерело істини одне.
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
    /// ⛔ F-11: створення документа не питало стану проєкту взагалі, і
    /// <c>POST /documents</c> в АРХІВОВАНОМУ проєкті відповідав <c>201</c>.
    /// Окремий вузький запит, а не сутність проєкту: створенню потрібне одне
    /// поле, а <c>IPeriodStore.FindProjectAsync</c> тягне ще й усі періоди.
    /// </remarks>
    public Task<Domain.Enums.ProjectStatus?> FindProjectStatusAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// Фіксує зміну документа: <c>ModifiedAt</c> і <c>ModifiedByUserId</c>.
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
    /// ⚠ Виконується одразу (<c>ExecuteUpdateAsync</c>), а не на
    /// <c>SaveChangesAsync</c> (L6-13: тут доти стояло «зберігає не сам»).
    /// Тим самим комітом, що й зміна, «дотик» лягає лише тоді, коли викликач
    /// кличе його всередині своєї транзакції
    /// (<c>IUnitOfWork.ExecuteInTransactionAsync</c>, як <c>PatchCellsHandler</c>);
    /// поза нею — автокоміт.
    /// </remarks>
    public Task TouchAsync(long documentId, int userId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// ✎ D-118 / D-603 (пакетний запис комірок): <see cref="TouchAsync"/> для кількох документів — одним оператором.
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

/// <summary>Період, за який показувати стан аркушів; <c>null</c> — не показувати.</summary>
/// <param name="Value">Ключ періоду.</param>
public readonly record struct PeriodKeyFilter(int? Value);

/// <summary>✎ P-1129-ACCESS (3b, AC-7): ліміт документів шаблону на проєкт досягнуто.</summary>
/// <param name="Limit">Ліміт (<c>MaxDocumentsPerProject</c>, або 1 за булевим B151).</param>
/// <param name="ExistingDocumentIds">Наявні документи шаблону в проєкті (не більше ліміту, за зростанням Id).</param>
public sealed record TemplateLimitBlock(int Limit, IReadOnlyList<long> ExistingDocumentIds);
