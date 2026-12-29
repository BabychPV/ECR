namespace Ecr.Domain.Errors;

/// <summary>
/// Каталог кодів помилок. Код **стабільний**: клієнт і тести покладаються на
/// нього, тому текст змінювати можна, код — ні.
/// </summary>
/// <remarks>
/// ⛔ Каталог живе в <c>Ecr.Domain</c>, а не в <c>Ecr.Api</c>, і саме тому
/// доступний усім шарам. Доки він лежав під API, <c>Ecr.Application</c> і
/// <c>Ecr.Domain</c> не могли на нього послатися (залежності йдуть лише
/// всередину) — і писали коди рядковими літералами повз каталог. Чотири коди
/// (<c>ECR-INT-0404</c>, <c>ECR-PRJ-0422</c>, <c>ECR-RPT-0404</c>,
/// <c>ECR-RPT-0409</c>) так і з'явилися: у каталозі їх не було, друкарську
/// помилку в них не спіймав би ніхто.
///
/// ⚠ Перша літера родини (<c>ECR-<b>ROW</b>-…</c>) — це маршрут на клієнті, а
/// не оздоба. Помилка облікового запису з родиною <c>ROW</c> потрапляла б у
/// обробку помилок рядка сітки. Родину підбирають за **суб'єктом відмови**, а
/// не за схожістю тексту.
///
/// ⚠ Кількість кодів — **наслідок**, а не ціль. «Каталог закритий на N кодах»
/// у цьому файлі не пишеться: числом опікується сторож
/// <c>ContractIntegrityTests</c>, який звіряє те, що кидається в <c>src/</c>,
/// з таблицею <c>02-contracts.md</c> §7 в обидва боки.
/// </remarks>
public static class ErrorCodes
{
    // Автентифікація і доступ
    public const string Unauthorized = "ECR-AUTH-0401";
    public const string Forbidden = "ECR-AUTH-0403";
    public const string AccountLocked = "ECR-AUTH-0423";

    /// <summary>
    /// Вичерпано межу спроб входу з однієї адреси (<c>S-10</c>,
    /// <c>LoginRateLimiting</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Заведений замість запозиченого <see cref="AccountLocked"/>, і це не
    /// косметика. Обмежувач частоти відповідав кодом «обліковку заблоковано»,
    /// а заголовок із каталогу (<c>err.ECR-AUTH-0423</c> — «The account is
    /// locked.») стверджував те саме — при тому що НІЯКОЇ обліковки ніхто не
    /// блокував, і блокувати не міг: межа ріже за АДРЕСОЮ, ще до того, як
    /// стане відомо, чи існує назване ім'я взагалі. Наслідок не в тексті:
    /// користувач дзвонить у підтримку через блокування, якого немає, а
    /// адміністратор «розблоковує» обліковку, яка не заблокована.
    ///
    /// ⚠ Суб'єкт відмови різний, і саме тому коди різні. <c>0423</c> —
    /// ОБЛІКОВКА, зачинена політикою невдалих спроб (<c>ФВ-6.4a</c>); минає
    /// розблокуванням або строком блокування. <c>0429</c> — АДРЕСА, що
    /// вичерпала хвилинну межу; минає сама, і скільки чекати, сказано в
    /// <c>Retry-After</c>. Дія користувача в цих двох станах різна, тож
    /// один код на обидва позбавляв би його єдиної підказки, що робити.
    ///
    /// ⚠ Цифри коду — наш HTTP-статус (<c>ECR-&lt;ДОМЕН&gt;-&lt;HTTP&gt;</c>),
    /// і 429 тут читається так само, як 423 поруч.
    /// </remarks>
    public const string TooManyLoginAttempts = "ECR-AUTH-0429";

    public const string AccessDenied = "ECR-ACCS-0403";

    /// <summary>Користувача або ролі не існує (<c>ECR-SEC-0404</c>).</summary>
    /// <remarks>
    /// ⚠ Родина <c>SEC</c>, а не <c>AUTH</c>: <c>AUTH</c> відповідає на «хто
    /// ви», а тут суб'єкт відмови — запис каталогу безпеки, якого немає.
    /// </remarks>
    public const string SecurityPrincipalNotFound = "ECR-SEC-0404";

    /// <summary>
    /// Роль із таким кодом уже існує (<c>UQ_Role</c>, integration-pending
    /// фікс необробленого <c>500</c> на дублікаті коду ролі).
    /// </summary>
    /// <remarks>
    /// ⛔ До цього коду не було зовсім: <c>CreateRoleHandler</c> не мав
    /// перевірки коду, і другий запис тим самим кодом падав на
    /// <c>UQ_Role</c> НЕОБРОБЛЕНИМ <c>DbUpdateException</c> аж до
    /// <c>ExceptionHandlingMiddleware</c> — модалка збереження не показувала
    /// НІЧОГО, ні тосту, ні помилки поля.
    /// </remarks>
    public const string SecurityConflict = "ECR-SEC-0409";

    /// <summary>Дані облікового запису не проходять перевірку.</summary>
    /// <remarks>
    /// ⛔ Заведений замість запозиченого <c>ECR-ROW-0422</c>. <c>ROW</c> — це
    /// родина помилок **рядка таблиці документа**: клієнт маршрутизує за
    /// кодом, і відмова «немає пошти — вмикати алерти немає куди» приходила в
    /// обробник помилок сітки, де для неї немає ні місця, ні тексту.
    /// </remarks>
    public const string UserInvalid = "ECR-USR-0422";

    /// <summary>Обліковий запис із таким іменем уже існує (<c>ECR-USR-0409</c>).</summary>
    /// <remarks>
    /// ⛔ Заведений замість запозиченого <c>ECR-ROW-0409</c> (<c>P-25</c>,
    /// рядок 3) — та сама підміна, що й у <see cref="UserInvalid"/>: дублікат
    /// ОБЛІКОВОГО ЗАПИСУ приходив клієнтові як дублікат <c>RowKey</c> у
    /// таблиці документа. Форма створення користувача не має ні сітки, ні
    /// обробника її помилок, тому відмова доїжджала в нікуди.
    /// </remarks>
    public const string UserDuplicate = "ECR-USR-0409";

    /// <summary>Параметр самого запиту не проходить перевірку (<c>ECR-REQ-0422</c>).</summary>
    /// <remarks>
    /// ⛔ Заведений замість запозиченого <c>ECR-CELL-0422</c> (<c>P-25</c>,
    /// рядок 1). Хибний <c>limit</c> у переліку ПРОЄКТІВ приходив клієнтові як
    /// помилка валідації комірки — у обробник помилок сітки документа, якої на
    /// тому екрані немає взагалі.
    ///
    /// ⚠ Суб'єкт відмови — сам запит (розмір сторінки, межі вікна аудиту), а
    /// не дані, які він мав повернути. Тому не <c>ECR-CFG-0422</c>: той
    /// описує помилку ВВЕДЕНОГО значення (код, <c>RowKey</c>), а тут людина
    /// нічого не вводила — параметр склав клієнт.
    /// </remarks>
    public const string RequestInvalid = "ECR-REQ-0422";

    /// <summary>Користувач вичерпав межу частоти запитів (<c>ECR-REQ-0429</c>, пошук BE-19).</summary>
    /// <remarks>
    /// ⚠ Не <see cref="TooManyLoginAttempts"/>: той про АДРЕСУ й вхід, а тут —
    /// автентифікований користувач і його власні запити; минає сама, строк — у <c>Retry-After</c>.
    /// </remarks>
    public const string TooManyRequests = "ECR-REQ-0429";

    // Шаблони і схема
    public const string TemplateNotFound = "ECR-TMPL-0404";
    public const string TemplateFrozen = "ECR-TMPL-0409";
    public const string TemplateInvalid = "ECR-TMPL-0422";
    public const string FormulaCycle = "ECR-TMPL-4221";
    public const string ReferenceUnresolved = "ECR-TMPL-4222";
    public const string UnitMismatch = "ECR-TMPL-4223";

    /// <summary>Правила однієї області дії з різними рівнями (ФВ-5.10).</summary>
    public const string RuleConflict = "ECR-TMPL-4224";

    /// <summary>Обов'язкова колонка без правила і без формули (ФВ-5.11).</summary>
    public const string RequiredNotCovered = "ECR-TMPL-4225";

