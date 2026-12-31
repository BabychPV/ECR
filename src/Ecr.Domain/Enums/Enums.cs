// src/Ecr.Domain/Enums/Enums.cs
namespace Ecr.Domain.Enums;

/// <summary>Стан версії шаблону.</summary>
public enum TemplateVersionStatus : byte
{
    Draft = 0,
    Published = 1,
    Deprecated = 2
}

/// <summary>
/// D-474: розкладка ВЕРСІЇ шаблону — скільки «копій» документа бачить користувач у році.
/// </summary>
/// <remarks>
/// Період звітності належить проєкту (<see cref="PeriodKind"/>), а розкладка — версії: змінюється лише новою версією
/// (у чернетці), в опублікованій незмінна.
/// </remarks>
public enum TemplateLayout : byte
{
    /// <summary>Окрема копія документа на кожен місяць (усі версії до D-474).</summary>
    PerMonthCopies = 0,

    /// <summary>
    /// Один документ на рік, місяці — колонками: комірка місячної колонки належить періоду свого місяця, решта вводу —
    /// якірному періоду року (Q-17/D-457 як властивість версії).
    /// </summary>
    YearWithMonthColumns = 1,
}

/// <summary>
/// ✎ B75: чи має документ версії шаблону подання й затвердження (<c>cfg.TemplateVersion.WorkflowMode</c>).
/// </summary>
/// <remarks>
/// Задається лише в чернетці версії (як <see cref="TemplateLayout"/>); в опублікованій незмінний.
/// </remarks>
public enum WorkflowMode : byte
{
    /// <summary>Звичайний процес: подання, затвердження, повернення (усі версії до B75).</summary>
    SubmitApprove = 0,

    /// <summary>
    /// Без подання й затвердження: значення збираються й одразу доступні звітності; подання, затвердження й
    /// відкликання відхиляються (<c>workflowDisabled</c>), старі стани погодження не замикають правку (Q4).
    /// </summary>
    None = 1,
}

/// <summary>Розкладка таблиці: як періоди лягають на структуру.</summary>
public enum TableLayoutKind : byte
{
    /// <summary>Місяці в колонках (сумісність із чинним Excel).</summary>
    MonthsInColumns = 0,
    /// <summary>Місяці в рядках (сумісність із чинним Excel).</summary>
    MonthsInRows = 1,
    /// <summary>Статична таблиця, не залежить від періоду.</summary>
    Static = 2,
    /// <summary>Окремий екземпляр таблиці на кожен період. Рекомендований для нових шаблонів.</summary>
    PerPeriodInstance = 3
}

/// <summary>Спосіб формування рядків таблиці.</summary>
public enum TableRowMode : byte
{
    /// <summary>Рядки визначені в шаблоні (<c>cfg.RowDef</c>).</summary>
    Fixed = 0,
    /// <summary>Рядки додає користувач.</summary>
    Dynamic = 1,
    /// <summary>Фіксовані рядки плюс можливість додавати свої.</summary>
    Mixed = 2
}

/// <summary>
/// ✎ no-hardcode PR11 (огляд L #1286): роль рядка таблиці «місяці в колонках» у розрахунку модуля місячних колонок — ДАНІ
/// шаблону (<c>cfg.RowDef.CalculationRole</c>), а не префікс ключа чи ім'я цілі в коді. Зберігається як <c>tinyint</c>.
/// </summary>
public enum RowCalculationRole : byte
{
    /// <summary>Рядок вводу (у т. ч. заблокований адміністратором «лише для читання» — його значення лишаються).</summary>
    None = 0,

    /// <summary>Розрахунковий рядок: результат формули модуля пишеться сюди, ввід не читається як аргумент.</summary>
    Calculated = 1,

    /// <summary>
    /// Розрахунковий рядок-«запобіжник»: якщо його результат у місяці рівно нуль, УСІ розрахункові рядки таблиці в цьому місяці —
    /// нуль (правило старої системи «нульова молекулярна вага», CalculationBaseAdv.cs:292–301).
    /// </summary>
    CalculatedZeroesTable = 2,
}

/// <summary>Роль рядка у звіті.</summary>
public enum RowKind : byte
{
    Group = 0,
    Item = 1,
    Balance = 2,
    Note = 3,
    Header = 4
}

/// <summary>
/// Тип даних колонки. Розширюваний: нові значення додаються без міграції схеми
/// (ФВ-2.4). Зберігається як <c>tinyint</c>.
/// </summary>
public enum CellDataType : byte
{
    String = 0,
    Int = 1,
    Decimal = 2,
    Bool = 3,
    Date = 4,
    /// <summary>Значення з реєстру; у комірці — <c>ValueRegistryEntryId</c>.</summary>
    Lookup = 5,
    /// <summary>Обчислюється формулою шаблону; матеріалізується з <c>IsCalculated = 1</c>.</summary>
    Formula = 6,
    /// <summary>Одиниця вимірювання на рядок; у комірці — <c>ValueUnitId</c> (R-A4).</summary>
    Unit = 7,
    /// <summary>Результат методології; у комірку не пишеться, читається через <c>cfg.CalculationBinding</c>.</summary>
    Calculated = 8
}

/// <summary>Область дії формули.</summary>
public enum FormulaScope : byte
{
    Column = 0,
    Row = 1,
    Cell = 2
}

/// <summary>Діалект виразу. Визначає набір дозволених функцій і посилань.</summary>
public enum ExpressionDialect : byte
{
    /// <summary>Формули шаблону: 12 Excel-сумісних функцій, посилання на аркуші й рядки.</summary>
    Template = 0,
    /// <summary>Формули методології: NCalc-діалект, аргументи <c>@Arg</c>, константи <c>CST.</c>.</summary>
    Methodology = 1,

