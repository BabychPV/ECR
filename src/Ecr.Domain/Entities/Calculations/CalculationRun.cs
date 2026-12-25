// src/Ecr.Domain/Entities/Calculations/CalculationRun.cs
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;

namespace Ecr.Domain.Entities.Calculations;

/// <summary>
/// Прогін розрахунку. Одиниця відтворюваності: результат завжди належить
/// конкретному прогону, а не «поточному стану» (ФВ-9.11).
/// </summary>
/// <remarks>
/// ⚠ Окремого поля «режим» тут **немає**, і це навмисно: три режими `ФВ-12.1`
/// виводяться з двох nullable-полів, тому їх неможливо виставити суперечливо.
/// <list type="bullet">
///   <item><see cref="PeriodKey"/> = <c>null</c> → **плановий повний** (річний);</item>
///   <item><see cref="PeriodKey"/> задано → **інкрементний** за подією;</item>
///   <item><see cref="TriggeredByUserId"/> задано → **ручний**, інакше за розкладом.</item>
/// </list>
/// Окреме поле режиму дозволило б запис «повний прогін одного періоду», який
/// нічого не означає.
/// </remarks>
/// <remarks>
/// ⛔ Третя вісь, той самий прийом: <see cref="DocumentId"/> нульове
/// (<c>null</c>) — прогін УСЬОГО проєкту й періоду (як і до цього поля),
/// значення задано — прогін ОДНОГО документа (<c>RecalculateDocumentHandler</c>).
/// Без цієї осі прогін одного документа й прогін усього проєкту того самого
/// <c>(ProjectId, PeriodKey)</c> змагалися за ту саму «актуальність»
/// (`UX_CalculationRun_Current`) — перерахунок документа A знімав
/// актуальність із прогону документа B, хоча в документі B нічого не
/// змінювалося («CalculationRun ховає результати сусідніх документів»,
/// третя хвиля UX-PASS R4). Дивись <c>CalculationResultStore.SwitchCurrentRunAsync</c>
/// і <c>ReadCurrentAsync</c> — саме там ця вісь використовується.
/// </remarks>
public sealed class CalculationRun : Entity<long>
{
    private CalculationRun() { }

    /// <summary>Старт прогону: фіксує момент початку й момент знімка довідників.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="periodKey"><c>null</c> — повний рік.</param>
    /// <param name="triggeredByUserId"><c>null</c> — за розкладом.</param>
    /// <param name="utcNow">Момент старту з <c>IClock.UtcNow</c>.</param>
    /// <param name="documentId"><c>null</c> — увесь проєкт.</param>
    public CalculationRun(
        int projectId, int? periodKey, int? triggeredByUserId, DateTime utcNow, long? documentId = null)
    {
        ProjectId = projectId;
        PeriodKey = periodKey;
        TriggeredByUserId = triggeredByUserId;
        DocumentId = documentId;
        StartedAt = utcNow;
        RegistryAsOfUtc = SnapshotMoment(utcNow);
        Status = "Running";
    }

    /// <summary>Проєкт прогону; <c>null</c> — прогін суб'єкта розрахунку (<see cref="CalcSubjectId"/>).</summary>
    /// <remarks>⛔ Рівно один власник (CHECK <c>CK_CalculationRun_Owner</c>): проєкт АБО суб'єкт.</remarks>
    public int? ProjectId { get; private set; }

    /// <summary>
    /// Суб'єкт розрахунку (<c>calc.CalcSubject</c>, DESIGN-pi-composition-methodology §4); <c>null</c> — прогін проєкту/документа.
    /// </summary>
    /// <remarks>
    /// Четверта вісь актуальності (<c>UX_CalculationRun_Current</c>): прогони різних суб'єктів одного періоду не змагаються
    /// ні між собою, ні з прогонами проєктів.
    /// </remarks>
    public int? CalcSubjectId { get; private set; }