    /// <summary>
    /// Обчислювана колонка без джерела значення: ні формули шаблону, ні
    /// прив'язки методології (<c>cfg.CalculationBinding</c>).
    /// </summary>
    public const string CalculatedWithoutSource = "ECR-TMPL-4226";

    /// <summary>
    /// Обчислення прив'язується до колонки, яка НЕ обчислювана: формула
    /// шаблону або вихід методології на колонці ручного вводу.
    /// </summary>
    /// <remarks>
    /// ⛔ Дзеркало до <c>ECR-TMPL-4226</c> («обчислювана колонка без джерела»):
    /// там тип колонки обіцяє обчислення, а обчислювати нічим; тут навпаки —
    /// обчислення є, а тип колонки його не оголошує. Наслідок другого гірший
    /// за перший: <c>ColumnDef.IsComputed</c> хибний, тож
    /// <c>EditRules.CanEdit</c> ПУСКАЄ оператора в комірку. Він уводить число,
    /// бачить його на екрані — і найближчий перерахунок мовчки кладе туди
    /// своє. Ні помилки, ні попередження; єдиний слід — рядок аудиту з
    /// автором «система».
    ///
    /// ⚠ Номер 4227, а не 4226: 4226 зайнятий дзеркальною перевіркою
    /// публікації — два коди на два різні стани, бо й виправлення в них різні
    /// (тут — тип колонки чи саме обчислення, там — відсутнє джерело).
    /// </remarks>
    public const string ComputationOnManualColumn = "ECR-TMPL-4227";

    /// <summary>
    /// Фіксована таблиця (<c>TableRowMode.Fixed</c>) без жодного живого
    /// <c>RowDef</c> (директива 2026-09-25, живий перегляд стенду).
    /// </summary>
    /// <remarks>
    /// ⛔ Знайдено живим переглядом стенду: шаблон версії 1, 92 таблиці, 0
    /// <c>RowDef</c> — нові документи з такого шаблону створювалися БЕЗ
    /// РЯДКІВ у фіксованих таблицях. Наслідок мовчазний: таблиця не порожня
    /// через відсутність даних, вона порожня СТРУКТУРНО, і оператор не може
    /// в неї нічого ввести — рядків, куди можна писати, просто немає, а
    /// причина ніде не написана.
    ///
    /// ⚠ Перевірка звужена до <c>RowMode.Fixed</c> і НЕ чіпає <c>Mixed</c>:
    /// у <c>Mixed</c> рядки може додати користувач (<c>TableDef.
    /// AllowsDynamicRows</c>), тож нуль рядків на момент публікації — це
    /// стартовий стан таблиці, яку заповнюють з нуля, а не дефект. Лише
    /// <c>Fixed</c> обіцяє «рядки визначені в шаблоні» (див. коментар
    /// <c>TableRowMode.Fixed</c>) і не має ІНШОГО способу отримати рядок:
    /// <c>TableDef.AddRow</c> сам забороняє додавання рядків, коли
    /// <c>RowMode == Dynamic</c>, а для <c>Fixed</c> рядок можна завести лише
    /// в чернетці ДО публікації — після неї шлях один: RowDef має бути вже
    /// там.
    /// </remarks>
    public const string FixedTableWithoutRows = "ECR-TMPL-4228";

    /// <summary>
    /// Дерево груп заголовків колонок некоректне: глибина понад 3, цикл, батько з іншої таблиці, дубль коду або
    /// колонки групи не суміжні за <c>Ordinal</c> (презентаційний шар, 422).
    /// </summary>
    public const string HeaderGroupInvalid = "ECR-TMPL-4229";

    /// <summary>
    /// <c>Breaking</c>-зміна у версії з документами (ФВ-7.4).
    /// </summary>
    /// <remarks>
    /// ⛔ Відмова ОПЕРАЦІЇ, а не попередження — так сказано у ФВ-7.4 дослівно.
    /// Доки цей код не кидав ніхто, <c>ChangeClassifier</c> розрізняв
    /// <c>Breaking</c> і <c>Guarded</c> лише для діагностики версій, а
    /// <c>PatchPresentationHandler</c> відповідав на будь-яку структурну зміну
    /// одним <see cref="TemplateFrozen"/>. Тобто перейменування <c>Code</c>
    /// колонки на версії з тисячею документів і перестановка колонок місцями
    /// поверталися клієнтові однаково — а це різниця між «зробіть це клоном» і
    /// «цього не можна зробити взагалі».
    ///
    /// ⚠ Відрізняється від <see cref="TemplateFrozen"/> суб'єктом: там
    /// заборона тримається СТАНОМ версії (ФВ-7.1, опублікована — незмінна),
    /// тут — наявністю ДОКУМЕНТІВ на ній. Перша знімається клонуванням, друга
    /// не знімається нічим.
    /// </remarks>
    public const string BreakingChange = "ECR-SCHM-0409";

    /// <summary>
    /// <c>Guarded</c>-зміна без стратегії міграції.
    /// </summary>
    /// <remarks>
    /// ⚠ Дані лишаються на місці, змінюється їхнє ТЛУМАЧЕННЯ: тип, точність,
    /// одиниця, довідник, обов'язковість (<c>ChangeClassifier.GuardedFields</c>).
    /// Тому це <c>422</c>, а не <c>409</c>: операція не суперечить стану,
    /// вона неповна — бракує стратегії міграції наявних значень (ФВ-7.5).
    /// </remarks>
    public const string GuardedChangeWithoutStrategy = "ECR-SCHM-0422";

    // Документи, рядки, комірки
    public const string DocumentNotFound = "ECR-DOC-0404";
    public const string DocumentSubmitted = "ECR-DOC-0409";

    /// <summary>
    /// Аркуш зараз зайнятий: блокування «документ × аркуш × період» не взято за
    /// відведений час (<c>ECR-DOC-4091</c>, <c>SheetEditGate</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Окремий код, а не <see cref="DocumentSubmitted"/>: той каже «аркуш
    /// подано, потрібен Reopen», тобто стан, який повтором не минає. Тут —
    /// навпаки: подання (або правка) ще триває, і той самий запит за мить
    /// пройде. Клієнт, що розрізняє відмови за кодом, мусить бачити різницю.
    /// </remarks>
    public const string SheetBusy = "ECR-DOC-4091";

    public const string DocumentCompositionInvalid = "ECR-DOC-0422";
    public const string RowNotFound = "ECR-ROW-0404";
    public const string RowDuplicate = "ECR-ROW-0409";
    public const string CellConflict = "ECR-CELL-0409";
    public const string CellInvalid = "ECR-CELL-0422";
    public const string CellComputed = "ECR-CELL-4221";

    /// <summary>
    /// Значення поза межами реєстру або дії дозволу.
    /// </summary>
    /// <remarks>
    /// ⚠ Заброньований: обидва сценарії наразі закриті іншими кодами —
    /// довідникові межі перевіряє <c>ColumnDef.ValidateValue</c>
    /// (<see cref="CellInvalid"/>), а вихід за вікно дозволу приходить як
    /// <see cref="AccessDenied"/> з <c>EditDenyReason.OutsidePermitWindow</c>.
    /// </remarks>
    public const string CellOutOfRange = "ECR-CELL-4222";

    /// <summary>
    /// Комірка <c>Lookup</c> посилається на запис довідника, якого не існує.
    /// </summary>
    /// <remarks>
    /// ⛔ Директива registry-lookup, PR A2. До <c>FK_CellValue_Entry</c>
    /// (`Q-222`, `Q-316`) таке значення мовчки записувалось; після — база
    /// відхиляє його сирим порушенням зовнішнього ключа (`500`, без коду й
    /// тексту, зрозумілого користувачу). Перевірка ТУТ (<c>PatchCellsHandler</c>,
    /// до збереження) дає ту саму чисту бізнес-помилку, що інші структурні
    /// відмови комірки — окремий код, не <see cref="CellInvalid"/>, з тієї
    /// самої причини, що обов'язкові вхідні колонки методології (`ECR-CALC-0437`)
    /// не діляться кодом зі звичайною помилкою формату: інакше користувач
    /// шукав би причину не там.
    ///
    /// ⚠ Тим самим кодом відмовляє й комірка <c>Unit</c> з неіснуючою
    /// одиницею (B-02, <c>FK_CellValue_Unit</c> → раніше <c>500</c>): суб'єкт
    /// той самий — посилання на запис, якого немає; ЯКИЙ саме запис — каже
    /// <c>messageKey</c> (<c>missingEntry</c> / <c>missingUnit</c>).
    /// </remarks>
    public const string CellRegistryEntryMissing = "ECR-CELL-4223";

