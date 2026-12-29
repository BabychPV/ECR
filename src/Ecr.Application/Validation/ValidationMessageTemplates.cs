using System.Globalization;
using Ecr.Application.Localization;

namespace Ecr.Application.Validation;

/// <summary>
/// Шаблони повідомлень двигуна валідації (Check, структурні порушення, зламане правило) за ключем каталогу:
/// ключ + підстановки зберігаються в <see cref="ValidationMessage"/>, текст мовою читача збирається НА ЧИТАННІ
/// (T2-07 / T3-03 / T4-06).
/// </summary>
/// <remarks>
/// ⚠ Два місця правди, з навмисною роллю кожного: рядки <c>sys_ecr.UiString</c> (секція <c>COLL:an42vm</c>
/// у <c>09-seed.sql</c>) — те, що бачить читач і що може поправити адміністратор; шаблони тут — текст ПРИ
/// СТВОРЕННІ повідомлення (синхронні <c>ValidateCell</c>/<c>ValidateScope</c> не мають каталогу) і запасний
/// текст читання, коли ключа в каталозі немає. Збіг двох мов-наборів тримає архітектурний сторож
/// <c>ValidationTemplateSeedTests</c>.
/// </remarks>
public static class ValidationMessageTemplates
{
    /// <summary>Check: значення колонок не сходяться в межах допуску.</summary>
    public const string CheckMismatch = "validation.check.mismatch";

    /// <summary>Check без ключів при приймачі не з одного рядка: нічого не порівняно (A2-03, інформація).</summary>
    public const string CheckNoKeys = "validation.check.noKeys";

    /// <summary>
    /// Check з ідентифікацією рядка джерела (A2-04): кілька рядків джерела проти одного рядка приймача давали
    /// однакові тексти. <see cref="CheckMismatch"/> лишається для збережених раніше результатів (їх підстановки
    /// не мають <c>sourceRow</c>).
    /// </summary>
    public const string CheckMismatchRow = "validation.check.mismatchRow";

    /// <summary>Added to a comparison with another sheet when a submission is refused: where the other number is.</summary>
    public const string CheckOtherSheet = "validation.check.otherSheet";

    /// <summary>Обов'язкова колонка без значення.</summary>
    public const string ColumnRequired = "validation.column.required";

    /// <summary>Більше десяткових знаків, ніж дозволяє колонка.</summary>
    public const string ColumnScale = "validation.column.scale";

    /// <summary>Значення не вміщується в точність колонки.</summary>
    public const string ColumnPrecision = "validation.column.precision";

    /// <summary>Текст довший за стовпець сховища (<c>ColumnDef.MaxStringLength</c>).</summary>
    public const string ColumnMaxLength = "validation.column.maxLength";

    /// <summary>Вираз правила не розбирається.</summary>
    public const string RuleParseError = "validation.rule.parseError";

    /// <summary>Правило не дало логічної відповіді.</summary>
    public const string RuleNotLogical = "validation.rule.notLogical";

    /// <summary>Правило не обчислилося: формула завелика для одного обчислення (бюджет кроків або глибини).</summary>
    public const string RuleBudget = "validation.rule.budget";

    /// <summary>Rule (h4): the row's permit does not cover months that hold data.</summary>
    public const string PermitMonthsNotCovered = "validation.permit.monthsNotCovered";

    /// <summary>Rule (h4): the header (Contract tab) permit does not cover months the document holds data in.</summary>
    public const string PermitHeaderMonthsNotCovered = "validation.permit.headerMonthsNotCovered";

    /// <summary>Rule (h), human 08.11: the permit covers a month with data only partly — a non-blocking note.</summary>
    public const string PermitPartialMonth = "validation.permit.partialMonth";

    /// <summary>Feature (j) j3: a month shared by two permits of the row holds one value — must be split; blocks Submit.</summary>
    public const string PermitSplitNeeded = "validation.permit.splitNeeded";

    /// <summary>F04: the month is divided, but a person has put another number in place of the formula's one; blocks Submit.</summary>
    public const string PermitSplitDiffers = "validation.permit.splitDiffers";

    /// <summary>F200: the parts of a calculated number no longer give it; a Warning, the report counts the number whole.</summary>
    public const string PermitPartsOutOfDate = "validation.permit.partsOutOfDate";