    // ✎ P-1124-3 (D-609): значення 2 (діалект правил звіту, D-52a) прибрано разом із конструктором звітів. Значення лежить
    // байтом у cfg.FormulaDef.Dialect — 2 НЕ перевикористовувати.
}

/// <summary>Рівень результату валідації.</summary>
public enum ValidationSeverity : byte
{
    Info = 0,
    Warning = 1,
    Error = 2
}

/// <summary>Клас структурної зміни (документ 10 «Еволюція схеми»).</summary>
public enum ChangeClass : byte
{
    /// <summary>Підписи, стилі, <c>Ordinal</c>, формати — дозволено в опублікованій версії.</summary>
    Presentation = 0,
    /// <summary>Додавання, що не зачіпає наявні дані.</summary>
    Safe = 1,
    /// <summary>Потребує стратегії міграції і звіту про вплив.</summary>
    Guarded = 2,
    /// <summary>Ламає наявні дані. У версії з документами — відмова операції.</summary>
    Breaking = 3
}

/// <summary>Гранулярність періоду проєкту.</summary>
public enum PeriodKind : byte
{
    Monthly = 0,
    Quarterly = 1,
    Yearly = 2,
    Custom = 3
}

/// <summary>Стан звітного періоду. Обчислює <c>PeriodStateJob</c>, а не запит.</summary>
public enum PeriodState : byte
{
    Scheduled = 0,
    Open = 1,
    Grace = 2,
    Closed = 3
}

/// <summary>Режим визначення поточного періоду проєкту (D-77).</summary>
public enum CurrentPeriodMode : byte
{
    /// <summary>Веде <c>PeriodStateJob</c>: найраніший <c>Open</c>, інакше найпізніший <c>Grace</c>.</summary>
    Auto = 0,
    /// <summary>Зафіксовано адміністратором з обов'язковою причиною.</summary>
    Pinned = 1
}

/// <summary>
/// Стан проєкту: <c>Draft → Active → Archived</c>.
/// </summary>
/// <remarks>
/// ⛔ Членів ТРИ (`D-123`). Були ще <c>Grace</c> і <c>Closed</c> — вони мають
/// сенс для ПЕРІОДУ, і там вони є; на рівні проєкту до них не вів жоден
/// перехід і на них ніхто не спирався, крім двох випадкових перевірок. Стан із
/// переліку, до якого не веде жоден перехід, — це `A7-25` вдруге.
/// </remarks>
public enum ProjectStatus : byte
{
    /// <summary>Створено; періоди ще не відкриваються.</summary>
    Draft = 0,

    /// <summary>У роботі: стан періодів веде <c>PeriodStateJob</c>.</summary>
    Active = 1,

    /// <summary>
    /// Заархівовано: дані доступні лише для читання.
    /// </summary>
    /// <remarks>
    /// ⚠ Значення <c>4</c>, а не <c>2</c>, збережено НАВМИСНО. Прибрані
    /// <c>Grace = 2</c> і <c>Closed = 3</c> лишили дірку в нумерації, і
    /// закривати її означало б переписати `Status` у кожному рядку
    /// `doc.Project` заради охайності переліку.
    /// </remarks>
    Archived = 4
}

/// <summary>Стан документа у робочому процесі.</summary>
public enum DocumentStatus : byte
{
    Draft = 0,
    Submitted = 1,
    Approved = 2,
    Rejected = 3
}

/// <summary>Рівень ресурсного гранта. Порядок значень значущий: більше = ширше.</summary>
public enum GrantLevel : byte
{
    None = 0,
    Read = 1,
    Write = 2,
    Submit = 3,
    Approve = 4,
    Manage = 5
}

/// <summary>Тип ресурсу, на який видається грант.</summary>
/// <remarks>
/// ⚠ <c>Registry = 4</c> додано append-only (`A7-58`): <c>sec.ResourceGrant.ResourceKind</c>
/// зберігається як голий <c>tinyint</c> без <c>CHECK</c> — ні в SQL-скриптах
/// (<c>Sql/*.sql</c>), ні в <see cref="ResourceKind"/>-конфігурації EF
/// (<c>ResourceGrantConfiguration.Configure</c>: лише <c>HasConversion&lt;byte&gt;()</c>).
/// Новий варіант тому не потребує міграції — той самий шлях, яким раніше
/// розширювали <c>UsageKinds</c>.
/// </remarks>
public enum ResourceKind : byte
{
    Project = 0,
    Sheet = 1,
    Table = 2,
    Column = 3,

    /// <summary>
    /// Довідник (<c>cfg.RegistryDef.Id</c> у ролі <c>ResourceId</c>). Успадкування
    /// <c>Project → Sheet → Table → Column</c> сюди НЕ поширюється: довідник не
    /// належить проєкту, він спільний для всіх (ФВ-8.1).
    /// </summary>
    Registry = 4
}

/// <summary>Провайдер автентифікації. Нижче рівня входу не використовується.</summary>
public enum AuthProvider : byte
{
    Windows = 0,
    Local = 1
}

/// <summary>Причина відмови в доступі. Повертається замість <c>bool</c> (ФВ-6.8).</summary>
public enum EditDenyReason : byte
{
    None = 0,
    NoGrant = 1,
    PeriodNotOpenYet = 2,
    PeriodClosed = 3,
    OutOfAccessWindow = 4,
    DocumentSubmitted = 5,
    DocumentApproved = 6,
    ColumnReadOnly = 7,
    RowReadOnly = 8,
    CalculatedCell = 9,
    ProjectArchived = 10,
    ArchivingInProgress = 11,
    BusinessRule = 12,
    /// <summary>
    /// Сеанс симуляції «очима користувача» — лише читання (D-96).
    /// Дія відхиляється незалежно від прав того, кого симулюють.
    /// </summary>
    SimulationReadOnly = 13,