    /// <summary>
    /// Запит <c>PATCH …/tables/{id}/cell-styles</c> (користувацька заливка/колір
    /// тексту/жирність комірок) має неприйнятну форму.
    /// </summary>
    /// <remarks>
    /// ⚠ Окремий код, а не <see cref="CellInvalid"/>: суб'єкт відмови — не ЗНАЧЕННЯ
    /// комірки, а її ОФОРМЛЕННЯ (воно не є даними й не пише в журнал значень).
    /// Причина — у <c>messageKey</c>: <c>invalidColor</c> (не <c>#rrggbb</c>),
    /// <c>tooManyItems</c> (понад ліміт запиту), <c>duplicateCell</c>,
    /// <c>unknownCell</c> (комірки немає в зрізі), <c>emptyChange</c>.
    /// Недоступність/нерозкриття документа — наявні <c>ECR-DOC-0404</c> і доступ.
    /// </remarks>
    public const string CellStyleInvalid = "ECR-CELL-4224";

    /// <summary>
    /// Feature (j), human 08.11: a single value written into a month shared by two permits of the row (the permit changed
    /// mid-month) — the month must be split between the permits (<c>PUT …/permit-history/splits</c>), never one value.
    /// </summary>
    /// <remarks>
    /// Grid save (j3) and Excel import alike; calculated values are never split. <c>messageKey</c>
    /// <c>err.ECR-CELL-4225.splitRequired</c> names the row, the month and both permits; <c>cells</c> marks the cells.
    /// </remarks>
    public const string CellSplitRequired = "ECR-CELL-4225";

    /// <summary>
    /// Код у <c>PATCH …/documents/{id}/header</c> не відповідає жодному полю
    /// шапки версії шаблону цього документа.
    /// </summary>
    /// <remarks>
    /// ⚠ Окрема родина <c>HDR</c>, а не запозичений <see cref="CellInvalid"/>
    /// чи <see cref="TemplateNotFound"/>: суб'єкт відмови — поле шапки
    /// ДОКУМЕНТА, інший маршрут на клієнті, ніж коміркова сітка чи адмін
    /// структури шаблону.
    /// </remarks>
    public const string HeaderFieldNotFound = "ECR-HDR-0404";

    /// <summary>Значення поля шапки документа не відповідає типу чи обов'язковості.</summary>
    public const string HeaderValueInvalid = "ECR-HDR-0422";

    /// <summary>
    /// Поле шапки типу <c>Lookup</c> посилається на запис довідника, який не можна обрати:
    /// запис чужого довідника, видалений, вимкнений або такий, що не чинний жодного дня
    /// звітного вікна документа.
    /// </summary>
    /// <remarks>
    /// ⛔ PS-P1D (D-11). Дзеркало <see cref="CellRegistryEntryMissing"/> для шапки: комірка відхиляє такий
    /// запис з <c>C7</c>, а шапка приймала будь-який існуючий (дозвіл <c>Permit</c> із закінченим строком).
    /// Окремий код, а не <see cref="HeaderValueInvalid"/>: суб'єкт — не тип чи обов'язковість значення,
    /// а ВИБІР запису; ЯКА саме причина — каже <c>messageKey</c>.
    /// </remarks>
    public const string HeaderEntryNotUsable = "ECR-HDR-4223";

    // Періоди і проєкти
    public const string PeriodClosed = "ECR-PRD-0409";
    public const string PeriodOutOfProject = "ECR-PRD-0422";

    /// <summary>Періоду з таким ключем у проєкті немає (<c>ECR-PRD-0404</c>).</summary>
    public const string PeriodNotFound = "ECR-PRD-0404";

    public const string ReopenBlockedByPeriod = "ECR-PRD-4223";

    /// <summary><c>Sequence</c> поза діапазоном <c>1…12</c> (ФВ-1.5a, <c>D-108</c>).</summary>
    public const string PeriodSequenceOutOfRange = "ECR-PRD-4224";

    /// <summary>
    /// Політика періодів: пільговий строк довший за жорстке закриття, або
    /// річний пільговий строк від'ємний (T6/#37, <c>ECR-PRD-4225</c>).
    /// </summary>
    public const string PeriodPolicyOrderInvalid = "ECR-PRD-4225";

    /// <summary>Політика періодів із таким кодом уже існує (<c>UQ_PeriodPolicy</c>, T6/#37).</summary>
    public const string PeriodPolicyDuplicate = "ECR-PRD-4091";

    /// <summary>Активація проєкту, який уже не чернетка або не має періодів (<c>A7-25</c>).</summary>
    public const string ProjectActivationInvalid = "ECR-PRJ-0422";

    /// <summary>Проєкту з таким ідентифікатором не існує (<c>ECR-PRJ-0404</c>).</summary>
    /// <remarks>
    /// ⛔ Заведений замість ДВОХ запозичених (<c>P-25</c>, рядки 2 і 4).
    /// Перший — <see cref="RowNotFound"/>: <c>ROW</c> означає рядок таблиці
    /// документа, і «проєкту немає» приходило в обробник помилок сітки.
    /// Другий гірший — <see cref="PeriodOutOfProject"/>, у якому цифри коду
    /// кажуть <c>422</c>, а <c>NotFoundException</c> віддає <c>404</c>: код
    /// суперечив сам собі, і клієнт, який розбирає HTTP із коду, читав із
    /// відповіді два різні статуси.
    ///
    /// ⚠ Не <see cref="PeriodNotFound"/>: суб'єкт відмови — проєкт, а не
    /// період у ньому. Обидва трапляються в одному обробнику
    /// (<c>ReopenPeriodHandler</c>), і однаковий код на них позбавив би
    /// користувача єдиної підказки, ЩО саме він назвав неправильно.
    /// </remarks>
    public const string ProjectNotFound = "ECR-PRJ-0404";

    /// <summary>
    /// Проєкт із таким кодом уже існує (<c>UQ_Project_Code</c>,
    /// integration-pending фікс необробленого <c>500</c> на дублікаті коду
    /// проєкту).
    /// </summary>
    /// <remarks>
    /// ⛔ <c>CreateProjectHandler</c> не мав перевірки коду взагалі: другий
    /// запит тим самим кодом падав на <c>UQ_Project_Code</c> НЕОБРОБЛЕНИМ
    /// <c>DbUpdateException</c> — клієнт бачив загальний тост «внутрішня
    /// помилка», модалка лишалася відкритою без жодної підказки, що код
    /// зайнятий.
    /// </remarks>
    public const string ProjectDuplicate = "ECR-PRJ-0409";

    /// <summary>
    /// Код або ключ рядка не відповідає шаблону.
    /// </summary>
    /// <remarks>
    /// ⚠ Це помилка ВВЕДЕННЯ, а не збою. Доки значеннєві об'єкти кидали
    /// <c>ArgumentException</c>, конвеєр не впізнавав її і відповідав
    /// <c>500</c> «Внутрішня помилка»: користувач, який набрав природну
    /// форму коду з дефісом, бачив аварію сервера замість пояснення.
    /// </remarks>
    public const string InvalidCode = "ECR-CFG-0422";

    /// <summary>
    /// Часовий пояс проєкту не є відомим ідентифікатором IANA
    /// (<c>ECR-CFG-4221</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Окремий код, а не <see cref="InvalidCode"/>. Форма створення проєкту
    /// має ОБИДВА поля — код і пояс, — і на обидва сервер відповідав однаковим
    /// <c>ECR-CFG-0422</c>. Клієнт маршрутизує за кодом, тому підсвітити
    /// правильне поле він не міг: «Код «NORD-2026» недопустимий» і «поясу
    /// «Central Asia Standard Time» не існує» приходили як та сама відмова.
    ///
    /// ⚠ Один код на всі три причини (порожньо, невідомий ідентифікатор,
    /// Windows-ідентифікатор замість IANA) — навмисно: клієнт підсвічує ПОЛЕ,
    /// а яка саме з трьох причин — сказано текстом. Три коди на одне поле
    /// змусили б клієнт знати їх усі, щоб зробити те саме.
    /// </remarks>
    public const string ProjectTimeZoneNotIana = "ECR-CFG-4221";

