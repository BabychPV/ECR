// src/Ecr.Application/Documents/CellChangeOrigins.cs
using Ecr.Application.Errors;
using Ecr.Domain.Errors;

namespace Ecr.Application.Documents;

/// <summary>
/// Походження зміни комірки (<c>aud.CellChange.Origin</c>) і те, яке з них
/// може заявити КЛІЄНТ через <c>PATCH …/cells</c> (B-05).
/// </summary>
/// <remarks>
/// ⛔ Поле <c>origin</c> приходило з тіла запиту і без жодної перевірки лягало
/// в журнал та в логіку конфлікту «людина/система»
/// (<c>PatchCellsHandler</c>: розбіжність із правкою НЕ-людини не показується
/// як чужа правка). Тобто будь-хто з правом на запис міг підписати свою правку
/// як <c>Recalculation</c> — і в журналі, і на екрані конфлікту вона виглядала
/// б як робота системи — або як довільний рядок <c>NOPE</c>.
///
/// ⚠ Перевіряє КОНТРОЛЕР, а не обробник: той самий обробник законно кличуть
/// системні шляхи з іншими значеннями — імпорт (<c>Import</c>,
/// <c>ExcelImporter</c>) і інтеграція (<c>Integration</c>,
/// <c>IntegrationCellPatcher</c>); перерахунок пише повз нього
/// (<c>Recalculation</c>, <c>RecalculationService</c>). Клієнт
/// (<c>features/grid/useCellPatch.ts</c>) шле лише <see cref="UserEdit"/>.
/// </remarks>
public static class CellChangeOrigins
{
    /// <summary>Правка людини в сітці — єдине, що може заявити клієнт.</summary>
    public const string UserEdit = "UserEdit";

    /// <summary>Запис інтеграції/збору (<c>IntegrationCellPatcher</c>) — єдине МАШИННЕ походження входу (D3-A).</summary>
    public const string Integration = "Integration";

    /// <summary>
    /// Значення з дозволу (Permits, PM-10): ліміти й довідкові поля заблокованих колонок аркуша, прив'язаного до
    /// таблиці дозволу, пише машина (<c>IPermitBindingService</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ МАШИННЕ походження: рядок із останнім значенням від дозволу ручно не видаляється
    /// (<c>RowStore.HasMachineOriginAsync</c>). У <see cref="HumanOriginsSql"/> і <see cref="IsHuman"/> його немає
    /// навмисно - це не рішення людини. Клієнт заявити його не може (<see cref="RequireClientOrigin"/>).
    /// </remarks>
    public const string Permit = "Permit";

    /// <summary>
    /// Template version migration (<c>DocumentVersionMigrationStore</c>): a document row removed (no place in the target
    /// version), added (new in the target version) or restored (year anchor) - journalled in <c>aud.RowChange</c> as the
    /// system (user 0).
    /// </summary>
    /// <remarks>An input origin (not in <see cref="NotInputOriginsSql"/>): the row change makes the results stale.</remarks>
    public const string VersionMigration = "VersionMigration";

    /// <summary>
    /// A sheet returned from approved: the calculations since its approval skipped it, so its results are out of date until the next one.
    /// One entry of <c>aud.RowChange</c> without a row, written by the system in the transaction of the return.
    /// </summary>
    /// <remarks>An input origin (not in <see cref="NotInputOriginsSql"/>), as <see cref="VersionMigration"/>.</remarks>
    public const string SheetReturned = "SheetReturned";

    /// <summary>
    /// A new version of a methodology is in force in the month: written in the transaction of the publication, and for a month that was closed
    /// with its project (window, archive) when it opens again, like <see cref="SheetReturned"/>.
    /// </summary>
    public const string MethodologyPublished = "MethodologyPublished";

    /// <summary>
    /// The header of the document changed: the results of its calculated months are out of date until their next calculation, whatever becomes
    /// of the job that the change queues. Written in the transaction of the change: the header has no month and no line in the journal of the cells.
    /// </summary>
    /// <remarks>An input origin (not in <see cref="NotInputOriginsSql"/>), as <see cref="SheetReturned"/>.</remarks>
    public const string HeaderChanged = "HeaderChanged";

    /// <summary>
    /// The name of a sheet of the document changed (renamed, a copy added or removed) and its formulas show it: their values in this month are out of
    /// date until its next calculation, whatever becomes of the job that the change queues. Written in the transaction of the change.
    /// </summary>
    /// <remarks>An input origin (not in <see cref="NotInputOriginsSql"/>), as <see cref="SheetReturned"/>.</remarks>
    public const string SheetNameChanged = "SheetNameChanged";