    /// <summary>✎ C-1 (D-475): власна помилка формули комірки — блокує подання.</summary>
    public const string FormulaError = "validation.formula.error";

    /// <summary>✎ C-1 (D-475): комірка не оновлена через помилку в іншій — блокує подання.</summary>
    public const string FormulaErrorBlocked = "validation.formula.blocked";

    /// <summary>
    /// Human 08.11 («Попередження», F13-p210): the row's permit does not cover months holding only CALCULATED values — a
    /// non-blocking Warning; the fix is the permit, not the values (calculated values cannot be cleared).
    /// </summary>
    public const string PermitCalculatedNotCovering = "validation.permit.calculatedNotCovering";

    /// <summary>The same as <see cref="PermitCalculatedNotCovering"/> when exactly one month is named («that month»).</summary>
    public const string PermitCalculatedNotCoveringOne = "validation.permit.calculatedNotCoveringOne";

    /// <summary>
    /// Human 08.11 («Попередження»): the header (Contract tab) permit does not cover months of the document holding only
    /// CALCULATED values — a non-blocking Warning; the fix is the permit.
    /// </summary>
    public const string PermitHeaderCalculatedNotCovering = "validation.permit.headerCalculatedNotCovering";

    /// <summary>The same as <see cref="PermitHeaderCalculatedNotCovering"/> when exactly one month is named.</summary>
    public const string PermitHeaderCalculatedNotCoveringOne = "validation.permit.headerCalculatedNotCoveringOne";

    /// <summary>✎ 25.11: обов'язкова колонка однієї методології не заповнена (<c>ECR-CALC-0437</c>).</summary>
    public const string RequiredInputOne = "validation.methodology.requiredInput";

    /// <summary>✎ 25.11: та сама колонка потрібна кільком методологіям — одне повідомлення з переліком.</summary>
    public const string RequiredInputMany = "validation.methodology.requiredInputMany";

    /// <summary>✎ D-577 (огляд H4): знахідок порожніх входів методологій більше за стелю результату — решта одним числом.</summary>
    public const string RequiredInputMore = "validation.methodology.requiredInputMore";

    /// <summary>✎ 25.11: колонку вимоги методології не знайдено у версії шаблону (C1) — перевірку пропущено.</summary>
    public const string RequiredInputUnmapped = "validation.methodology.requiredInputUnmapped";

    /// <summary>
    /// ✎ R3 F2 (AC-6, P-1129-STATUSREQ): колонка статусу правила таблиці «Rows excluded when» порожня в рядку з даними —
    /// рядок не рахується; блокує подання (<c>ECR-CALC-0437</c>), не збереження.
    /// </summary>
    public const string RowStatusRequired = "validation.table.rowStatusRequired";

    /// <summary>✎ 25.11: правило доступу «лише читання» (<c>PeriodAccessRules</c>, підтвердження в сітці).</summary>
    public const string AccessReadOnly = "validation.access.readOnly";

    /// <summary>✎ 25.11: рядок-заголовок не заповнюється.</summary>
    public const string AccessHeaderRow = "validation.access.headerRow";

    /// <summary>✎ 25.11: період поза вікном введення.</summary>
    public const string AccessPeriodOutsideWindow = "validation.access.periodOutsideWindow";

    /// <summary>✎ 25.11: період далі за «поточний ± N».</summary>
    public const string AccessPeriodTooFar = "validation.access.periodTooFar";

    /// <summary>✎ 25.11: місяць поза строком дії запису довідника (дозволу).</summary>
    public const string AccessMonthOutsideValidity = "validation.access.monthOutsideValidity";

    /// <summary>✎ 25.11: спрацювала умова правила доступу.</summary>
    public const string AccessExpression = "validation.access.expression";

    /// <summary>F82: a number outside the least and the greatest number of its unit.</summary>
    public const string UnitOutside = "validation.unit.outside";

    /// <summary>The same for a unit with a least number only.</summary>
    public const string UnitBelow = "validation.unit.below";

    /// <summary>The same for a unit with a greatest number only.</summary>
    public const string UnitAbove = "validation.unit.above";

    /// <summary><see cref="UnitOutside"/> in a cell nobody can edit in a document: a read-only one, or one a source fills in.</summary>
    public const string UnitLockedOutside = "validation.unit.lockedOutside";