    // Реєстри і одиниці
    public const string RegistryEntryNotFound = "ECR-REG-0404";
    public const string RegistryEntryInUse = "ECR-REG-0409";
    public const string RegistrySwitchInOpenPeriod = "ECR-REG-0422";

    /// <summary>
    /// Довідник із таким кодом уже є (<c>ECR-REG-4091</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ <c>4091</c>, а не <c>0409</c>: той код уже зайнятий
    /// <see cref="RegistryEntryInUse"/>, і два стани під одним кодом означали
    /// б, що «цей довідник уже є» неможливо відрізнити від «цей запис
    /// видалити не можна» — форма, як у колишнього
    /// <c>ECR-RPT-4091</c> (прибраний разом із конструктором звітів, P-1124-3).
    /// </remarks>
    public const string RegistryDefDuplicate = "ECR-REG-4091";

    /// <summary>
    /// Конфлікт складеного ключа довідника (<c>ECR-REG-4092</c>, FEATURE-REGISTRY-TABLES §7.2,
    /// <c>D-151</c>): інший живий запис уже має ті самі значення полів ключа — для
    /// темпорального довідника в перетинному вікні чинності.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>4092</c>, а не <c>0409</c>/<c>4091</c>: ті коди вже означають «запис використано» і
    /// «довідник із таким кодом уже є». Випадок називає <c>messageKey</c>: <c>keyTaken</c>,
    /// <c>keyWindowOverlap</c> (крок RT-10a), далі гонка, файл і пакет (RT-10b, RT-11).
    /// </remarks>
    public const string RegistryKeyConflict = "ECR-REG-4092";

    /// <summary>
    /// Запис довідника змінено іншим після читання (<c>ECR-REG-4093</c>, FEATURE-REGISTRY-TABLES §7.2,
    /// <c>D-166</c>): <c>baseVersion</c> рядка не збігся з його <c>PeriodStart</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ У пакеті (RT-14) — помилка рядка <c>entryChanged</c>, не виняток: пакет завжди 200.
    /// Випадки прев'ю імпорту й профілю (<c>importPreviewStale</c>, <c>profileChanged</c>) — RT-18.
    /// </remarks>
    public const string RegistryEntryChanged = "ECR-REG-4093";

    /// <summary>
    /// Конверсія одиниць неможлива. ⚠ Не лише різні розмірності: тим самим кодом
    /// відмовляє й множник ≤ 0 на заведенні та зміні одиниці; випадок — у <c>messageKey</c>.
    /// </summary>
    public const string UnitDimensionMismatch = "ECR-UOM-0422";

    /// <summary>Одиниці з таким кодом немає в довіднику (<c>ECR-UOM-0404</c>).</summary>
    public const string UnitNotFound = "ECR-UOM-0404";

    /// <summary>
    /// На одиницю посилаються — вона не видаляється; перелік залежних у
    /// <c>details.references</c> (<c>ECR-UOM-0409</c>, директива №15 BE-15).
    /// </summary>
    public const string UnitInUse = "ECR-UOM-0409";

    /// <summary>Розмірності з таким ідентифікатором немає (<c>ECR-UOM-4041</c>).</summary>
    public const string UnitDimensionNotFound = "ECR-UOM-4041";

    /// <summary>Одиниця з таким кодом уже є (<c>ECR-UOM-4091</c>).</summary>
    /// <remarks>
    /// ⚠ §7 контракту дає цьому коду 422, хоча цифри кажуть 409 (як у
    /// <see cref="RegistryDefDuplicate"/>). Статус не змінено — лише заведено
    /// код у каталог; розбіжність названа окремо.
    /// </remarks>
    public const string UnitCodeTaken = "ECR-UOM-4091";

    /// <summary>
    /// Контекстний коефіцієнт у <c>uom.Conversion</c> (ФВ-16.5).
    /// </summary>
    /// <remarks>
    /// Заборону тримає CHECK <c>CK_Conv_SameDimension</c>; відмову БД у 422 з цим
    /// кодом перетворює <c>ExceptionHandlingMiddleware</c> (AN-13).
    /// </remarks>
    public const string UnitContextualCoefficient = "ECR-UOM-4221";

    // B80 N5: вплив правки документа-джерела на залежні документи

    /// <summary>
    /// B80 N5 (D-554): дія над документом-джерелом (затвердження, повернення із затвердженого) зачіпає затверджені місяці
    /// залежних документів, а підтвердження немає чи воно на застарілий вплив — <c>409</c>.
    /// <c>err.ECR-SRC-0409.impactConfirmationRequired</c> | <c>err.ECR-SRC-0409.impactChanged</c>.
    /// </summary>
    public const string SourceImpactConflict = "ECR-SRC-0409";

    /// <summary>
    /// B80 N5 (D-554): політика зв'язки забороняє дію (<c>err.ECR-SRC-0422.sourceImpactBlocked</c>, <c>Block</c>) або
    /// підтвердженню бракує причини (<c>err.ECR-SRC-0422.impactReasonRequired</c>, <c>ConfirmWithReason</c>) — <c>422</c>.
    /// </summary>
    public const string SourceImpactRefused = "ECR-SRC-0422";

    // Розрахунки

    /// <summary>
    /// Стан методології чи версії не дозволяє дію. ⚠ Не лише чотири очі (D-40):
    /// тим самим кодом відмовляє й видалення версії (BE-25); випадок — у <c>messageKey</c>.
    /// </summary>
    public const string MethodologyConflict = "ECR-CALC-0409";

    /// <summary>
    /// Невалідний запит до методології (<c>ECR-CALC-0422</c>). Кодом відмовляє
    /// не лише публікація без зеленого тесту, тож заголовок нейтральний, а
    /// випадок — у <c>messageKey</c>.
    /// </summary>
    public const string MethodologyInvalid = "ECR-CALC-0422";
    public const string RecalculateClosedPeriod = "ECR-CALC-4221";

    /// <summary>Версії методології не існує (<c>ECR-CALC-0404</c>).</summary>
    public const string MethodologyVersionNotFound = "ECR-CALC-0404";

    /// <summary>
    /// <c>^</c> у діалекті методологій (<c>ECR-CALC-0431</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ У NCalc це побітове XOR, а не піднесення до степеня: <c>2^3 = 1</c>
    /// (виміряно). Формула, яка виглядає як степінь, мовчки рахувала б
    /// інше число, тому оператор відхиляється парсером.
    /// </remarks>
    public const string CaretNotPower = "ECR-CALC-0431";

    /// <summary>
    /// Токен <c>@Arg</c> у виразі, якого немає в оголошеному списку аргументів
    /// формули (<c>ECR-CALC-0432</c>, директива ПК-1 №05 §7, пастка 2).
    /// </summary>
    /// <remarks>
    /// ⛔ Джерело істини про аргументи — <c>FormulaDef.Arguments</c>, а не текст
    /// виразу: збірка підставляє рівно те, що перелічено в <c>;</c>-списку, і
    /// токен поза списком у вираз не потрапляє. У чинній системі це не аварія,
    /// а ЧИСЛО: формула рахується з невизначеним параметром і повертає
    /// правдоподібний результат. Замір корпусу — 38 таких токенів у двох
    /// формулах <c>Flert</c>.
    ///
    /// ⚠ Окремий код, а не <see cref="MethodologyInvalid"/>: у методолога
    /// тут рівно одна правильна дія — дописати токен у список аргументів
    /// формули, — і зводити це до загального «версія не пройшла перевірок»
    /// означало б сховати саме ту відповідь, яка потрібна.
    /// </remarks>
    public const string FormulaArgumentNotDeclared = "ECR-CALC-0432";