    /// <summary>
    /// Місяць поза вікном дії запису довідника, на який посилається рядок
    /// (<c>ФВ-5.20</c>, правило <c>SourceWindow</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Дозвіл на викид виданий на строк. Число за місяць, у якому він не
    /// діяв, — не «зайві дані», а заявлений викид без дозволу: рівно те, за
    /// що штрафує регулятор. Чинне рішення блокувало такі місяці процедурою
    /// <c>ApplyPermitMonthLocks</c>; тут це рішення про доступ, як і решта.
    ///
    /// ⚠ Причину я вже додавав був раніше і ВІДКОТИВ: механізму, здатного
    /// її поставити, не існувало, а причина відмови, яку ніщо не повертає,
    /// — це той самий дефект, що весь <c>A7</c>. Тепер механізм є
    /// (<c>PeriodAccessRuleKind.SourceWindow</c>).
    /// </remarks>
    OutsidePermitWindow = 14,

    /// <summary>
    /// Грант на ресурс Є, але його рівень нижчий за потрібний дії
    /// (<c>EditRules.CanEdit</c>/<c>CanSubmit</c>/<c>CanApprove</c>/<c>CanReopen</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Раніше обидва випадки — «гранта немає взагалі» і «грант є, але
    /// закороткий» — поверталися як <see cref="NoGrant"/>, і користувач не
    /// міг відрізнити «зверніться по грант» від «зверніться по підвищення
    /// рівня гранта». <see cref="NoGrant"/> лишається для СПРАВЖНЬОЇ
    /// відсутності гранта (<c>Effective == GrantLevel.None</c>) — саме тому
    /// <c>Effective</c> перевіряється на <c>None</c> окремо від порівняння з
    /// потрібним рівнем.
    /// </remarks>
    InsufficientGrantLevel = 15,

    /// <summary>
    /// Зріз передано виконавцям і він ексклюзивний (D1): писати можуть лише
    /// власник і виконавці, решта за ролями — ні. Підказка без імен (R9).
    /// </summary>
    LockedByOwner = 16,

    /// <summary>
    /// Виконавець уже позначив свою частину передачі «Заповнено» і не пише,
    /// доки власник не поверне її на доопрацювання (R4).
    /// </summary>
    AssignmentFilled = 17,

    /// <summary>
    /// Власник валідував зріз: він закритий для виконавців (R4).
    /// </summary>
    AssignmentValidated = 18,

    /// <summary>
    /// Строк передачі минув (<c>ExpiresAt</c>): виконавець більше не пише, доки
    /// власник не продовжить або не передасть знову.
    /// </summary>
    AssignmentExpired = 19,

    /// <summary>
    /// Користувач — виконавець передачі в цьому документі, але ця комірка (місяць, аркуш чи таблиця) йому не
    /// передана, а за роллю він лише читає: «ця частина вам не передана». Замінює загальне
    /// <see cref="InsufficientGrantLevel"/> («підвищте рівень гранта»), яке виконавцеві підказувало не те (RC20 D-3).
    /// </summary>
    NotAssignedToYou = 20,

    /// <summary>
    /// ✎ B75: рядок заблоковано власником блокування на проміжок дат (<c>doc.RowLock</c>): поки блокування діє, рядок
    /// не змінює ніхто, крім того, хто заблокував (Q1). Системні записи (перерахунок, збір) його не бачать (Q2).
    /// </summary>
    RowLocked = 21,

    /// <summary>
    /// ✎ B79 (рішення людини 13.11): загальний (не місячний) стовпець вводу річної таблиці читають розрахунки місяців,
    /// серед яких є ЗАТВЕРДЖЕНІ. Подані, чернетки й відхилені місяці не блокують. Щоб змінити значення, затверджені
    /// місяці повертають на редагування; їхні ключі періодів — у подробиці <c>months</c> відмови.
    /// </summary>
    DependentMonthsLocked = 22,

    /// <summary>
    /// The sheet is approved, and the person works in the document in place of its owner without the right to approve: the owner can
    /// return it for editing, or a person in the owner's place who may approve.
    /// </summary>
    StandInMayNotReopenApproved = 23
}

/// <summary>
/// Вид правила доступу до періоду (<c>ФВ-2.15</c>).
/// </summary>
/// <remarks>
/// ⛔ Шість типів, а не «потрібні зараз». Перелік, половина якого кидає
/// <c>NotSupported</c>, — це та сама мертва гілка, з якою боровся весь
/// <c>A7</c>: механізм оголошений і недосяжний.
///
/// ⚠ Кожен тип заміняє конкретний шматок VBA чинного рішення. Це не
/// абстракція «на майбутнє»: без них кнопка <c>Protect</c> не переноситься.
/// </remarks>
public enum PeriodAccessRuleKind : byte
{
    /// <summary>Завжди лише читання. Заміняє <c>Range(...).Locked = True</c>.</summary>
    AlwaysReadOnly = 0,

    /// <summary>Рядки-заголовки заблоковані. Заміняє масиви номерів у <c>Protection.bas</c>.</summary>
    HeaderRows = 1,

    /// <summary>
    /// Редагується лише період у стані <c>Open</c> або <c>Grace</c>.
    /// Основна логіка <c>ToggleProtection</c>; поведінка за замовчуванням.
    /// </summary>
    EditablePeriodOnly = 2,

    /// <summary>Вікно «поточний період ± N». Заміняє «попередній місяць за cutoff day».</summary>
    RelativeWindow = 3,

    /// <summary>
    /// Вікно береться з довідника: дати дії запису, на який посилається рядок.
    /// </summary>
    /// <remarks>
    /// Заміняє <c>ApplyPermitMonthLocks</c> і є механізмом <c>ФВ-5.20</c>:
    /// дозвіл із вікном дії блокує місяці поза цим вікном.
    /// </remarks>
    SourceWindow = 4,