    /// <summary><see cref="UnitBelow"/> in a cell nobody can edit in a document.</summary>
    public const string UnitLockedBelow = "validation.unit.lockedBelow";

    /// <summary><see cref="UnitAbove"/> in a cell nobody can edit in a document.</summary>
    public const string UnitLockedAbove = "validation.unit.lockedAbove";

    /// <summary>F82: how many numbers outside the limits are not named one by one.</summary>
    public const string UnitMore = "validation.unit.more";

    private static readonly Dictionary<string, (string En, string Ru, string Kz)> Table = new(StringComparer.Ordinal)
    {
        [UnitOutside] = (
            "{row}, {column}: {value} {unit} is not possible, allowed is {min} – {max}. Correct the value, or the unit in the template if it is wrong.",
            "{row}, {column}: значение {value} {unit} невозможно, допустимо {min} – {max}. Исправьте значение или единицу в шаблоне, если она неверна.",
            "{row}, {column}: {value} {unit} мәні мүмкін емес, рұқсат етілгені: {min} – {max}. Мәнді немесе қате болса, үлгідегі бірлікті түзетіңіз."),
        [UnitBelow] = (
            "{row}, {column}: {value} {unit} is not possible, allowed is from {min}. Correct the value, or the unit in the template if it is wrong.",
            "{row}, {column}: значение {value} {unit} невозможно, допустимо от {min}. Исправьте значение или единицу в шаблоне, если она неверна.",
            "{row}, {column}: {value} {unit} мәні мүмкін емес, рұқсат етілгені: {min} және одан жоғары. Мәнді немесе қате болса, үлгідегі бірлікті түзетіңіз."),
        [UnitAbove] = (
            "{row}, {column}: {value} {unit} is not possible, allowed is up to {max}. Correct the value, or the unit in the template if it is wrong.",
            "{row}, {column}: значение {value} {unit} невозможно, допустимо до {max}. Исправьте значение или единицу в шаблоне, если она неверна.",
            "{row}, {column}: {value} {unit} мәні мүмкін емес, рұқсат етілгені: {max} және одан төмен. Мәнді немесе қате болса, үлгідегі бірлікті түзетіңіз."),
        [UnitLockedOutside] = (
            "{row}, {column}: {value} {unit} is not possible, allowed is {min} – {max}. This cell can't be edited in the document: correct the number in its source, or ask the template administrator to check the cell, its unit and the limits of the unit.",
            "{row}, {column}: значение {value} {unit} невозможно, допустимо {min} – {max}. Эту ячейку нельзя изменить в документе: исправьте число в источнике или попросите администратора шаблона проверить ячейку, её единицу и границы единицы.",
            "{row}, {column}: {value} {unit} мәні мүмкін емес, рұқсат етілгені: {min} – {max}. Бұл ұяшықты құжатта өзгерту мүмкін емес: санды дереккөзде түзетіңіз немесе үлгі әкімшісінен ұяшықты, оның бірлігін және бірлік шектерін тексеруді сұраңыз."),
        [UnitLockedBelow] = (
            "{row}, {column}: {value} {unit} is not possible, allowed is from {min}. This cell can't be edited in the document: correct the number in its source, or ask the template administrator to check the cell, its unit and the limits of the unit.",
            "{row}, {column}: значение {value} {unit} невозможно, допустимо от {min}. Эту ячейку нельзя изменить в документе: исправьте число в источнике или попросите администратора шаблона проверить ячейку, её единицу и границы единицы.",
            "{row}, {column}: {value} {unit} мәні мүмкін емес, рұқсат етілгені: {min} және одан жоғары. Бұл ұяшықты құжатта өзгерту мүмкін емес: санды дереккөзде түзетіңіз немесе үлгі әкімшісінен ұяшықты, оның бірлігін және бірлік шектерін тексеруді сұраңыз."),
        [UnitLockedAbove] = (
            "{row}, {column}: {value} {unit} is not possible, allowed is up to {max}. This cell can't be edited in the document: correct the number in its source, or ask the template administrator to check the cell, its unit and the limits of the unit.",
            "{row}, {column}: значение {value} {unit} невозможно, допустимо до {max}. Эту ячейку нельзя изменить в документе: исправьте число в источнике или попросите администратора шаблона проверить ячейку, её единицу и границы единицы.",
            "{row}, {column}: {value} {unit} мәні мүмкін емес, рұқсат етілгені: {max} және одан төмен. Бұл ұяшықты құжатта өзгерту мүмкін емес: санды дереккөзде түзетіңіз немесе үлгі әкімшісінен ұяшықты, оның бірлігін және бірлік шектерін тексеруді сұраңыз."),
        [UnitMore] = (
            "{count} more numbers outside the limits of their unit are not listed. Correct the listed ones, then check again.",
            "Ещё чисел вне границ своей единицы: {count} (не показаны). Исправьте показанные и повторите проверку.",
            "Бірлігінің шектерінен тыс тағы {count} сан көрсетілмеген. Көрсетілгендерін түзетіп, тексеруді қайталаңыз."),
        [AccessReadOnly] = (
            "Access rule: read only.",
            "Правило доступа: только чтение.",
            "Қол жеткізу ережесі: тек оқу."),
        [AccessHeaderRow] = (
            "A header row is not filled in.",
            "Строка-заголовок не заполняется.",
            "Тақырып жолы толтырылмайды."),
        [AccessPeriodOutsideWindow] = (
            "Period {period} is outside the data entry window.",
            "Период {period} вне окна ввода.",
            "{period} кезеңі енгізу терезесінен тыс."),
        [AccessPeriodTooFar] = (
            "Period {period} is more than {offset} away from the current period {current}.",
            "Период {period} дальше, чем на {offset} от текущего {current}.",
            "{period} кезеңі ағымдағы {current} кезеңінен {offset} кезеңнен артық қашықта."),
        [AccessMonthOutsideValidity] = (
            "{month} is outside the validity period ({from} — {to}).",
            "{month}: вне срока действия ({from} — {to}).",
            "{month} кезеңі жарамдылық мерзімінен тыс ({from} — {to})."),
        [AccessExpression] = (
            "Access rule: {expression}.",
            "Правило доступа: {expression}.",
            "Қол жеткізу ережесі: {expression}."),
        [RequiredInputMore] = (
            "{count} more empty required input(s) of methodologies are not listed.",
            "Ещё незаполненных обязательных входов методологий: {count} (не показаны).",
            "Әдістемелердің тағы {count} толтырылмаған міндетті кірісі көрсетілмеген."),
        [RequiredInputOne] = (
            "Column \"{column}\" is required for methodology {methodologies}.",
            "Колонка «{column}» обязательна для методологии {methodologies}.",
            "«{column}» бағаны {methodologies} әдістемесі үшін міндетті."),
        [RequiredInputMany] = (
            "Column \"{column}\" is required for methodologies {methodologies}.",
            "Колонка «{column}» обязательна для методологий {methodologies}.",
            "«{column}» бағаны {methodologies} әдістемелері үшін міндетті."),
        [RowStatusRequired] = (
            "Column \"{column}\" is required: a row with data and an empty status is not counted in the calculation.",
            "Колонка «{column}» обязательна: строка с данными и пустым статусом не учитывается в расчёте.",
            "«{column}» бағаны міндетті: деректері бар және мәртебесі бос жол есепке алынбайды."),
        [RequiredInputUnmapped] = (
            "A required column of the methodology is not in this template version; the check was skipped.",
            "Обязательной колонки методологии нет в этой версии шаблона; проверка пропущена.",
            "Әдістеменің міндетті бағаны шаблонның бұл нұсқасында жоқ; тексеру өткізіп жіберілді."),
        [PermitHeaderCalculatedNotCovering] = (
            "Header field \"{column}\": permit {permit} is valid {validity} and does not cover the periods the document holds calculated values in: {months}. Saving and submitting are allowed. Pick a permit valid in those periods or extend the permit's validity.",
            "Поле шапки «{column}»: разрешение {permit} действует {validity} и не покрывает периоды, за которые в документе есть вычисленные значения: {months}. Сохранение и подача разрешены. Выберите разрешение, действующее в эти периоды, или продлите срок действия разрешения.",
            "«{column}» тақырып өрісі: {permit} рұқсаты {validity} аралығында жарамды және құжатта есептелген мәндері бар кезеңдерді қамтымайды: {months}. Сақтауға және тапсыруға болады. Осы кезеңдерде жарамды рұқсатты таңдаңыз немесе рұқсаттың жарамдылық мерзімін ұзартыңыз."),
        [PermitHeaderCalculatedNotCoveringOne] = (
            "Header field \"{column}\": permit {permit} is valid {validity} and does not cover the period the document holds calculated values in: {months}. Saving and submitting are allowed. Pick a permit valid in that period or extend the permit's validity.",
            "Поле шапки «{column}»: разрешение {permit} действует {validity} и не покрывает период, за который в документе есть вычисленные значения: {months}. Сохранение и подача разрешены. Выберите разрешение, действующее в этом периоде, или продлите срок действия разрешения.",
            "«{column}» тақырып өрісі: {permit} рұқсаты {validity} аралығында жарамды және құжатта есептелген мәндері бар кезеңді қамтымайды: {months}. Сақтауға және тапсыруға болады. Осы кезеңде жарамды рұқсатты таңдаңыз немесе рұқсаттың жарамдылық мерзімін ұзартыңыз."),
        [PermitCalculatedNotCovering] = (
            "Permit {permit} (column \"{column}\") is valid {validity} and does not cover the periods with calculated values: {months}. Saving and submitting are allowed. Pick a permit valid in those periods or extend the permit's validity.",
            "Разрешение {permit} (колонка «{column}») действует {validity} и не покрывает периоды с вычисленными значениями: {months}. Сохранение и подача разрешены. Выберите разрешение, действующее в эти периоды, или продлите срок действия разрешения.",
            "{permit} рұқсаты («{column}» бағаны) {validity} аралығында жарамды және есептелген мәндері бар кезеңдерді қамтымайды: {months}. Сақтауға және тапсыруға болады. Осы кезеңдерде жарамды рұқсатты таңдаңыз немесе рұқсаттың жарамдылық мерзімін ұзартыңыз."),
        [PermitCalculatedNotCoveringOne] = (
            "Permit {permit} (column \"{column}\") is valid {validity} and does not cover the period with calculated values: {months}. Saving and submitting are allowed. Pick a permit valid in that period or extend the permit's validity.",
            "Разрешение {permit} (колонка «{column}») действует {validity} и не покрывает период с вычисленными значениями: {months}. Сохранение и подача разрешены. Выберите разрешение, действующее в этом периоде, или продлите срок действия разрешения.",
            "{permit} рұқсаты («{column}» бағаны) {validity} аралығында жарамды және есептелген мәндері бар кезеңді қамтымайды: {months}. Сақтауға және тапсыруға болады. Осы кезеңде жарамды рұқсатты таңдаңыз немесе рұқсаттың жарамдылық мерзімін ұзартыңыз."),
        [FormulaError] = (
            "{column}: formula error {code} — the value was not recalculated (the last correct value is kept). Submit is blocked until the formula calculates.",
            "{column}: ошибка формулы {code} — значение не пересчитано (оставлено последнее правильное). Подача заблокирована, пока формула не рассчитается.",
            "{column}: формула қатесі {code} — мән қайта есептелмеді (соңғы дұрыс мән қалдырылды). Формула есептелмейінше тапсыру бұғатталған."),
        [FormulaErrorBlocked] = (
            "{column}: not updated because of a formula error in {source}. Submit is blocked until it is fixed.",
            "{column}: не обновлено из-за ошибки формулы в {source}. Подача заблокирована до исправления.",
            "{column}: {source} ішіндегі формула қатесіне байланысты жаңартылмады. Түзетілгенше тапсыру бұғатталған."),
        [PermitSplitNeeded] = (
            "{month} ({column}): the period is shared by permits {permits}, but holds one value. Split the period — enter the part for each permit; Submit is blocked until then.",
            "{month} ({column}): период разделён между разрешениями {permits}, но введено одно значение. Разделите период — введите часть для каждого разрешения; до этого подача заблокирована.",
            "{month} ({column}): кезең {permits} рұқсаттары арасында бөлінген, бірақ бір мән енгізілген. Кезеңді бөліңіз — әр рұқсат үшін бөлікті енгізіңіз; оған дейін тапсыру бұғатталған."),
        [PermitSplitDiffers] = (
            "{month} ({column}): the period is shared by permits {permits}; the number is {number}, its parts give {entered}, the difference is {difference}. Open the cell and divide the number again, so that the parts give it exactly; Submit is blocked until then.",
            "{month} ({column}): период разделён между разрешениями {permits}; число равно {number}, его части дают {entered}, разница {difference}. Откройте ячейку и разделите число заново, чтобы части давали его точно; до этого подача заблокирована.",
            "{month} ({column}): кезең {permits} рұқсаттары арасында бөлінген; сан {number} тең, оның бөліктері {entered} береді, айырма {difference}. Ұяшықты ашып, бөліктер санды дәл беретіндей етіп қайта бөліңіз; оған дейін тапсыру бұғатталған."),
        [PermitPartsOutOfDate] = (
            "{month} ({column}): the calculated number was divided between permits, and then it changed: the parts give {entered}, the number is {calculated}. The report counts it whole to {permit}, in force at the end of the period. Open the cell and divide the number again.",
            "{month} ({column}): вычисленное число разделили между разрешениями, а потом оно изменилось: части дают {entered}, число равно {calculated}. Отчёт целиком учитывает его для {permit}, действующего в конце периода. Откройте ячейку и разделите число заново.",
            "{month} ({column}): есептелген сан рұқсаттар арасында бөлінген, кейін ол өзгерді: бөліктер {entered} береді, сан {calculated} тең. Есеп оны кезең соңында жарамды {permit} рұқсатына толығымен есептейді. Ұяшықты ашып, санды қайта бөліңіз."),
        [PermitPartialMonth] = (
            "Permit {permit} (column \"{column}\") is valid only {days} in period {month}: the values of that period are accepted, but the permit covers those days only.",
            "Разрешение {permit} (колонка «{column}») действует только {days} в периоде {month}: значения этого периода приняты, но разрешение покрывает только эти дни.",
            "{permit} рұқсаты («{column}» бағаны) {month} кезеңінде тек {days} аралығында жарамды: осы кезеңнің мәндері қабылданды, бірақ рұқсат тек осы күндерді қамтиды."),
        [PermitMonthsNotCovered] = (
            "Permit {permit} (column \"{column}\") is valid {validity} and does not cover the periods with data: {months}. Pick a permit valid in those periods, clear the values in those periods, or extend the permit's validity.",
            "Разрешение {permit} (колонка «{column}») действует {validity} и не покрывает периоды с данными: {months}. Выберите разрешение, действующее в эти периоды, очистите значения за эти периоды или продлите срок действия разрешения.",
            "{permit} рұқсаты («{column}» бағаны) {validity} аралығында жарамды және деректері бар кезеңдерді қамтымайды: {months}. Осы кезеңдерде жарамды рұқсатты таңдаңыз, осы кезеңдердегі мәндерді тазалаңыз немесе рұқсаттың жарамдылық мерзімін ұзартыңыз."),
        [PermitHeaderMonthsNotCovered] = (
            "Header field \"{column}\": permit {permit} is valid {validity} and does not cover the periods the document holds data in: {months}. Pick a permit valid in those periods, clear the values in those periods, or extend the permit's validity.",
            "Поле шапки «{column}»: разрешение {permit} действует {validity} и не покрывает периоды, за которые в документе есть данные: {months}. Выберите разрешение, действующее в эти периоды, очистите значения за эти периоды или продлите срок действия разрешения.",
            "«{column}» тақырып өрісі: {permit} рұқсаты {validity} аралығында жарамды және құжатта деректері бар кезеңдерді қамтымайды: {months}. Осы кезеңдерде жарамды рұқсатты таңдаңыз, осы кезеңдердегі мәндерді тазалаңыз немесе рұқсаттың жарамдылық мерзімін ұзартыңыз."),
        [CheckMismatch] = (
            "Check: {left} = {leftValue} does not match {right} = {rightValue}: deviation {deviation}, allowed {allowed} ({kind}).",
            "Сверка: {left} = {leftValue} не сходится с {right} = {rightValue}: отклонение {deviation}, допустимо {allowed} ({kind}).",
            "Салыстыру: {left} = {leftValue} мәні {right} = {rightValue} мәніне сәйкес келмейді: ауытқу {deviation}, рұқсат етілгені {allowed} ({kind})."),
        [CheckNoKeys] = (
            "A Check without keys compares only when the receiving table has exactly one row; it has {targetRows}, so nothing was compared. Unknown row matching fields are ignored.",
            "Сверка без ключей сравнивает только при ровно одной строке таблицы-приёмника; в ней строк: {targetRows}, поэтому ничего не сравнивалось. Неизвестные поля сопоставления строк игнорируются.",
            "Кілтсіз салыстыру қабылдағыш кестеде дәл бір жол болғанда ғана жұмыс істейді; онда {targetRows} жол бар, сондықтан ештеңе салыстырылмады. Жолдарды сәйкестендірудің белгісіз өрістері еленбейді."),
        [CheckMismatchRow] = (
            "Check: {left} = {leftValue} (source row {sourceRow}) does not match {right} = {rightValue}: deviation {deviation}, allowed {allowed} ({kind}).",
            "Сверка: {left} = {leftValue} (строка источника {sourceRow}) не сходится с {right} = {rightValue}: отклонение {deviation}, допустимо {allowed} ({kind}).",
            "Салыстыру: {left} = {leftValue} (дереккөз жолы {sourceRow}) мәні {right} = {rightValue} мәніне сәйкес келмейді: ауытқу {deviation}, рұқсат етілгені {allowed} ({kind})."),
        [CheckOtherSheet] = (
            "The other number is in table \"{table}\" of sheet \"{sheet}\".",
            "Второе число — в таблице «{table}» листа «{sheet}».",
            "Екінші сан «{sheet}» парағының «{table}» кестесінде."),
        [ColumnRequired] = (
            "Column \"{column}\" is required.",
            "Колонка «{column}» обязательна.",
            "«{column}» бағаны міндетті."),
        [ColumnScale] = (
            "Column \"{column}\" allows at most {scale} decimal places.",
            "Колонка «{column}» допускает не более {scale} знаков после запятой.",
            "«{column}» бағанында үтірден кейін {scale} таңбадан артық болмауы керек."),
        [ColumnPrecision] = (
            "The value does not fit the precision of column \"{column}\" ({precision} digits).",
            "Значение не помещается в точность колонки «{column}» ({precision} цифр).",
            "Мән «{column}» бағанының дәлдігіне ({precision} сан) сыймайды."),
        [ColumnMaxLength] = (
            "The text in column \"{column}\" is longer than {maxLength} characters ({actualLength}).",
            "Текст в колонке «{column}» длиннее {maxLength} символов ({actualLength}).",
            "«{column}» бағанындағы мәтін {maxLength} таңбадан ұзын ({actualLength})."),
        [RuleParseError] = (
            "Rule '{rule}' does not parse: {detail}",
            "Правило '{rule}' не разбирается: {detail}",
            "'{rule}' ережесі талдана алмайды: {detail}"),
        [RuleNotLogical] = (
            "Rule '{rule}' did not return a logical answer: {reason}",
            "Правило '{rule}' не дало логического ответа: {reason}",
            "'{rule}' ережесі логикалық жауап бермеді: {reason}"),
        [RuleBudget] = (
            "Rule '{rule}' could not be evaluated: the formula is too large for one calculation (more than 20,000 steps or 96 nesting levels). Split it into several calculated columns.",
            "Правило '{rule}' не удалось вычислить: формула слишком велика для одного расчёта (больше 20 000 шагов или 96 уровней вложенности). Разбейте её на несколько вычисляемых колонок.",
            "'{rule}' ережесін есептеу мүмкін болмады: формула бір есептеу үшін тым үлкен (20 000 қадамнан немесе 96 ену деңгейінен артық). Оны бірнеше есептелетін бағанға бөліңіз."),
    };