    /// <summary>
    /// Функція ярусу <c>Extension</c> у версії з <c>NumericMode = Legacy</c>
    /// (<c>ECR-CALC-0433</c>, <c>02b</c> §8).
    /// </summary>
    /// <remarks>
    /// ⛔ <c>Legacy</c> існує рівно для того, щоб відтворити числа чинного
    /// рушія. <c>Ln</c> і <c>ifs</c> у NCalc 1.3.8 не оголошені (виміряно),
    /// <c>CONVERT</c> і <c>SUBSTANCE</c> — наші власні; формула з ними не
    /// рахувалася чинною системою ніколи, і відтворювати їй нічого. Правильна
    /// дія одна — <c>NumericMode.Strict</c> з нової дати дії.
    /// </remarks>
    public const string ExtensionFunctionInLegacy = "ECR-CALC-0433";

    /// <summary>
    /// Рядок з визначеною методологією має незаповнену обов'язкову вхідну
    /// колонку з <c>Severity = Block</c> (<c>ECR-CALC-0437</c>, директива
    /// «обов'язкові вхідні колонки методології»).
    /// </summary>
    /// <remarks>
    /// ⚠ Номер обраний СВІДОМО не наступним вільним (<c>0434</c>): три сусідні
    /// коди (<c>0434</c>–<c>0436</c>) уже названі в TODO-коментарях
    /// <c>MethodologyPublishChecks.cs</c>/<c>PublishMethodologyHandler.cs</c>
    /// для перевірок публікації, яких ще не написано, — зайняти один із них
    /// зараз означало б зіткнення, щойно ці TODO стануть кодом.
    ///
    /// ⛔ Окремий код від <see cref="CellInvalid"/> (<c>ECR-CELL-0422</c>) і
    /// від <see cref="MethodologyInvalid"/>: тут рівно одна правильна дія —
    /// заповнити названу колонку, — а суб'єкт відмови не комірка й не публікація
    /// версії, а РЯДОК документа з уже визначеною методологією.
    /// </remarks>
    public const string RequiredInputMissing = "ECR-CALC-0437";

    /// <summary>
    /// Аргумент, який формула версії вживає, не відповідає жодній колонці
    /// таблиці, до якої <c>CalculationBinding</c> прив'язує методологію
    /// (<c>ECR-CALC-0438</c>, директива «структурна перевірка аргументів
    /// методології при публікації»).
    /// </summary>
    /// <remarks>
    /// ⛔ Причина, чому це публікаційна перевірка, а не рантайм-подія: збірка
    /// (<c>CalculationInputBuilder</c>) будує один <c>CalculationArgument</c> на
    /// кожну КЛІТИНКУ рядка, іменований кодом її колонки, а
    /// <c>MethodologyEvaluationContext.GetArgument</c> на промах МОВЧКИ
    /// повертав <c>null</c> — без жодного сигналу, де саме зникло значення.
    /// Методологію, перенесену на іншу таблицю, чи колонку, яку перейменували
    /// чи видалили вже ПІСЛЯ того, як формулу написали на її код, це виявляло б
    /// лише на звірці через місяць, а не тут.
    ///
    /// ⚠ Номер — наступний вільний ПІСЛЯ <c>0437</c>, а не <c>0434</c>–<c>0436</c>:
    /// три сусідні коди вже названі в TODO-коментарях
    /// <c>MethodologyPublishChecks.cs</c> для інших перевірок публікації.
    /// </remarks>
    public const string MethodologyArgumentColumnMissing = "ECR-CALC-0438";

    // Робочий процес
    /// <summary>
    /// <c>Submit</c> неможливий. Причину називає <c>messageKey</c>
    /// (<c>SubmitSheetHandler</c>):
    /// <list type="bullet">
    /// <item><c>err.ECR-SUB-4221.orphanedRows</c> — рядки <c>IsOrphaned</c> (ФВ-8.13);</item>
    /// <item><c>err.ECR-SUB-4221.staleMethodologyResults</c> — застарілі
    /// результати прив'язаних методологій (F-05);</item>
    /// <item><c>err.ECR-SUB-4221.neverCalculated</c>, <c>….neverCalculatedNoRight</c>: the month was never calculated;</item>
    /// <item><c>err.ECR-SUB-4221.staleSourceSheet</c>, <c>….staleSources</c>, <c>….staleSourcesNoRight</c>: the sheet reads results of
    /// another sheet that are out of date;</item>
    /// <item><c>err.ECR-SUB-4221.staleSourceMonths</c>, <c>….staleSourceMonthsNoRight</c>: it reads numbers of other months (<c>months</c>)
    /// that are out of date; <c>….staleSourceMonthsHidden</c>: the reader may not see one of them, none is named;</item>
    /// <item><c>err.ECR-SUB-4221.validationBlocked</c> — незакриті блокувальні
    /// помилки валідації аркуша;</item>
    /// <item><c>err.ECR-SUB-4221.hiddenIssues</c> — блокувальні помилки лише в
    /// таблицях чи колонках під забороною читача (S6): знеособлено, без числа
    /// й адреси (<c>HiddenValidationIssues</c>);</item>
    /// <item><c>err.ECR-SUB-4221.hiddenIssuesApprove</c> - approval: everything that stops it is outside what the approver may see;</item>
    /// <item><c>err.ECR-SUB-4221.requiredAddedAfterSubmission</c> - approval: a required column the template got after the submission is
    /// empty;</item>
    /// <item><c>err.ECR-SUB-4221.warningsNeedConfirmation</c> — попередження
    /// валідації без підтвердження подавача (<c>acknowledgeWarnings</c>, ФВ-5.19).</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// ⚠ Один код на три причини, той самий прийом, що
    /// <see cref="MethodologyConflict"/>: суб'єкт відмови той самий —
    /// «Подання неможливе», а ЯКА саме причина, каже <c>messageKey</c>.
    /// </remarks>
    public const string SubmitBlocked = "ECR-SUB-4221";

    // Безпека: симуляція і зміна пароля
    /// <summary>
    /// Спроба запису в сеансі симуляції (<c>SimulationReadOnly</c>, ФВ-6.16a).
    /// </summary>
    /// <remarks>
    /// ⚠ Кидає <c>SimulationReadOnlyMiddleware</c> на будь-який небезпечний
    /// метод під сеансом (V-06), до обробника. Запис комірок, що якимось чином
    /// дійшов би до обробника, і далі відхиляє <c>EditRules</c> як
    /// <see cref="AccessDenied"/> з <c>EditDenyReason.SimulationReadOnly</c>.
    /// </remarks>
    public const string SimulationReadOnly = "ECR-SIM-0403";

    /// <summary>Симуляція самого себе або без причини.</summary>
    public const string SimulationInvalid = "ECR-SIM-0422";

    /// <summary>
    /// Потрібна зміна пароля: доки <c>MustChangePassword</c>, доступні лише
    /// зміна пароля і вихід (ФВ-6.18).
    /// </summary>
    public const string PasswordChangeRequired = "ECR-PWD-0428";

    /// <summary>
    /// Новий пароль не відповідає політиці.
    /// </summary>
    /// <remarks>
    /// ⚠ Окремий код від <see cref="PasswordChangeRequired"/> (`P-01`). До
    /// цього обидва стани — «ще не міняв» і «спробував невдало» — поверталися
    /// як <c>ECR-PWD-0428</c>, і клієнт не міг їх розрізнити: він показував ту
    /// саму форму, не пояснюючи, що саме не так із введеним паролем.
    /// </remarks>
    public const string PasswordPolicyViolated = "ECR-PWD-0422";

    // Імпорт та інтеграція
    public const string ImportStructureMismatch = "ECR-IMP-0422";
    public const string SourceUnavailable = "ECR-INT-0503";
    public const string SourceUnitChanged = "ECR-INT-0422";

    /// <summary>Сутності зовнішнього джерела немає або вона вимкнена (<c>ECR-INT-0404</c>).</summary>
    public const string SourceEntityNotFound = "ECR-INT-0404";

    /// <summary>
    /// Ціль мапінгу (колонка або поле реєстру) не існує (<c>ECR-INT-0405</c>,
    /// Прогалина 1 директиви паритету).
    /// </summary>
    /// <remarks>
    /// ⚠ Один код на обидва види цілі (колонка чи поле реєстру): суб'єкт
    /// відмови той самий — <c>CreateEntityFieldMapHandler</c> отримав
    /// ідентифікатор цілі, за яким у базі нічого немає. Яку саме ціль назвали,
    /// каже текст повідомлення, а не сам код.
    /// </remarks>
    public const string EntityFieldMapTargetNotFound = "ECR-INT-0405";