    /// <summary>Довільна умова над значеннями рядка; діалект шаблонів.</summary>
    Expression = 5
}

/// <summary>Поведінка поза вікном доступу до періоду (ФВ-2.16).</summary>
/// <remarks>
/// ⚠ <c>ФВ-2.16</c> називає три поведінки: заборонити, дозволити з
/// позначкою, дозволити після явного підтвердження. Перші дві були тут із
/// самого початку під іменами <c>ReadOnly</c> і <c>Warn</c>; третьої
/// бракувало, і саме її вимагає перенос <c>LockAndClear</c> чинного
/// рішення — там користувач підтверджував очищення місяця.
///
/// ⛔ Числа НЕ переставлені: вони лежать у <c>tinyint</c> у базі, і зсув
/// значень перетворив би «заборонити» на «попередити» в кожному наявному
/// правилі мовчки.
/// </remarks>
public enum OutOfWindowBehavior : byte
{
    /// <summary>Застарілий синонім <see cref="ReadOnly"/>.</summary>
    /// <remarks>
    /// ⛔ <b>Приховування ніколи не було вимогою.</b> <c>ФВ-2.16</c> називає три
    /// поведінки — «заборонити», «дозволити з позначкою», «дозволити після
    /// явного підтвердження», — і приховування серед них немає. Воно
    /// з‘явилося в коді як <c>0</c> і ніколи нізвідки не випливало (<c>H-1</c>).
    ///
    /// ⚠ Значення лишається в переліку ради <b>наявних рядків</b>: це
    /// <c>tinyint</c> у базі, і перенумерація мовчки змінила б зміст уже
    /// збережених правил. Але з конструктора правил воно прибране, і
    /// публікація відхиляє його в <b>новому</b> правилі.
    ///
    /// ⛔ Якщо колись знадобиться сховати значення від користувача, це
    /// буде <b>інша вимога</b> (конфіденційність, а не вікно періоду), інший
    /// механізм (<c>ResourceGrant</c>) і інший тип у контракті. Не перевантажуй
    /// цей перелік.
    /// </remarks>
    [Obsolete("Синонім ReadOnly; збережено для наявних рядків — ФВ-2.16 приховування не передбачає")]
    Hide = 0,

    /// <summary>Заборонити ввід — «заборонити» з <c>ФВ-2.16</c>.</summary>
    ReadOnly = 1,

    /// <summary>Дозволити з позначкою — правка лишається, але помічена.</summary>
    Warn = 2,

    /// <summary>Дозволити після ЯВНОГО підтвердження користувача.</summary>
    AllowWithConfirmation = 3
}

/// <summary>Вид зв'язку між таблицями (ФВ-2.12).</summary>
public enum TableRelationKind : byte
{
    Mirror = 0,
    Rollup = 1,
    Reference = 2,
    Cascade = 3,
    Check = 4,
    Copy = 5
}

/// <summary>Хто є master для реєстру (ФВ-8.9).</summary>
public enum RegistrySourceKind : byte
{
    External = 0,
    Hybrid = 1,
    Local = 2
}

/// <summary>Рівень драбини виразності для методології (ФВ-9.2).</summary>
/// <remarks>
/// ⛔ Значення <c>2</c> (рівень 2, C#-скрипт) навмисно пропущене, не
/// перенумероване: рівень 2 прибрано разом із `ScriptVersion` (директива
/// №11, `#44`) як таке, що не входить у перший реліз (`D-105`, `D-113`).
/// Прогалина в нумерації — не помилка: перенумерувати `Module` в `2` означало
/// б, що будь-яке вже збережене значення `3` тихо стало б іншим рівнем.
/// </remarks>
public enum CalculationLevel : byte
{
    Configuration = 1,
    Module = 3
}

/// <summary>
/// Природа методології (директива ПК-1 №05, поправка 6).
/// </summary>
/// <remarks>
/// ⛔ Пакет припускав, що методологія одна за природою — «набір формул, який
/// обирає правило». Корпус каже інше, і різниця не косметична: <b>69 % усіх
/// формул живуть у трьох модулях</b> (<c>HSE400</c> 341, <c>Flert</c> 407,
/// <c>Thermaloxidizer</c> 640 проти ~573 у сорока чотирьох <c>ECW_C**</c>).
/// Планувальник, який шукає для них правило прив'язки, не знайде жодного і
/// тихо їх не порахує.
/// <para>
/// ⚠ <see cref="Library"/> — <b>не</b> механізм спільного використання.
/// Перехресне посилання <c>!Name</c> через межу методології — загальна
/// можливість (<c>MethodologyImport</c>), і <c>ECW_C09_02_01</c> — звичайна
/// <see cref="DataDriven"/> методологія з однією формулою, на яку посилаються
/// п'ять інших. <c>Common</c> просто складається зі спільних формул цілком.
/// Зробити з <see cref="Library"/> ворота («посилатися можна тільки на
/// бібліотеку») означало б заборонити 5 наявних посилань і не дозволити
/// жодного нового.
/// </para>
/// </remarks>
public enum MethodologyKind : byte
{
    /// <summary>Обирається правилом (<c>AF_EmissionCalculationWork_Rules</c>): 44 методології <c>ECW_C**</c>.</summary>
    DataDriven = 0,

    /// <summary>Зашита у власну процедуру CLR: <c>HSE400</c>, <c>Flert</c>, <c>Thermaloxidizer</c>.</summary>
    Bespoke = 1,

    /// <summary>Не рахує ні для кого; на її формули <b>посилаються</b>: <c>Common</c>, 49 формул.</summary>
    Library = 2
}