    /// <summary>Старт прогону суб'єкта розрахунку за період — без проєкту й документа.</summary>
    /// <param name="calcSubjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період (місяць).</param>
    /// <param name="triggeredByUserId"><c>null</c> — автоматично.</param>
    /// <param name="utcNow">Момент старту.</param>
    /// <returns>Прогін у стані <c>Running</c>.</returns>
    public static CalculationRun ForSubject(int calcSubjectId, int periodKey, int? triggeredByUserId, DateTime utcNow)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(calcSubjectId);
        return new CalculationRun(0, periodKey, triggeredByUserId, utcNow)
        {
            ProjectId = null,
            CalcSubjectId = calcSubjectId,
        };
    }

    /// <summary>
    /// Start of a recalculation. An edit in the millisecond of the start counts as later than the run: <see cref="StartedAt"/> is the last
    /// moment whose edits the run has surely read, one millisecond before the start.
    /// </summary>
    /// <remarks>
    /// Edits and starts are stored in whole milliseconds, so within one nobody knows which came first. Every reader of "out of date" asks
    /// whether the edit is later than <see cref="StartedAt"/>; the rule stands here once instead of in each of them. A mark too many is
    /// possible only for an edit of the last millisecond before the start, and the next run takes it away.
    /// ⛔ <see cref="RegistryAsOfUtc"/> stays at the start itself: moved back too, it would not read an edit that has no mark.
    /// </remarks>
    /// <param name="projectId">Project.</param>
    /// <param name="periodKey"><c>null</c> - the whole year.</param>
    /// <param name="triggeredByUserId"><c>null</c> - nobody, by schedule or by an edit.</param>
    /// <param name="utcNow">Moment of the start.</param>
    /// <param name="documentId"><c>null</c> - the whole project.</param>
    /// <returns>A run in the state <c>Running</c>.</returns>
    public static CalculationRun OfRecalculation(
        int projectId, int? periodKey, int? triggeredByUserId, DateTime utcNow, long? documentId)
        => new(projectId, periodKey, triggeredByUserId, utcNow, documentId)
        {
            StartedAt = SnapshotMoment(utcNow).AddMilliseconds(-1),
        };

    /// <summary><c>null</c> — повний рік; інакше конкретний період.</summary>
    public int? PeriodKey { get; private set; }

    /// <summary><c>null</c> — запуск за розкладом, не людиною.</summary>
    public int? TriggeredByUserId { get; private set; }

    /// <summary>
    /// <c>null</c> — прогін усього проєкту й періоду (усі документи разом);
    /// задано — прогін ЛИШЕ цього документа (<c>RecalculateDocumentHandler</c>).
    /// </summary>
    public long? DocumentId { get; private set; }

    /// <summary>Рядок, а не enum — за DDL (`nvarchar(32)`).</summary>
    public string Status { get; private set; } = null!;

    public DateTime StartedAt { get; private set; }
    public DateTime? FinishedAt { get; private set; }

    /// <summary>
    /// Системний момент знімка довідників (UTC): усі довідники прогону
    /// читаються <c>FOR SYSTEM_TIME AS OF</c> саме цього моменту
    /// (FEATURE-REGISTRY-TABLES §3.6, <c>D-158</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⛔ Ставиться ОДИН раз — на старті, і більше не змінюється. Два моменти
    /// в одному прогоні дали б змішаний стан: частина прив'язок бачила б
    /// довідник до правки, частина — після, і повтор (<c>replay</c>) не
    /// відтворив би жодну з них. Бізнес-дата знімка (останній день
    /// періоду) — окрема вісь, вона тут не зберігається.
    /// </para>
    /// <para>
    /// <c>null</c> — прогін до міграції <c>RK04RegistryUseAndRunAsOf</c>:
    /// системної історії тоді ще не було, і такий прогін відтворюється на
    /// поточних даних із попередженням у трейсі (§3.5).
    /// </para>
    /// </remarks>
    public DateTime? RegistryAsOfUtc { get; private set; }

    /// <summary>
    /// Момент (UTC), на який актуальні ВХОДИ чисел цього прогону — раніший за <see cref="StartedAt"/>, коли прогін
    /// переніс (<c>CarryOver</c>) результати, пораховані давніше; <c>null</c> — входи чисел знято на старті.
    /// </summary>
    /// <remarks>
    /// ⛔ N2-03 / stale-for-B (D-324): перенесені результати лишаються на ДАНИХ старого прогону. Якби
    /// «застарілість» міряли від <see cref="StartedAt"/> нового, правка довідника між старим і новим прогоном
    /// гасла б позначку, хоча перенесені числа її не бачили. Читач застарілості порівнює зміни з
    /// <c>COALESCE(InputsAsOfUtc, StartedAt)</c>. Ставиться лише вниз (<see cref="LimitInputsAsOf"/>) і лише
    /// перенесенням: звичайний прогін поле не заповнює.
    /// </remarks>
    public DateTime? InputsAsOfUtc { get; private set; }

    /// <summary>
    /// Since when (UTC) the month of the document stands calculated in full. A run that calculated everything has its own
    /// <see cref="StartedAt"/> here; a run of one sheet, or one that left approved sheets out, takes the moment of the previous current run.
    /// <c>null</c> - not recorded: a run from before this column, a run of a whole project, a partial run without an earlier one.
    /// </summary>
    /// <remarks>
    /// If the previous run does not say that it was full, a partial run takes its <see cref="InputsAsOfUtc"/> or <see cref="StartedAt"/>:
    /// an assumption, not a proof. If that run carried older results over, the older moment is taken. Only
    /// <c>FullAsOfUtc = StartedAt</c> proves a full run. Read it through <c>FullCalculation</c>.
    /// Planners do not read it: a month with an approved sheet would be queued for ever. Set by <c>PartialRunInheritance</c> with raw SQL.
    /// </remarks>
    public DateTime? FullAsOfUtc { get; private set; }

    /// <summary>
    /// ✎ PERF-01 (<c>D-564a</c>, огляд H2): <c>IDENT_CURRENT('aud.CellChange')</c> у мить завершення прогону документа, ще під
    /// локом документа: кожен запис комірки документа, зроблений ПІСЛЯ прогону (каскад формул з іншого місяця бере той самий
    /// лок), має більший <c>Id</c>. Порівняння без годинників (Api і воркер — різні хости). <c>null</c> — прогін до
    /// <c>D-564</c> чи не документний: планувальник кнопки року рахує такий місяць.
    /// </summary>
    /// <remarks>Ставить лише <c>RecalculationJob</c> сирим SQL після перемикання актуальності.</remarks>
    public long? CellChangeWatermark { get; private set; }

    /// <summary>
    /// ✎ W15z M7 (огляд b11 №3): межа ВХОДІВ чисел документа × періоду після цього прогону — кожна правка комірки з
    /// <c>aud.CellChange.Id</c> ≤ цього значення була ЗАКОМІЧЕНА до того, як прогін почав читати входи (знімок під
    /// табличним S-блокуванням журналу: незакомічених вставок у мить знімка немає). Прогін, що не перерахував УСЕ (пропущені
    /// затверджені аркуші, перенесені результати, область аркуша, період без формул; ✎ b11 №4: <c>IncludeApproved</c>
    /// затверджене ПЕРЕПИСУЄ — неповний лише за справжнього пропуску), бере
    /// <c>min</c> із межею попереднього актуального прогону тієї ж осі — числа, яких він не чіпав, лишилися звідти.
    /// <c>null</c> — невідомо (прогін до міграції, таймаут знімка, попередня межа невідома): позначка «змінено після
    /// затвердження» не знімається.
    /// </summary>
    /// <remarks>Порівняння без годинників (Api і воркер — різні хости). Ставить лише <c>RecalculationJob</c> сирим SQL.</remarks>
    public long? InputsCellChangeWatermark { get; private set; }

    /// <summary>
    /// ✎ P-1123-20 (огляд b11 №4): стан ДЖЕРЕЛ, які бачив прогін документа-споживача (зв'язки <c>Any</c> з читанням із
    /// документа) — JSON <c>{"{документ}:{період}": "{відбиток}"}</c>: рядки таблиць зв'язки (кількість і сума
    /// <c>RowVersion</c> — видалення рядка подією чи людиною, будь-який запис) і розрахункові <c>F_&lt;X&gt;</c> актуальних
    /// прогонів джерела (хеш значень — порожній перерахунок відбитка не міняє). Зміни без <c>aud.CellChange</c> видно як
    /// розбіжність «зараз ≠ бачив». Неповний прогін — стан попереднього актуального (як межа входів); <c>null</c> — невідомо.
    /// </summary>
    public string? SourceStateJson { get; private set; }

    /// <summary>
    /// S1 (SQL profile 19.12): the run whose numbers this run reproduced unchanged — formula cells and methodology results
    /// equal to the previous current run of the same document and period. <c>null</c> means "this run itself" (its numbers
    /// changed, or it is unknown — the conservative default and the value of every older row). The planner compares this,
    /// not <see cref="Entity{TKey}.Id"/>, when it decides whether a later reader month saw the owner's numbers. Set only by
    /// <c>RecalculationJob</c> with raw SQL.
    /// </summary>
    public long? NumbersChangedRunId { get; private set; }

    /// <summary>Знижує <see cref="InputsAsOfUtc"/> до моменту, на який пораховано перенесені результати.</summary>
    /// <param name="moment">Момент входів перенесених результатів (UTC): <c>COALESCE(InputsAsOfUtc, StartedAt)</c> прогону-джерела.</param>
    /// <remarks>
    /// Береться <c>min</c> з тим, що вже є (<c>InputsAsOfUtc ?? StartedAt</c>): кілька переносів в одному прогоні
    /// (по документу й за кожною методологією) не можуть підняти момент, а момент пізніший за власний старт
    /// нічого не міняє — старт і так найпізніша межа.
    /// </remarks>
    public void LimitInputsAsOf(DateTime moment)
    {
        var utc = moment.Kind == DateTimeKind.Utc ? moment : DateTime.SpecifyKind(moment, DateTimeKind.Utc);
        if (utc < (InputsAsOfUtc ?? StartedAt))
        {
            InputsAsOfUtc = utc;
        }
    }

    /// <summary>Текст помилки при <c>Failed</c>; порожній при успіху.</summary>
    public string? ErrorMessage { get; private set; }

    /// <summary>
    /// Профіль по модулях: скільки тривав кожен. Це не діагностика заради
    /// діагностики — саме з нього видно, звідки брати різницю між 20 і 10
    /// хвилинами річного перерахунку (`J-1`, ПРД-13).
    /// </summary>
    public string? ModulesProfileJson { get; private set; }

    /// <summary>Статус прогону, що зараз вважається актуальним (ФВ-9.11).</summary>
    /// <remarks>
    /// ⚠ «Актуальність» живе саме тут, а не на кожному результаті: у схемі
    /// <c>calc.CalculationResult</c> колонки <c>IsCurrent</c> немає, і це
    /// правильно — інакше перемикання означало б оновити десятки мільйонів
    /// рядків замість одного (`calc`-частина `Q-027`).
    /// </remarks>
    public const string CurrentStatus = "Current";

    /// <summary>Прогін завершився успішно, але вже не актуальний.</summary>
    public const string SupersededStatus = "Superseded";

    /// <summary>Чи є цей прогін актуальним джерелом чисел.</summary>
    public bool IsCurrent => string.Equals(Status, CurrentStatus, StringComparison.Ordinal);

    /// <summary>Фіксує завершення прогону.</summary>
    /// <param name="status">"Succeeded" або "Failed".</param>
    /// <param name="utcNow">Час завершення в UTC.</param>
    /// <param name="profileJson">Профіль по модулях; пишеться завжди.</param>
    /// <param name="errorMessage">Текст помилки при провалі.</param>
    /// <remarks>
    /// Перемикання актуальності — ОКРЕМА операція use-case (ФВ-9.11): сутність
    /// не бачить інших прогонів і не може знати, котрий із них зараз чинний.
    /// </remarks>
    public void Complete(string status, DateTime utcNow, string? profileJson, string? errorMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);

        Status = status;
        FinishedAt = utcNow;

        // ⚠ Профіль пишеться навіть при провалі: саме провальний прогін
        // найцікавіше розглядати за часом — де він зупинився і що встиг.
        ModulesProfileJson = profileJson;
        ErrorMessage = errorMessage;
    }

    /// <summary>Робить прогін актуальним.</summary>
    /// <exception cref="DomainException">Прогін ще не завершився.</exception>
    public void MakeCurrent()
    {
        // ⛔ Незавершений прогін не може бути джерелом чисел: половина
        // результатів уже є, половини ще немає, і звіт покаже суму, якої не
        // існує в жодному стані системи.
        if (FinishedAt is null)
        {
            throw new DomainException(
                "ECR-CALC-0422",
                $"Прогін {Id} ще не завершився: актуальним його зробити не можна.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-CALC-0422.runNotFinished", ["runId"] = Id });
        }

        Status = CurrentStatus;
    }

    /// <summary>Знімає актуальність — попередній прогін лишається читабельним.</summary>
    public void Supersede() => Status = SupersededStatus;

    // ⚠ Момент — UTC і з точністю до мілісекунди, як `datetime2(3)` у схемі та
    // `PeriodStart` системної історії. Відкидання (а не округлення) тиків
    // робить значення в пам'яті рівним збереженому й не зсуває знімок уперед:
    // правка довідника в ту саму мілісекунду ПІСЛЯ старту в знімок не
    // потрапляє. Місцевий час переводиться в UTC; невизначений вважається UTC —
    // контракт параметра `utcNow` саме такий.
    private static DateTime SnapshotMoment(DateTime utcNow)
    {
        var utc = utcNow.Kind switch
        {
            DateTimeKind.Local => utcNow.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(utcNow, DateTimeKind.Utc),
            _ => utcNow,
        };

        return new DateTime(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }
}