    /// <summary>
    /// Дія над мапінгом суперечить його стану (<c>ECR-INT-0409</c>,
    /// директива №15, <c>BE-27</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Один код на чотири стани — повторна пауза, відновлення непризупиненого,
    /// приймання одиниці, яка вже оголошена, і видалення мапінгу, за яким уже
    /// зібрано дані. Суб'єкт відмови той самий: мапінг не в тому стані, у
    /// якому дія має сенс, і повторювати запит марно. ЯКИЙ саме стан —
    /// каже <c>messageKey</c>, а не код; клієнт розрізняє їх саме ним.
    ///
    /// ⛔ Родина <c>INT</c> наявна; нової не заводилось (директива №15 §0.4).
    /// Кидається двома шляхами — <c>DomainException</c> із самої сутності
    /// (суфікс <c>-0409</c> мапить <c>ExceptionHandlingMiddleware</c>) і
    /// <c>BusinessRuleException</c> із обробника видалення, якому потрібен
    /// лічильник зібраних точок, а сутність його не знає. Другий шлях має
    /// власний арм — без нього він доїхав би як 422.
    /// </remarks>
    public const string EntityFieldMapStateConflict = "ECR-INT-0409";

    /// <summary>
    /// Джерело відмовило в автентифікації (<c>ECR-INT-0502</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Окремий код від <see cref="SourceUnavailable"/>, і різниця не
    /// косметична: «джерело лежить» минає само, «нас не пускають» — ні. Доки
    /// обидва стани приходили як <c>ECR-INT-0503</c>, збір із неправильними
    /// обліковими даними йшов у наздоганяння і **завершувався успішно** —
    /// неправильно налаштована система не відрізнялася від справної (<c>H-20</c>).
    ///
    /// ⚠ Тип винятку (<c>SourceAuthenticationException</c>) розділяє їх у
    /// коді, цей код — у відповіді й журналі. Одного типу мало: клієнт і
    /// зведення бачать не тип, а код.
    ///
    /// ⛔ Номер — <b>502</b>, а не <c>0401</c>, як пропонував крок. Цифри в
    /// коді означають НАШ статус відповіді (<c>ECR-&lt;ДОМЕН&gt;-&lt;HTTP&gt;</c>),
    /// а не статус, який віддало джерело. <c>0401</c> сказав би клієнтові
    /// «увійдіть», хоча увійшов він давно — не пускають не його, а нас;
    /// заразом цифри розійшлися б зі статусом відповіді, тобто відтворили б
    /// рівно ту суперечність, яку прибрав <c>D2-49</c>.
    ///
    /// ⚠ І не <c>0503</c>: 503 обіцяє «спробуйте пізніше», а відмова в
    /// автентифікації від повторення не минає — у цьому весь її сенс.
    /// </remarks>
    public const string SourceAuthenticationRefused = "ECR-INT-0502";

    // Фонові задачі
    /// <summary>Фонової задачі з таким ідентифікатором немає (<c>ECR-JOB-0404</c>).</summary>
    public const string JobNotFound = "ECR-JOB-0404";

    /// <summary>
    /// Стан черги чи розкладу не дозволяє дію (<c>ECR-JOB-0409</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Код роками кидався сирим літералом у шести обробниках і в каталозі
    /// не був — клієнт не міг за ним розгалузитися (<c>ClientErrorCodeTests</c>
    /// червонить код поза каталогом). Один код на кілька станів: ЯКИЙ саме —
    /// каже <c>messageKey</c>. Кидається і <c>BusinessRuleException</c>, і
    /// <c>ConcurrencyConflictException</c>; перший має власний арм у
    /// <c>ExceptionHandlingMiddleware</c>, без якого доїхав би як 422.
    /// </remarks>
    public const string JobStateConflict = "ECR-JOB-0409";

    // Система
    public const string Internal = "ECR-SYS-0500";
    public const string Archiving = "ECR-SYS-0503";

    /// <summary>
    /// Старт зупинено: база чи сервер несумісні зі збіркою (ФВ-7.9,
    /// <c>SchemaValidator</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Код журналу старту, а не відповіді API: виняток кидається до того, як
    /// застосунок почав приймати запити. <c>5031</c> — «сервіс недоступний»,
    /// окремий від архівації (<see cref="Archiving"/>), бо причина й дія інші.
    /// </remarks>
    public const string StartupSchemaIncompatible = "ECR-SYS-5031";

    /// <summary>
    /// Прив'язка методології має більше комірок входу, ніж дозволяє бюджет
    /// прогону (<c>ECR-CALC-4222</c>, ФВ-9.8, <c>D-205</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Окремий код, а не <see cref="MethodologyInvalid"/>: методологія тут
    /// ні до чого — надто великий ОБСЯГ даних прив'язки, і дія інша (перевірити
    /// дані чи правило прив'язки, або підняти <c>Calculations:MaxInputCellsPerBinding</c>).
    /// <c>422</c> за цифрами коду — загальний арм <c>DomainException</c> віддає саме
    /// його, окремий арм не потрібен. Доменний виняток не ретраїться
    /// (<c>QuartzJobAdapter.IsWorthRetrying</c>): ті самі дані дали б той самий вердикт.
    /// </remarks>
    public const string CalculationInputTooLarge = "ECR-CALC-4222";

    /// <summary>
    /// Порушено правило довідника рівня <c>Error</c> (<c>ECR-REG-4221</c>, FEATURE-REGISTRY-TABLES §6,
    /// §7.2, <c>ФВ-8.18</c>): запис (upsert, пакет, CSV) відкочено цілком.
    /// </summary>
    /// <remarks>
    /// ⚠ 422, а не 409: дані суперечать правилу, а не чужій паралельній зміні. Подробиці —
    /// <c>ruleViolated</c> (<c>rule</c>, <c>entryCode</c>, <c>message</c>) і повний перелік
    /// <c>violations</c>. Порушення рівнів <c>Info</c>/<c>Warning</c> запис не зупиняють і їдуть у
    /// <c>warnings[]</c> відповіді.
    /// </remarks>
    public const string RegistryRuleViolation = "ECR-REG-4221";

    /// <summary>
    /// Ціль «View as» (<c>Security.Simulate</c>) заборонена політикою
    /// (<c>ECR-SIM-4031</c>, <c>D-210</c>): bootstrap-адміністратор або власник
    /// хоча б одного небезпечного права (<c>sec.Permission.IsDangerous</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ <c>403</c>, а не <c>422</c>: запит складено правильно, відмовляє
    /// ПОЛІТИКА — сеанс показав би актору права, яких він не має. <c>4031</c>,
    /// а не <c>0403</c>: той зайнятий <see cref="SimulationReadOnly"/> (запис під
    /// сеансом), і клієнт розрізняє стани саме кодом. Причину називає
    /// <c>messageKey</c> (<c>bootstrapTarget</c>, <c>dangerousTarget</c>).
    /// Кидається як <c>BusinessRuleException</c> — без власного арма в
    /// <c>ExceptionHandlingMiddleware</c> доїхав би як 422.
    /// </remarks>
    public const string SimulationTargetForbidden = "ECR-SIM-4031";

    /// <summary>
    /// Відв'язка забрала б у колонки типу <c>Formula</c> ОПУБЛІКОВАНОЇ версії шаблону
    /// останнє джерело значення (<c>ECR-TMPL-4091</c>, HSE301 C5b, <c>D-215</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Дзеркало до <see cref="CalculatedWithoutSource"/> (<c>4226</c>): публікація не
    /// пропускає <c>Formula</c>-колонку без формули шаблону й без активної прив'язки, але
    /// після публікації той самий стан досягався однією відв'язкою — і структурно
    /// незмінна версія жила з колонкою, якої ніхто не рахує.
    ///
    /// ⚠ 409, а не 422: запит правильний, суперечить він СТАНУ версії. Джерела
    /// рахуються ПІСЛЯ зміни, тож заміна «прив'язати нове → відв'язати старе» проходить.
    /// </remarks>
    public const string LastSourceOfPublishedColumn = "ECR-TMPL-4091";