    /// <summary>Усі ключі шаблонів (для сторожа збігу з сідом).</summary>
    public static IReadOnlyCollection<string> Keys => Table.Keys;

    /// <summary>Шаблон мовою; невідома мова — англійська; невідомий ключ — <c>null</c>.</summary>
    /// <param name="key">Ключ.</param>
    /// <param name="language"><c>en</c>/<c>ru</c>/<c>kz</c>.</param>
    public static string? Template(string key, string? language)
        => Table.TryGetValue(key, out var t)
            ? language switch { "ru" => t.Ru, "kz" => t.Kz, _ => t.En }
            : null;

    /// <summary>The column of the message in its text.</summary>
    public const string ColumnParam = "column";

    private const string SourceParam = "source";

    /// <summary>
    /// Texts whose <c>{column}</c> is not the column the message stands at: the permit column of a finding at a month, a field of the
    /// header. Their name is stored in all languages (<see cref="Localization.MessageNames.Store"/>).
    /// </summary>
    private static readonly HashSet<string> OtherColumn = new(StringComparer.Ordinal)
    {
        PermitPartialMonth, PermitHeaderMonthsNotCovered, PermitHeaderCalculatedNotCovering, PermitHeaderCalculatedNotCoveringOne,
    };

    /// <summary>Готовий текст ключа з підстановками мовою; невідомий ключ — сам ключ.</summary>
    /// <param name="key">Ключ.</param>
    /// <param name="language">Мова.</param>
    /// <param name="parameters">Підстановки.</param>
    public static string Render(string key, string? language, IReadOnlyDictionary<string, string> parameters)
        => UiStringResolver.Format(Template(key, language) ?? key, Readable(key, Localization.MessageNames.FromStorage(parameters, language), language, null));