/// <summary>
/// Природа значення константи методології (директива ПК-1 №05, поправка 2-біс).
/// </summary>
/// <remarks>
/// ⛔ Пакет вважав, що константа завжди число. У корпусі з 6507 констант
/// <b>108 нечислові</b>, і близько 90 із них ужиті у виразах. Правило
/// «нечисловий <c>CInfo_Value</c> — помилка публікації» було <b>перевернуте</b>:
/// воно відхилило б 108 законних рядків і зламало б механізм категорій цілком.
/// <para>
/// ⚠ Як імпортер відрізняє <see cref="Text"/> від <see cref="CategoryLabel"/> —
/// <b>за вживанням</b>: константа, на яку не посилається жоден <c>FInfo_Text</c>,
/// є міткою. Іншої ознаки в джерелі немає: в <c>CInfo</c> обидва види виглядають
/// однаково — рядок у тій самій колонці. Див.
/// <c>MethodologyConstant.ClassifyText</c>.
/// </para>
/// </remarks>
public enum ConstantKind : byte
{
    /// <summary>Число: розбирається інваріантно в <c>decimal</c>. Єдиний вид, дозволений в арифметиці.</summary>
    Numeric = 0,

    /// <summary>
    /// Текст: операнд порівняння (<c>if(@Land_Category = CST.k1_CategorySelection_, …)</c>)
    /// і результат формули з <c>ResultType = Text</c>.
    /// </summary>
    Text = 1,

    /// <summary>
    /// Мітка категорії: бере участь <b>лише</b> в резолвінгу категорії. Поява у
    /// виразі — помилка публікації.
    /// </summary>
    CategoryLabel = 2
}

/// <summary>
/// Тип результату формули методології (директива ПК-1 №05, поправка 2-біс).
/// </summary>
/// <remarks>
/// ⚠ Формула діалекту B повертає і текст: у корпусі це
/// <c>'В пределе норматива'</c>, <c>'Сверхнорматив'</c>, <c>'Превышение!!!'</c>
/// — значення, які потрапляють у текстову колонку звіту (02b §8).
/// </remarks>
public enum FormulaResultType : byte
{
    /// <summary>Число. Лягає в <c>calc.CalculationResult.Value decimal(34,16)</c>.</summary>
    Number = 0,

    /// <summary>Текст. Числової колонки не бачить.</summary>
    Text = 1
}

/// <summary>
/// Критичність незаповненої обов'язкової вхідної колонки методології
/// (директива «обов'язкові вхідні колонки методології», gate перед
/// збереженням).
/// </summary>
/// <remarks>
/// ⛔ Рівно два значення, не три. Людина відповіла явно (ASK директиви):
/// градації «блокує лише Submit, не проміжне збереження» не потрібно —
/// Block/Warn достатньо.
/// </remarks>
public enum RequiredInputSeverity : byte
{
    /// <summary>Незаповнена колонка блокує збереження комірки/рядка.</summary>
    Block = 0,

    /// <summary>Незаповнена колонка лише попереджає; збереження проходить.</summary>
    Warn = 1,

    /// <summary>
    /// ✎ D-578 (рішення людини 26.11, Q3): виняток методолога — поле, яке читає скрипт, може бути порожнім (виведена
    /// вимога знімається). Знімати виведену вимогу може лише методолог (чернетка методології), не адміністратор шаблону.
    /// </summary>
    Optional = 2,
}

/// <summary>
/// Рушій версії методології: формули (кілька типів об'єктів) чи один скрипт.
/// Старі версії лишаються <c>Formulas</c>, доки їх не перенесено; нові — <c>Script</c>.
/// </summary>
public enum MethodologyEngine : byte
{
    /// <summary>Формули, константи, правила — як було.</summary>
    Formulas = 0,

    /// <summary>Текст скрипта (<c>ScriptText</c>).</summary>
    Script = 1
}

/// <summary>
/// Арифметичний режим версії методології (ФВ-9.9). <c>Legacy</c> відтворює
/// арифметику чинної системи побітово і використовується лише заради сумісності.
/// </summary>
public enum NumericMode : byte
{
    Legacy = 0,
    Strict = 1
}

/// <summary>
/// Джерело календарних величин періоду (D-78). Різниця конвенцій змінює всі
/// числа при перерахунку в г/с і т/рік.
/// </summary>
public enum CalendarMode : byte
{
    /// <summary>Фактичний календар періоду.</summary>
    Actual = 0,
    /// <summary>Застаріле (рішення людини 2026-10-01): веде себе як <see cref="Actual"/> — рік 366/365 днів за календарем. Значення лишено для збережених даних.</summary>
    Fixed365 = 1,
    /// <summary>Місяць = 30 днів, рік = 360.</summary>
    Fixed360 = 2
}

/// <summary>Рівень деталізації трейсу розрахунку (ЗБР-3).</summary>
public enum TraceLevel : byte
{
    Off = 0,
    ErrorsOnly = 1,
    Full = 2
}

/// <summary>Транспорт до зовнішнього джерела (ФВ-11.2).</summary>
/// <remarks>
/// ⚠ Не всі значення ведуть у PI, і це головне, що тут варто знати.
/// <see cref="PiWebApi"/> і <see cref="PiSqlClient"/> — два транспорти до
/// ОДНОГО й того самого PI AF (D-47), а <see cref="Sql"/> — окрема база, яка
/// до PI не має стосунку взагалі.
/// </remarks>
public enum ExternalTransport : byte
{
    PiWebApi = 0,
    PiSqlClient = 1,

    /// <summary>Довільна SQL-база; іменований випадок — FLERT (ФВ-11.8).</summary>
    /// <remarks>
    /// ⛔ Це НЕ PI SQL DAS. <see cref="PiSqlClient"/> ходить у PI AF через
    /// RTQP-драйвер; тут — звичайний SQL Server, у якому немає ні елементів,
    /// ні шаблонів, ні атрибутів AF.
    /// <para>
    /// Доти, доки цього значення не було, джерело, яке не є PI, оголосити було
    /// нічим — тож FLERT лишався тим, чим і був у чинній системі: синонімами
    /// на чужий сервер усередині нашої ж схеми. Саме від цього відмовляється
    /// `B18` §14.5.
    /// </para>
    /// </remarks>
    Sql = 2
}