    /// <summary>
    /// Дерево виразу надто глибоке для обходу на стеку потоку (<c>ECR-EXPR-0422</c>, L7-01).
    /// </summary>
    /// <remarks>
    /// ⛔ Сторожі стека в рекурсивних обходах дерева (<c>RuntimeHelpers.EnsureSufficientExecutionStack</c>,
    /// <c>TraversalStackGuard</c>) замість переповнення стека — яке валить увесь процес —
    /// кидають <see cref="System.InsufficientExecutionStackException"/>. Без власного арма він
    /// доїжджав до клієнта як <c>500 ECR-SYS-0500</c>, а фонова задача повторювала той самий
    /// детермінований збій тричі. Вираз той самий — і відповідь та сама: 422, текст — ключ
    /// <c>expr.tooComplex</c> («розбийте на кілька формул»), задача падає один раз.
    /// </remarks>
    public const string ExpressionTooComplex = "ECR-EXPR-0422";

    /// <summary>
    /// Небезпечний запит вкладки, яка вважає себе ІНШИМ користувачем, ніж власник cookie
    /// (<c>ECR-AUTH-0409</c>, AN-108 / S2-05).
    /// </summary>
    /// <remarks>
    /// ⛔ Cookie спільна для всіх вкладок: після входу B у сусідній вкладці автозбереження чи маячок
    /// <c>beforeunload</c> вкладки A везли правки A під cookie B, і журнал приписував їх B. Клієнт шле
    /// заголовок <c>X-Ecr-User</c> (id з <c>/me</c>, який бачила вкладка); розбіжність із cookie —
    /// відмова ДО обробника (<c>SessionUserMiddleware</c>). Немає заголовка — як раніше.
    ///
    /// ⚠ 409, а не 403: прав вистачає, суперечить СТАН — сеанс змінився під вкладкою. Родина
    /// <c>AUTH</c>: клієнт реагує на неї як на зміну сеансу (покидає вкладку), а не як на помилку даних.
    /// </remarks>
    public const string SessionUserMismatch = "ECR-AUTH-0409";

    /// <summary>
    /// Константа методології, яку не можна вжити у формулі: її значення не є ні числом, ні текстом, або це мітка
    /// категорії у виразі (<c>ECR-CALC-0434</c>, R11-L3).
    /// </summary>
    /// <remarks>
    /// ⛔ Раніше обидва випадки лягали в перелік проблем публікації без власного коду (<c>ECR-CALC-0422</c>,
    /// «найближчий наявний»). Тепер кожна така проблема в <c>problems</c> відповіді несе цей код.
    /// ⚠ Окремого HTTP-запису не має: перелік проблем публікації відмовляє <c>ECR-CALC-0422</c> `publishChecksFailed`.
    /// </remarks>
    public const string MethodologyConstantUnusable = "ECR-CALC-0434";

    /// <summary>
    /// Посилання <c>!Назва</c> знайдено у двох чи більше імпортованих бібліотеках методологій (<c>ECR-CALC-0435</c>,
    /// R11-L3).
    /// </summary>
    /// <remarks>
    /// ⛔ Неоднозначність - відмова публікації, а не «перший за списком»: інакше число залежало б від порядку рядків
    /// <c>calc.MethodologyImport</c>. Код несе проблема в <c>problems</c> відмови <c>ECR-CALC-0422</c>
    /// (<c>publishChecksFailed</c>).
    /// </remarks>
    public const string MethodologyReferenceAmbiguous = "ECR-CALC-0435";

    /// <summary>
    /// Оголошений тип результату формули методології не відповідає тому, що вираз повертає, або приймачу результату
    /// (<c>ECR-CALC-0436</c>, R11-L3).
    /// </summary>
    /// <remarks>
    /// ⛔ Обидва напрями мовчазні по-різному: текст у числовій колонці падає конверсією або обнуляється, а число, оголошене
    /// текстом, тихо йде в звіт рядком; текстовий вихід методології нікуди подіти (<c>calc.CalculationResult.Value</c> -
    /// число). Код несе проблема в <c>problems</c> відмови <c>ECR-CALC-0422</c> (<c>publishChecksFailed</c>).
    /// </remarks>
    public const string MethodologyResultTypeMismatch = "ECR-CALC-0436";

    // Типи дозволів (Permits, PM-03). Друга цифра домену — HTTP; 4092 зарезервовано під перетин чинних дозволів (PM-04).
    /// <summary>Типу дозволу з таким кодом немає (<c>ECR-PRM-0404</c>).</summary>
    public const string PermitTypeNotFound = "ECR-PRM-0404";

    /// <summary>
    /// Визначення типу дозволу не складається (<c>ECR-PRM-0422</c>): таблиця без ключа, повторні коди, суперечливий
    /// список, зламаний опублікований склад тощо. Випадок каже <c>messageKey</c> (<c>err.ECR-PRM-0422.{випадок}</c>).
    /// </summary>
    public const string PermitTypeInvalid = "ECR-PRM-0422";

    /// <summary>
    /// Тип дозволу з таким кодом (або реєстр шапки з таким кодом) уже є (<c>ECR-PRM-4091</c>, <c>UQ_PermitTypeDef</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ 409 за цифрами коду: <c>BusinessRuleException</c> без власного арма в <c>ExceptionHandlingMiddleware</c> доїхав би як 422.
    /// </remarks>
    public const string PermitTypeDuplicate = "ECR-PRM-4091";

    /// <summary>
    /// Тип дозволу змінили чи опублікували після того, як його прочитали, або дія не відповідає його стану
    /// (<c>ECR-PRM-4093</c>): немає чернетки, чернетка вже є, тип ще не опублікований.
    /// </summary>
    /// <remarks>
    /// ⚠ Кидається як <c>ConcurrencyConflictException</c>, якому <c>ExceptionHandlingMiddleware</c> дає 409 за типом.
    /// 4092 зарезервовано під перетин чинних дозволів (PM-04).
    /// </remarks>
    public const string PermitTypeConflict = "ECR-PRM-4093";

    /// <summary>
    /// Тип дозволу використовується й не видаляється (<c>ECR-PRM-4094</c>): він опублікований
    /// (<c>published</c>) або має екземпляри дозволів (<c>hasPermits</c>).
    /// </summary>
    public const string PermitTypeInUse = "ECR-PRM-4094";

    /// <summary>
    /// Дозвіл цього типу з таким номером і початком чинності вже є (<c>ECR-PRM-4095</c>, <c>number</c>). Номер у різних
    /// версіях (поновлення) однаковий, тому дублем вважається збіг номера з ПОЧАТКОМ - версія дозволу.
    /// </summary>
    /// <remarks>
    /// ⚠ Кидається як <c>ConcurrencyConflictException</c>: <c>ExceptionHandlingMiddleware</c> дає такому 409 за типом.
    /// </remarks>
    public const string PermitDuplicate = "ECR-PRM-4095";

    /// <summary>
    /// Дія не відповідає стану дозволу або дозвіл змінили після читання (<c>ECR-PRM-4096</c>): токен не збігся
    /// (<c>changed</c>), не чернетка (<c>notDraft</c>), не чинний (<c>notActive</c>), закінчився (<c>notEditable</c>),
    /// не поновлюється (<c>notRenewable</c>), на дозвіл чи його рядки посилаються (<c>inUse</c>).
    /// </summary>
    /// <remarks>⚠ <c>ConcurrencyConflictException</c> - 409 за типом, власного арма в middleware не потрібно.</remarks>
    public const string PermitStateConflict = "ECR-PRM-4096";

    /// <summary>
    /// Чинний дозвіл із тим самим типом і номером уже діє в частині цього вікна (<c>ECR-PRM-4092</c>, <c>overlap</c>):
    /// півінтервали <c>[ValidFrom, ValidTo)</c> перетинаються. Перевіряється при активації та зміні чинного дозволу.
    /// </summary>
    /// <remarks>⚠ <c>ConcurrencyConflictException</c> - 409 за типом, власного арма в middleware не потрібно.</remarks>
    public const string PermitOverlap = "ECR-PRM-4092";

    // Групи типів дозволів (Permits, PRMG). 0422 - наявний PermitTypeInvalid з новими messageKey (group*).
    /// <summary>Групи дозволів з таким кодом немає (<c>ECR-PRM-0405</c>, <c>messageKey</c> <c>group</c>).</summary>
    public const string PermitGroupNotFound = "ECR-PRM-0405";