    /// <summary>
    /// Повідомлення мовою читача: текст каталогу за <see cref="ValidationMessage.MessageKey"/> із підстановками
    /// <see cref="ValidationMessage.Params"/>; ключа немає в каталозі — запасний шаблон тут; повідомлення без
    /// ключа (старий результат, текст правила) чи без підстановок — без змін.
    /// </summary>
    /// <param name="message">Збережене повідомлення (вже пройшло маскування прихованого).</param>
    /// <param name="language">Мова читача.</param>
    /// <param name="catalog">Каталог мови читача; <c>null</c> — лише запасні шаблони.</param>
    /// <param name="columnName">
    /// Name of the column of the message in the language of the reader (<see cref="ValidationColumnHeaders.Reader"/>). The stored one is
    /// in the language of whoever ran the check, or a code in an older result. <c>null</c> - the column is not in the version any more.
    /// </param>
    public static ValidationMessage Localize(
        ValidationMessage message, string? language, Ports.UiStringCatalog? catalog, string? columnName = null)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (message.MessageKey is not { Length: > 0 } key || message.Params is null)
        {
            return message;
        }

        var template = catalog is not null && catalog.Strings.TryGetValue(key, out var fromCatalog) && !string.IsNullOrWhiteSpace(fromCatalog)
            ? fromCatalog
            : Template(key, language);