/// <summary>Як джерело входить у зовнішню систему (P-1126-SRCCRED). Числа лежать у базі — не перенумеровувати.</summary>
/// <remarks>
/// ⛔ <see cref="Windows"/> = 0 — умовчання колонки <c>ext.DataSource.AuthMode</c>: наявні рядки після міграції
/// ходять так само, як до неї (обліковим записом служби ECR), без жодного <c>UPDATE</c>.
/// </remarks>
public enum SourceAuthMode : byte
{
    /// <summary>Windows-автентифікація облікового запису служби ECR (як до P-1126-SRCCRED).</summary>
    Windows = 0,

    /// <summary>Логін і пароль, задані адміністратором (лише <c>PiSqlClient</c> і <c>Sql</c>).</summary>
    UserPassword = 1,
}

/// <summary>Режим роботи з редакцією SQL Server (АРХ-7).</summary>
public enum SqlEditionMode : byte
{
    Auto = 0,
    Standard = 1,
    Enterprise = 2
}

/// <summary>Фізична модель зберігання комірок таблиці (D-21).</summary>
public enum CellStorageMode : byte
{
    Normalized = 0,
    Hybrid = 1
}

/// <summary>
/// Чому значення виходу стало нулем (<c>H-24d-1</c>).
/// </summary>
/// <remarks>
/// ⛔ Чинна система маскує <c>NaN</c> і <c>±∞</c> у нуль **мовчки**
/// (<c>Utilities.cs:56-71</c>, <c>:102-105</c>): ані журналу, ані ознаки.
/// Число ми відтворюємо те саме — змінюється **тиша**. Директива обіцяє, що
/// таких випадків знайдеться чимало, і що це буде найцінніший побічний
/// результат міграції; знайти їх можна лише тоді, коли причина записана
/// поруч зі значенням.
///
/// ⚠ <c>DivideByZero</c> у переліку **немає**, і це замір, а не недогляд.
/// У подвійній точності <c>1/0</c> дає <c>+∞</c>, а не виняток
/// (<c>tests/Ecr.Legacy.Probe</c>, <c>docs/legacy-ncalc-1.3.8.md</c>) — тож
/// <c>catch (DivideByZeroException)</c> у чинному коді для ділення на нуль не
/// спрацьовує **ніколи**. Значення переліку, яке не може виникнути, — це
/// оголошений і недосяжний стан: воно з'явилося б у фільтрах звіту, дало б
/// нуль рядків і змусило б шукати причину там, де її немає.
/// </remarks>
public enum MaskedZeroReason : byte
{
    /// <summary>Маскування не було: значення пораховане.</summary>
    None = 0,

    /// <summary>Результат — <c>NaN</c>: невизначеність, а не число.</summary>
    NotANumber = 1,

    /// <summary>Результат — <c>±∞</c>: зокрема будь-яке ділення на нуль.</summary>
    Infinity = 2,
}

/// <summary>
/// Вид правила довідника (<c>ФВ-8.12</c>, директива №06 <c>H-10</c>).
/// </summary>
/// <remarks>
/// ⛔ Видів рівно <b>чотири</b>. П'ятим у <c>reference/design/07-data-model.md</c>
/// §340 стояв <c>ValidityWindow</c>, і тут його немає навмисно: вікно чинності —
/// це <b>поля запису</b> <c>ValidFrom</c>/<c>ValidTo</c> (<c>ФВ-8.5</c>), а не
/// правило. Директива №04 прибрала саме це помилкове посилання. Правило-дублер
/// дало б два джерела істини про чинність запису, і розійшлися б вони мовчки —
/// рівно на межі вікна, де ціна помилки найбільша.
///
/// ⚠ Не плутати з <see cref="PeriodAccessRuleKind.SourceWindow"/>: той
/// відповідає на питання «чи можна редагувати цю комірку в цьому місяці», а не
/// «чи цілісний запис довідника». Спільного між ними — лише слово «вікно».
/// </remarks>
public enum RegistryRuleKind : byte
{
    /// <summary>
    /// Поле обов'язкове за умови: <c>Indicator</c> обов'язковий, якщо
    /// <c>Type = 'Emission'</c> (<c>reference/design/12-reference-data.md</c>).
    /// </summary>
    RequiredWhen = 0,

    /// <summary>
    /// Унікальність у межах групи, а не всього довідника: код речовини
    /// унікальний усередині дозволу і повторюється між дозволами.
    /// </summary>
    UniqueWithin = 1,

    /// <summary>Довільний предикат над полями запису; діалект виразів ECR.</summary>
    Expression = 2,

    /// <summary>
    /// Умова, що дивиться в <b>інший</b> довідник: речовина дозволу мусить
    /// існувати в довіднику речовин.
    /// </summary>
    CrossRegistry = 3,
}

/// <summary>
/// Відношення поля-посилання <see cref="CellDataType.Lookup"/> до довідника-цілі
/// (<c>D-155</c>, FEATURE-REGISTRY-TABLES §4.8).
/// </summary>
/// <remarks>
/// ⛔ Композиція — ознака <b>поля</b>, а не окремої сутності зв'язку: рядок
/// дочірнього довідника має рівно одного батька, і його <c>ValueRefEntryId</c>
/// уже зберігається в <c>dic.RegistryValue</c>. Друга таблиця «батько → діти»
/// була б другим джерелом істини про те саме. Обмеження
/// <c>CK_RegField_Composition</c> не пускає композицію на поле іншого типу.
/// </remarks>
public enum RegistryRelationKind : byte
{
    /// <summary>Просте посилання: <c>GAS_COMPOSITION.COMPONENT</c> → <c>COMPONENT</c>.</summary>
    Reference = 0,