    /// <summary>
    /// Група дозволів з таким кодом уже є (<c>ECR-PRM-4097</c>, <c>code</c>, <c>UQ_PermitGroup</c>) або код прихованого
    /// реєстру групи <c>PRMG_&lt;КОД&gt;</c> зайнятий (<c>registryCode</c>, <c>UQ_RegistryDef</c>).
    /// </summary>
    /// <remarks>⚠ 409 за цифрами коду: <c>BusinessRuleException</c> без власного арма в <c>ExceptionHandlingMiddleware</c> доїхав би як 422.</remarks>
    public const string PermitGroupDuplicate = "ECR-PRM-4097";

    /// <summary>
    /// Групу дозволів не видаляють, бо її використовують колонки/поля шаблонів (<c>ECR-PRM-4098</c>, <c>inUse</c>):
    /// використану групу можна лише деактивувати.
    /// </summary>
    /// <remarks>⚠ 409 за цифрами коду: власний арм у <c>ExceptionHandlingMiddleware</c> обов'язковий.</remarks>
    public const string PermitGroupInUse = "ECR-PRM-4098";

    /// <summary>
    /// Групу дозволів змінили після читання (<c>ECR-PRM-4099</c>, <c>changed</c>): <c>rowVersion</c> не збігся.
    /// </summary>
    /// <remarks>⚠ Кидається як <c>ConcurrencyConflictException</c> - 409 за типом.</remarks>
    public const string PermitGroupConflict = "ECR-PRM-4099";

    // Прив'язки аркуша до дозволу (Permits, PM-09). Екземпляри дозволів (PM-04) займають 4092, 4095 і 4096; 4097-4099 - групи типів дозволів (PRMG, вище).
    /// <summary>
    /// Прив'язка аркуша до дозволу дублює наявну (<c>ECR-PRM-4101</c>): таблицю аркуша версії вже зайняла інша прив'язка
    /// (<c>sheet</c>, <c>UQ_PermitSheetBinding_Sheet</c>) або код прив'язки зайнятий у системі (<c>code</c>,
    /// <c>UQ_PermitSheetBinding_Code</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ 409 за цифрами коду: <c>BusinessRuleException</c> без власного арма в <c>ExceptionHandlingMiddleware</c> доїхав би як 422.
    /// </remarks>
    public const string PermitBindingDuplicate = "ECR-PRM-4101";

    /// <summary>
    /// Правку структури аркуша тримає прив'язка до дозволу (<c>ECR-PRM-4102</c>, Permits PM-09b): таблицю з прив'язкою
    /// «рядки» не можна зробити <c>Fixed</c> (<c>rowMode</c>), таблицю з прив'язкою чи колонку, яку вона зіставляє, не можна
    /// видалити (<c>table</c>, <c>column</c>). У деталях - код прив'язки.
    /// </summary>
    /// <remarks>
    /// ⚠ 409 за цифрами коду: без власного арма в <c>ExceptionHandlingMiddleware</c> <c>BusinessRuleException</c> доїхав би як 422.
    /// </remarks>
    public const string PermitBindingBlocksSheetChange = "ECR-PRM-4102";

    /// <summary>
    /// Номер НАЕ вже зайнятий у своїй області (<c>ECR-REG-4094</c>, типи вузлів НАЕ, людина 03.11, Q3): <c>NaeCode</c> вузла SRC
    /// унікальний у межах (предок REGION, предок AREA), а де регіон не ділиться на On/Offshore — у межах REGION. У деталях —
    /// номер, регіон, район і вузол, що його тримає.
    /// </summary>
    /// <remarks>
    /// ⚠ 409 за цифрами коду: без власного арма в <c>ExceptionHandlingMiddleware</c> <c>BusinessRuleException</c> доїхав би як 422.
    /// <c>4094</c>, а не <c>4092</c>: складений ключ <c>NAE_BUSINESS</c> ловить той самий збіг пізніше, у записі, і без області.
    /// </remarks>
    public const string NaeCodeTaken = "ECR-REG-4094";

    /// <summary>
    /// Запис довідника без назви (<c>ECR-REG-4222</c>, D14 / AU-14, рішення координатора 19.10): ручний upsert
    /// <c>POST /registries/{code}/entries</c> створює запис, у назві якого немає жодної непорожньої мови, або правкою стирає
    /// всі мови наявної назви. Доти такий запис приймався мовчки, а перелік показував замість назви <c>code</c>.
    /// </summary>
    /// <remarks>
    /// 422 (дефолт <c>BusinessRuleException</c>): дані неповні, а не конфлікт стану. Запис, що вже лежить без назви, і правка
    /// його значень без назви в запиті — не відмова (назва лишається як була; X-03).
    /// </remarks>
    public const string RegistryEntryNameRequired = "ECR-REG-4222";

    /// <summary>
    /// Документ цього шаблону в проєкті вже є (<c>ECR-DOC-4092</c>, B151/B165): шаблон дозволяє один документ на проєкт
    /// (HSE400, HSE401), а <c>POST /documents</c> створив би другий. У деталях — <c>projectId</c>, <c>templateId</c> і,
    /// лише коли наявний документ видно викликачу, <c>existingDocumentId</c>; суфікс ключа — <c>documentExistsForTemplate</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Окремий код, а не <see cref="DocumentSubmitted"/>: той каже «аркуш подано, потрібен Reopen», а тут Reopen нічого
    /// не змінить — треба відкрити наявний документ (аудит F13). 409 — явним армом в <c>ExceptionHandlingMiddleware</c>.
    /// </remarks>
    public const string DocumentExistsForTemplate = "ECR-DOC-4092";

    /// <summary>
    /// ✎ P-1129-ACCESS (<c>ECR-PRJ-4091</c>): режим власника документа в проєкті зараз не вмикається — є подані аркуші,
    /// надіслані власникові передачі або передачі від не-власника; ключ — <c>accessModeBusy</c>, деталі — кількості й
    /// <c>items</c>. 409 — явним армом в <c>ExceptionHandlingMiddleware</c>.
    /// </summary>
    public const string ProjectAccessModeBusy = "ECR-PRJ-4091";

    /// <summary>Звітного набору чи його редакції немає (<c>ECR-RDS-0404</c>).</summary>
    /// <remarks>
    /// ⚠ Окрема родина <c>RDS</c>, а не колишня <c>RPT</c>: ту прибрано разом зі зрізами (P-1124), її тексти сід видаляє
    /// з баз — повторно використаний код отримав би там «прибраний» ключ.
    /// </remarks>
    public const string ReportDatasetNotFound = "ECR-RDS-0404";

    /// <summary>
    /// Конфлікт стану звітного набору (<c>ECR-RDS-0409</c>): код зайнятий (<c>codeTaken</c>), чернетку змінив інший
    /// користувач (<c>draftChanged</c>), опублікована редакція незмінна (<c>revisionFrozen</c> — так само каже тригер бази).
    /// 409 — через <c>ConcurrencyConflictException</c>.
    /// </summary>
    public const string ReportDatasetConflict = "ECR-RDS-0409";

    /// <summary>
    /// Опис звітного набору не проходить перевірку або не збирається у вʼюху (<c>ECR-RDS-0422</c>); у деталях —
    /// <c>diagnostics</c> з ключами <c>rds.check.*</c>.
    /// </summary>
    public const string ReportDatasetInvalid = "ECR-RDS-0422";

    /// <summary>
    /// ✎ project-window (етап 4, §7.7; рішення 15-A) — <c>ECR-CALC-4091</c>: запуск розрахунку (суб'єкта, потоку) неможливий
    /// через проєкт-джерело документів року періоду (<c>calc.CalcSubjectSourceProject</c>): запису на рік немає
    /// (<c>sourceProjectMissing</c>) або проєкт року в архіві (<c>sourceProjectArchived</c>). Прогін стає <c>Failed</c>,
    /// чинні числа періоду лишаються. 409 — правилом суфікса в <c>ExceptionHandlingMiddleware</c>.
    /// </summary>
    public const string CalcSubjectSourceProject = "ECR-CALC-4091";

    /// <summary>
    /// <c>ECR-EXP-0422</c>: an export task from an earlier version of the application does not say what its requester may read, so no
    /// file is made; the person orders the export again. A failed job shows the text of its CODE, so the way out is in the title.
    /// </summary>
    public const string ExportOrderedBefore = "ECR-EXP-0422";
}