        if (template is null)
        {
            return message;
        }

        var parameters = Localization.MessageNames.FromStorage(message.Params, language);
        if (columnName is not null && parameters.ContainsKey(ColumnParam) && !OtherColumn.Contains(key))
        {
            parameters = new Dictionary<string, string>(parameters, StringComparer.Ordinal) { [ColumnParam] = columnName };
        }

        // A period of a refusal is named here as in the answer to the request itself.
        parameters = catalog is null ? parameters : UiStringResolver.WithLocalizedPeriods(catalog, parameters);
        return message with { Message = UiStringResolver.Format(template, Readable(key, parameters, language, catalog)) };
    }

    /// <summary>
    /// Parameters without service keys of rows. The cell a formula error came from ends with its row in <c>{source}</c>; everywhere
    /// else a parameter of that name is something different (a checksum, a document), so only this text is treated so.
    /// </summary>
    private static IReadOnlyDictionary<string, string> Readable(
        string key, IReadOnlyDictionary<string, string> parameters, string? language, Ports.UiStringCatalog? catalog)
    {
        var readable = Localization.RowKeyText.Humanize(Localization.MessageNames.ForSentence(parameters), language, catalog);
        if (key != FormulaErrorBlocked || !readable.TryGetValue(SourceParam, out var source) || !Localization.RowKeyText.ContainsOpaqueKey(source))
        {
            return readable;
        }

        var row = Localization.RowKeyText.Humanize(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["row"] = source }, language, catalog)["row"];

        return new Dictionary<string, string>(readable, StringComparer.Ordinal)
        {
            [SourceParam] = row.Replace("((", "(", StringComparison.Ordinal).Replace("))", ")", StringComparison.Ordinal),
        };
    }

    /// <summary>Підстановка-число: інваріантна культура, як у каталозі помилок.</summary>
    /// <param name="value">Число.</param>
    public static string Num(decimal? value)
        => value?.ToString("0.############################", CultureInfo.InvariantCulture) ?? string.Empty;
}