    /// <summary>
    /// A registry that the template formulas of the month read changed while the month had no run: one entry of <c>aud.RowChange</c> without a row,
    /// written by the job of <c>RecalcIntents.RegistryMonthMark</c>, with the code of the registry in <c>CorrelationId</c>. The next run takes it away.
    /// </summary>
    /// <remarks>An input origin (not in <see cref="NotInputOriginsSql"/>), as <see cref="SheetReturned"/>.</remarks>
    public const string RegistryChanged = "RegistryChanged";

    /// <summary>
    /// A calculation binding or the row filter of a published methodology changed: the results of the sheets with its tables are out of date
    /// until the next calculation. Written in the transaction of the change, like <see cref="SheetReturned"/>.
    /// </summary>
    public const string CalculationSettings = "CalculationSettings";

    /// <summary>
    /// A value kept under another month (a common column of the year, a month column a script reads for other months) changed: the results
    /// of this month are out of date until its next calculation. Written with the edit, like <see cref="CalculationSettings"/>.
    /// </summary>
    public const string ReadByOtherMonth = "ReadByOtherMonth";

    /// <summary>
    /// The job that works out the formulas of an edit was lost (failed for good, cancelled): the formulas of this sheet in this month still
    /// have the numbers of before the edit. Or another sheet, whose numbers they read, was calculated alone (F216). One entry of <c>aud.RowChange</c> without a row, with or without a run of the month, for an approved
    /// month too. The next calculation of the month takes it away; another edit does not, it works out only its own rows.
    /// </summary>
    /// <remarks>An input origin (not in <see cref="NotInputOriginsSql"/>), as <see cref="SheetReturned"/>.</remarks>
    public const string FormulasNotWorkedOut = "FormulasNotWorkedOut";

    /// <summary>Перерахунок: міняє похідне, а не вхід; для визначення «хто ввів значення» пропускається.</summary>
    public const string Recalculation = "Recalculation";

    /// <summary>
    /// ✎ PERF-01 (<c>D-564a</c>, повторний огляд L-a): <c>aud.CellChange.CorrelationId</c> записів перерахунку, зробленого
    /// ПОДАННЯМ аркуша (<c>RecalculateSheetForSubmitAsync</c>/<c>…UnderSubmitLockAsync</c>): він тримає лок аркуша × періоду, а не
    /// лок документа, тож порівняння «записано після прогону» за <c>Id</c> для нього не строге — планувальник кнопки року ловить
    /// такі записи ще й за часом.
    /// </summary>
    public const string SubmitRecalculationCorrelation = "submit-recalc";

    /// <summary>
    /// Імпорт книги Excel (<c>ExcelImporter</c>): значення, які людина ввела в
    /// книгу й свідомо застосувала.
    /// </summary>
    /// <remarks>
    /// ⛔ D2-01 (аудит 09.10b): для сторожів «правка людини» інтеграції і синку
    /// подій (<c>D-118</c>, <c>D-187</c>) імпорт — така сама правка людини, як
    /// <see cref="UserEdit"/>. Клієнт заявити його через PATCH не може
    /// (<see cref="RequireClientOrigin"/>).
    /// </remarks>
    public const string Import = "Import";

    /// <summary>
    /// Імпорт книги Excel, у якому людина СВІДОМО перезаписала чужу правку,
    /// зроблену після експорту (AN-114, D-338: прапорець «перезаписати» на
    /// конфліктному рядку перегляду).
    /// </summary>
    /// <remarks>
    /// ⚠ Для сторожів «правка людини» — те саме, що <see cref="Import"/>
    /// (<see cref="HumanOriginsSql"/>); клієнт через PATCH його не заявить
    /// (<see cref="RequireClientOrigin"/>). Окреме значення — лише щоб журнал
    /// відрізняв «повернула старе число, не знаючи» (цього AN-103 вже не пускає)
    /// від «знала й перезаписала».
    /// </remarks>
    public const string ImportOverwrite = "ImportOverwrite";