    /// <summary>
    /// Запис <b>є частиною</b> батька: рядок складу належить кейсу, видимий разом
    /// із ним і видаляється за <see cref="ParentDeletePolicy"/>.
    /// </summary>
    Composition = 1,
}

/// <summary>
/// Що стається з дочірніми записами композиції, коли видаляють батька
/// (<c>D-155</c>, FEATURE-REGISTRY-TABLES §4.8).
/// </summary>
public enum ParentDeletePolicy : byte
{
    /// <summary>Видалення батька з дітьми відхиляється (<c>ECR-REG-0409</c>).</summary>
    Restrict = 0,

    /// <summary>Діти логічно видаляються в тій самій транзакції, рекурсивно.</summary>
    Cascade = 1,
}

/// <summary>
/// Звідки береться код нового запису довідника (<c>D-157</c>).
/// </summary>
/// <remarks>
/// ⚠ <see cref="Auto"/> існує тому, що <c>EcrCode</c> приймає лише латиницю, а
/// природний ключ довідника буває кириличним («ТК-7 (700-701) лето») — код із
/// нього не зібрати. Тоді код — <c>E</c> + 9 цифр послідовності
/// <c>dic.RegistryEntryCodeSeq</c>, а запис знаходять за первинним ключем.
/// </remarks>
public enum RegistryCodeMode : byte
{
    /// <summary>Код задає користувач або імпорт.</summary>
    Manual = 0,

    /// <summary>Код видає послідовність <c>dic.RegistryEntryCodeSeq</c>.</summary>
    Auto = 1,
}

/// <summary>
/// Область формули методології (<c>D-176</c>, V-7 FEATURE-HSE301-VIEW §6.1).
/// </summary>
/// <remarks>
/// ⛔ <see cref="Substance"/> — нуль, і це не порядок оголошення, а вся суть
/// кроку: наявні формули й кожна нова без явної області поводяться рівно так,
/// як до появи колонки, — рахуються на кожну речовину.
/// </remarks>
public enum MethodologyFormulaScope : byte
{
    /// <summary>Рахується на кожну речовину методології — поведінка до <c>D-176</c>.</summary>
    Substance = 0,

    /// <summary>Рахується один раз на рядок, до циклу речовин.</summary>
    Row = 1,
}

/// <summary>
/// Вид рядка <c>calc.CalculationResult</c> (<c>D-175</c>, V-6 FEATURE-HSE301-VIEW §7.1).
/// </summary>
/// <remarks>
/// ⛔ <see cref="Output"/> — нуль: наявні результати — оголошені виходи, і
/// зрізи <c>rpt.*</c> беруть лише їх. Проміжне значення, яке без цього поля
/// потрапило б у зріз, змінило б його <c>ContentHash</c> (D-53).
/// </remarks>
public enum CalculationResultKind : byte
{
    /// <summary>Оголошений вихід методології.</summary>
    Output = 0,

    /// <summary>Значення видимої формули — проміжний результат.</summary>
    Intermediate = 1,
}

/// <summary>
/// Де лежить атрибут події джерела (FEATURE-HSE301-VIEW §4.7.1, §4.7.3; HQ-18).
/// </summary>
/// <remarks>
/// ⚠ Перелік один на домен і порт подій F4e (<c>SourceEventAttributeRef</c>): його
/// зберігає <c>ext.SourceEventFieldMap.AttributeScope</c> (<c>tinyint</c>), а домен
/// на Application посилатися не може, тому власного переліку в порту немає.
/// Текстове представлення області в запиті подій (E / P) розбирає адаптер.
/// </remarks>
public enum SourceEventAttributeScope : byte
{
    /// <summary>Атрибут самої події (Event Frame).</summary>
    Event = 0,

    /// <summary>Атрибут первинного елемента події, значення на момент її початку.</summary>
    PrimaryElement = 1,
}

/// <summary>
/// Звідки береться об'єм події (<c>ext.SourceEventMap.VolumeMode</c>,
/// FEATURE-HSE301-VIEW §4.7.5, V-19 → <c>D-188</c>).
/// </summary>
/// <remarks>
/// ⚠ Режим — дані, не код: перемикання між ними не потребує релізу.
/// </remarks>
public enum SourceEventVolumeMode : byte
{
    /// <summary>Об'єм уводиться руками — перехідний стан.</summary>
    None = 0,

    /// <summary>Атрибут події → колонка об'єму через мапінг поля з конверсією одиниць.</summary>
    EventAttribute = 1,

    /// <summary>Total витрати за вікном рядка (<c>ext.RowWindowMap</c>, §4.4).</summary>
    RowWindow = 2,
}

/// <summary>
/// Як значення атрибута події лягає в колонку
/// (<c>ext.SourceEventFieldMap.ValueKind</c>, FEATURE-HSE301-VIEW §4.7.3).
/// </summary>
public enum SourceEventValueKind : byte
{
    /// <summary>Значення як є (дата, число, текст).</summary>
    Direct = 0,

    /// <summary>Запис довідника Lookup-колонки — за кодом.</summary>
    LookupByCode = 1,

    /// <summary>Запис довідника — за назвою, без регістру й з обрізкою пробілів.</summary>
    LookupByName = 2,

    /// <summary>Запис довідника — за явною таблицею <c>ext.SourceEventValueMap</c>.</summary>
    ValueMap = 3,
}

/// <summary>
/// Стан зв'язку «подія джерела ↔ рядок» (<c>ext.SourceEventLink.Status</c>,
/// FEATURE-HSE301-VIEW §4.7.3–4.7.4).
/// </summary>
/// <remarks>
/// ⚠ У базі — текстом (<c>nvarchar(32)</c>), як <c>RowWindowValueStatus</c>: реєстр
/// читають і люди запитом із SSMS. Числа тут у базу не потрапляють.
/// Дозволені переходи — <c>SourceEventLink.IsTransitionAllowed</c>.
/// </remarks>
public enum SourceEventLinkStatus : byte
{
    /// <summary>Рядок записано, усі значення зіставлено.</summary>
    Synced = 0,

    /// <summary>Подія ще триває (<c>EndUtc = null</c>) — рядка немає.</summary>
    Open = 1,

    /// <summary>Джерело цього разу подію не повернуло; рядок лишається як є.</summary>
    Missing = 2,

    /// <summary>Період закритий — нічого не записано.</summary>
    PeriodClosed = 3,

    /// <summary>Початок прив'язаної події переїхав в інший місяць; рядок не перенесено.</summary>
    PeriodChanged = 4,

    /// <summary>Екземпляра періоду ще немає — повтор наступним прогоном.</summary>
    PeriodNotOpen = 5,

    /// <summary>Рядок записано, але частину значень не зіставлено з довідником.</summary>
    Unmapped = 6,

    /// <summary>Стеля <c>MaxDynamicRows</c> таблиці — рядок не створено.</summary>
    RowLimit = 7,
}

/// <summary>Вид сутності збору в джерелі (<c>ext.SourceEntity.Kind</c>, <c>D-597</c>, DESIGN-PI-FLOW §1).</summary>
/// <remarks>
/// ⛔ Значення збережені в БД (tinyint) — не перенумеровувати. Типове в БД — <see cref="Element"/>: так наявні рядки
/// читаються як раніше (корінь збору й синку). <see cref="Unclassified"/> — рядок, який команда перенесення не змогла
/// віднести до виду (DESIGN §1, AC-R).
/// </remarks>
public enum SourceEntityKind : byte
{
    /// <summary>Елемент AF (екземпляр шаблону) або тег PI Web API — наявний вид.</summary>
    Element = 0,

    /// <summary>Атрибут конкретного елемента: код <c>елемент|атрибут</c>, власник — елемент.</summary>
    Attribute = 1,

    /// <summary>Шаблон елементів: елемент = запис довідника.</summary>
    ElementTemplate = 2,

    /// <summary>Атрибут шаблону: код <c>шаблон|атрибут</c>; при зборі розгортається на всі елементи шаблону.</summary>
    TemplateAttribute = 3,

    /// <summary>Вʼюха <c>Category</c> над шаблоном.</summary>
    TemplateView = 4,

    /// <summary>Шаблон event frames: рядки динамічної таблиці документа.</summary>
    EventTemplate = 5,

    /// <summary>Атрибут шаблону event frames: колонка таблиці подій.</summary>
    EventTemplateAttribute = 6,

    /// <summary>Наявний рядок, вид якого не визначено.</summary>
    Unclassified = 7,
}

/// <summary>
/// ✎ integ-pi-source-wizard (AC-2): роль колонки вʼюхи / запиту / атрибута шаблону в сутності збору. Колонка без ролі не
/// читається («not read»).
/// </summary>
public enum SourceColumnRole : byte
{
    /// <summary>Ключ події чи елемента — ідентифікує рядок між читаннями.</summary>
    Key = 1,

    /// <summary>Початок події — визначає місяць (рішення людини 11.12).</summary>
    Start = 2,

    /// <summary>Кінець події.</summary>
    End = 3,

    /// <summary>Час зміни в джерелі — водяний знак дельти (читаємо лише змінене).</summary>
    ChangedAt = 4,

    /// <summary>Значення, яке зіставляється зі словником ECR.</summary>
    Dimension = 5,

    /// <summary>Числове значення.</summary>
    Value = 6,

    /// <summary>Текст (зберігається, у розрахунок не йде).</summary>
    Text = 7,
}

/// <summary>
/// Як сутність збору читає джерело (integ-pi-source-wizard, lane 2). <c>null</c> у сутності — наявні рядки, поведінка
/// без змін.
/// </summary>
public enum SourceReadMethod : byte
{
    /// <summary>Вʼюха <c>[Master].[Category].[…]</c> (RTQP).</summary>
    View = 1,

    /// <summary>Шаблон подій чи елементів AF (наявний запит за шаблоном).</summary>
    Template = 2,

    /// <summary>Власний запит <c>SELECT</c> (лише читання, <c>D-44</c>).</summary>
    Sql = 3,
}

/// <summary>
/// ✎ all1217-pi-data-flow: стан ідентифікатора елемента AF сутності збору (<c>ext.SourceEntity.ElementIdState</c>).
/// </summary>
/// <remarks>
/// ⛔ Значення збережені в БД (tinyint) — не перенумеровувати. Імена елементів AF не унікальні (на живому джерелі —
/// два елементи з тим самим іменем у різних гілках), тому збір адресує елемент його ID; ім'я й шлях — лише для показу.
/// Неоднозначне ім'я система НЕ вгадує — позначає <see cref="Ambiguous"/> і дає адміністратору перелік кандидатів.
/// </remarks>
public enum SourceElementIdState : byte
{
    /// <summary>ID ще не визначено (наявний рядок до звірки) — збір за іменем, як раніше.</summary>
    Unresolved = 0,

    /// <summary>ID визначено: однозначне ім'я, вибір у каталозі за ID або вибір адміністратора.</summary>
    Resolved = 1,

    /// <summary>За іменем кілька елементів — збір відмовляє, доки адміністратор не обере один.</summary>
    Ambiguous = 2,

    /// <summary>За іменем елемента в джерелі немає.</summary>
    NotFound = 3,
}