    /// <summary>
    /// «Правка погоджувача» (D-442/D-445) — ІСТОРИЧНЕ походження: з P-1201-SUBMIT-LOCK (людина 01.12) подане не править
    /// ніхто, тож нових таких рядків не пишеться. Рядки, записані до того, лишаються читабельними (журнал, фільтр, підпис).
    /// </summary>
    /// <remarks>
    /// ⚠ Клієнт заявити його не може (<see cref="RequireClientOrigin"/>). Для сторожів «правка людини» — людина
    /// (<see cref="HumanOriginsSql"/>, <see cref="IsHuman"/>).
    /// </remarks>
    public const string ApproverEdit = "ApproverEdit";

    /// <summary>
    /// ✎ D-461: ручне значення ЗАМІСТЬ ФОРМУЛИ — людина з правом <c>Document.OverrideFormula</c> записала значення в
    /// комірку формули, що дозволяє ручне значення; причина — у <c>aud.CellChange.Reason</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Ставить СЕРВЕР (<c>PatchCellsHandler</c>), коли запис іде в обчислювану комірку; клієнт заявити його не може
    /// (<see cref="RequireClientOrigin"/>). Людина (<see cref="HumanOriginsSql"/>, <see cref="IsHuman"/>).
    /// ⛔ Перемагає <see cref="Import"/>: «замінено формулу» — головний зміст рядка
    /// (з причиною); погоджувача видно за автором і станом аркуша.
    /// </remarks>
    public const string FormulaOverride = "FormulaOverride";

    /// <summary>
    /// ✎ D-461: ручне значення прибрано — комірка повернулася до формули (видалення значення в такій комірці).
    /// </summary>
    /// <remarks>
    /// ⚠ Людина (<see cref="HumanOriginsSql"/>, <see cref="IsHuman"/>); ставить сервер, клієнт заявити не може.
    /// Обчислене число, що з'явиться після, пише перерахунок окремим рядком (<see cref="Recalculation"/>).
    /// </remarks>
    public const string FormulaRestored = "FormulaRestored";

    /// <summary>
    /// ✎ D-603: ручне значення ЗАМІСТЬ ЗНАЧЕННЯ PI — людина з правом <c>Document.OverrideFormula</c> записала значення в
    /// комірку, прив'язану до PI (<c>ext.CellSourceBinding</c>, «Дозволити ручне значення»); причина — у
    /// <c>aud.CellChange.Reason</c>, позначка — <c>doc.CellFormulaOverride</c> з <c>SourceKind = Pi</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Ставить СЕРВЕР (<c>PatchCellsHandler</c>); клієнт заявити його не може (<see cref="RequireClientOrigin"/>).
    /// Людина (<see cref="HumanOriginsSql"/>, <see cref="IsHuman"/>). Перемагає <see cref="Import"/>, як
    /// <see cref="FormulaOverride"/>.
    /// </remarks>
    public const string SourceOverride = "SourceOverride";

    /// <summary>
    /// ✎ D-603: ручне значення прибрано — комірка повернулася до значення PI: у тій самій транзакції записано останнє
    /// згорнуте значення прив'язки (<c>ext.CellSourceValue</c>), а якщо його ще немає — комірка порожня.
    /// </summary>
    /// <remarks>
    /// ⛔ НЕ людина (немає в <see cref="HumanOriginsSql"/>/<see cref="IsHuman"/>): число в комірці — значення PI, і
    /// наступна згортка синку має право його оновити (сторож «остання правка людини» інакше заморозив би комірку
    /// назавжди — дефект, через який D-603 і вводить позначку). Ставить сервер, клієнт заявити не може.
    /// </remarks>
    public const string SourceRestored = "SourceRestored";

    /// <summary>✎ C-1 (D-475): формула комірки дала помилку; значення НЕ змінено (OldValue = NewValue), код і входи — у Reason.</summary>
    /// <remarks>Система (не в <see cref="HumanOriginsSql"/>/<see cref="IsHuman"/>); клієнт заявити не може.</remarks>
    public const string CalcError = "CalcError";

    /// <summary>✎ C-1 (D-475): помилку формули усунуто (успішний перерахунок); у Reason — колишній код.</summary>
    public const string CalcErrorResolved = "CalcErrorResolved";

    /// <summary>
    /// ✎ C-1: походження, які НЕ є правкою значення людиною чи машиною-джерелом: перерахунок і події помилки
    /// розрахунку. Готовий перелік для <c>NOT IN (…)</c> у сирому SQL над <c>aud.CellChange</c>.
    /// </summary>
    public const string NotInputOriginsSql = "N'" + Recalculation + "', N'" + CalcError + "', N'" + CalcErrorResolved + "'";

    /// <summary>✎ C-1: те саме для C# (<see cref="NotInputOriginsSql"/>).</summary>
    /// <param name="origin">Походження з <c>aud.CellChange.Origin</c>.</param>
    public static bool IsNotInput(string? origin) =>
        string.Equals(origin, Recalculation, StringComparison.Ordinal)
        || string.Equals(origin, CalcError, StringComparison.Ordinal)
        || string.Equals(origin, CalcErrorResolved, StringComparison.Ordinal);

    /// <summary>
    /// Походження, які сторожі інтеграції вважають рішенням людини, — готовим
    /// списком для <c>IN (…)</c> у сирому SQL над <c>aud.CellChange</c> (журнал
    /// не є сутністю EF).
    /// </summary>
    /// <remarks>
    /// ⛔ D2-01: сторожі порівнювали <c>Origin</c> з літералом <c>UserEdit</c> у трьох
    /// місцях (<c>IntegrationCellPatcher.ManualCellsAsync</c>,
    /// <c>SourceEventSyncJob.RecheckRemovalAsync</c>/<c>ManualRowKeysAsync</c>) і
    /// не бачили <see cref="Import"/>: інтеграція перезаписувала імпортоване, а
    /// синк жорстко видаляв рядки, доповнені імпортом. Один перелік тут — щоб
    /// наступне «людське» походження не довелося шукати по SQL
    /// (<c>HumanOriginSqlLiteralTests</c> стежить, щоб літерал не повернувся).
    /// <para>
    /// ⚠ Той самий перелік, що <see cref="IsHuman"/> (підпис автора в конфлікті
    /// PATCH, AN-115): SQL-сторож і екран мусять однаково відповідати на
    /// «людина чи система».
    /// </para>
    /// </remarks>
    public const string HumanOriginsSql =
        "N'" + UserEdit + "', N'" + Import + "', N'" + ImportOverwrite + "', N'" + ApproverEdit + "', N'"
        + FormulaOverride + "', N'" + FormulaRestored + "', N'" + SourceOverride + "'";

    /// <summary>
    /// Чи зробила зміну з цим походженням ЛЮДИНА: <see cref="UserEdit"/>,
    /// <see cref="Import"/>, <see cref="ImportOverwrite"/>. Перерахунок,
    /// інтеграція, міграція — система.
    /// </summary>
    /// <remarks>
    /// ⛔ AN-115: підпис автора в діалозі конфлікту (<c>PatchCellsHandler</c>)
    /// визнавав людиною лише <see cref="UserEdit"/>, тож чуже значення з книги
    /// Excel підписувалося «system», хоча його ввела й застосувала конкретна
    /// людина. Перелік збігається з <see cref="HumanOriginsSql"/>.
    /// </remarks>
    /// <param name="origin">Походження з <c>aud.CellChange.Origin</c>.</param>
    public static bool IsHuman(string? origin) =>
        string.Equals(origin, UserEdit, StringComparison.Ordinal)
        || string.Equals(origin, Import, StringComparison.Ordinal)
        || string.Equals(origin, ImportOverwrite, StringComparison.Ordinal)
        || string.Equals(origin, ApproverEdit, StringComparison.Ordinal)
        || string.Equals(origin, FormulaOverride, StringComparison.Ordinal)
        || string.Equals(origin, FormulaRestored, StringComparison.Ordinal)
        || string.Equals(origin, SourceOverride, StringComparison.Ordinal);

    /// <summary>Скільки символів значення повертається в тексті відмови.</summary>
    private const int EchoLength = 32;

    /// <summary>
    /// Вимагає, щоб походження, заявлене клієнтом, було людським.
    /// </summary>
    /// <param name="origin">Значення з тіла запиту.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-REQ-0422</c> — інше походження.</exception>
    public static void RequireClientOrigin(string? origin)
    {
        if (string.Equals(origin, UserEdit, StringComparison.Ordinal))
        {
            return;
        }

        // ⚠ Значення повертається обрізаним: воно прийшло з мережі, і текст
        // відмови не має ставати дзеркалом для довільного вмісту.
        var echoed = origin is null
            ? string.Empty
            : origin.Length > EchoLength ? origin[..EchoLength] : origin;

        throw new BusinessRuleException(
            ErrorCodes.RequestInvalid,
            $"Походження «{echoed}» клієнт заявити не може: правка людини записується як {UserEdit}.",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["messageKey"] = "err.ECR-REQ-0422.cellOriginNotAllowed",
                ["origin"] = echoed,
                ["allowed"] = UserEdit,
            });
    }
}
