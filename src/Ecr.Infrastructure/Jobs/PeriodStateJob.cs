using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Entities.Notifications;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Переводить періоди між станами і оновлює <c>Project.CurrentPeriod</c>.
/// </summary>
/// <remarks>
/// Стан періоду — **збережене значення**, а не функція від <c>now()</c> у
/// запиті (ФВ-1.12). Інакше кожна перевірка доступу рахувала б offsets, а межа
/// «останнього дня» залежала б від того, о котрій виконано запит.
/// <para>
/// ⚠ Журнал у конструкторі необов'язковий лише для прямого конструювання в
/// тестах; у DI <c>ILogger&lt;T&gt;</c> зареєстрований завжди, тож у
/// застосунку пропуски й збої йдуть у журнал.
/// </para>
/// </remarks>
public sealed partial class PeriodStateJob(
    EcrDbContext db,
    PeriodStateCalculator calculator,
    IUnitOfWork uow,
    IClock clock,
    IMaterializationScheduler materialization,
    ILogger<PeriodStateJob>? logger = null,
    IAuditWriter? audit = null,
    IBackgroundJobScheduler? jobs = null,
    Notifications.NotificationDispatcher? notifications = null,
    IUiStringCatalog? catalog = null,
    IOpenedPeriodRecalculation? openedRecalculation = null,
    ICalculationResultStore? results = null,
    // ✎ project-window (етап 2): системне типове зміщення вікна й резолвер; без них (тести) — 45 і вбудований.
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null,
    // integ-recalc-self-heal (A2): the opened-period recalculation as an intent in the transition's transaction.
    IRecalcOutbox? recalcOutbox = null,
    IUnlockedMonthRecalculation? unlocked = null) : IBackgroundJob
{
    /// <summary>Ціль витісняючої постановки пошуку осиротілих після системного Reopen.</summary>
    /// <remarks>
    /// ⚠ Витісняюча, а не звичайна: прогін бере весь набір за курсором, тож
    /// друга постановка поспіль нічого не додала б — лише подвоїла б роботу.
    /// </remarks>
    public const string OrphanScanAfterReopenTarget = "period-reopen";

    /// <summary>Скільки періодів системно відкрито за цей прогін.</summary>
    private int _yearReopens;

    /// <summary>Скільки разів повторити постановку матеріалізації після коміту (Quartz).</summary>
    public const int MaterializationRetries = 3;

    /// <summary>
    /// Пауза перед повтором постановки матеріалізації після коміту: 1/2/4 с.
    /// </summary>
    /// <remarks>Змінюється лише тестами.</remarks>
    public Func<int, TimeSpan> MaterializationRetryDelay { get; init; } =
        retry => TimeSpan.FromSeconds(1 << (retry - 1));

    /// <summary>
    /// Автор системного Reopen «вікно року» в <c>aud.StructureChange</c>: не
    /// людина. Та сама умовність, що й у перерахунку (<c>RecalculationService.SystemUserId</c>).
    /// </summary>
    public const int SystemUserId = 0;

    /// <summary>✎ project-window (етап 2): операція в журналі — системне відкриття вікном року закрито (перемикач вимкнено).</summary>
    public const string YearReopenClosedOperation = "CloseYearReopen";

    /// <summary>✎ project-window (етап 2): причина в журналі для <see cref="YearReopenClosedOperation"/>.</summary>
    public const string YearReopenClosedReason = "Year-end auto-reopen switched off (Projects.YearEndAutoReopen)";

    /// <summary><c>CorrelationId</c> записів аудиту задачі — за ним їх видно в журналі.</summary>
    public const string AuditCorrelationId = "period-state:year-grace";

    // ⚠ Аудит необов'язковий у конструкторі лише для наявних прямих
    // конструювань у тестах; без нього — той самий `AuditWriter` на тому самому
    // контексті, тобто в тій самій транзакції. Мовчазного «без аудиту» немає.
    private readonly IAuditWriter _audit = audit ?? new AuditWriter(db);

    /// <summary>Код задачі в журналі обслуговування (<c>itg.MaintenanceRun</c>).</summary>
    public static string Code => "period-state";

    /// <summary>
    /// Скільки однакових знахідок не повторювати в <c>itg.MaintenanceRun</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Задача йде кожні 10 хв, а пропущений зворотний перехід тримається, доки дати
    /// не наздоженуть збережений стан — днями. Рядок на кожен прогін дав би 144
    /// однакові пункти на добу у зведенні <see cref="NotificationJob"/> (стеля
    /// — <see cref="NotificationJob.MaxDigestItems"/>) і витіснив би решту.
    /// Раз на добу — зведення бачить знахідку щодня, поки вона є. Журнал
    /// (<c>Warning</c>) пишеться щоразу.
    /// </remarks>
    public static readonly TimeSpan RepeatFindingsAfter = TimeSpan.FromHours(24);

    /// <summary>Скільки пунктів кожного виду лишається в <c>DetailsJson</c>.</summary>
    private const int MaxDetailItems = 50;

    /// <summary>Скільки символів тексту помилки лишається в <c>DetailsJson</c> (без стека, ФВ-6.11).</summary>
    private const int MaxErrorLength = 500;

    /// <summary>
    /// Кирилиця лишається читабельною: <c>DetailsJson</c> іде текстом у лист
    /// зведення (той самий вибір, що в <c>MaintenanceRunFailure</c>).
    /// </summary>
    private static readonly JsonSerializerOptions DetailsOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Перехід, який задача має застосувати.</summary>
    /// <param name="Period">Період.</param>
    /// <param name="Target">Цільовий стан.</param>
    public readonly record struct Transition(Period Period, PeriodState Target);

    /// <summary>
    /// Обчислює переходи, нічого не змінюючи.
    /// </summary>
    /// <param name="periods">Періоди одного проєкту з уже обчисленими межами.</param>
    /// <param name="utcNow">Поточний момент.</param>
    /// <param name="siteTimeZone">Пояс майданчика (<c>D-68</c>).</param>
    /// <param name="calculator">Калькулятор станів.</param>
    /// <remarks>
    /// Винесено окремо від <see cref="ExecuteAsync"/> навмисно: рішення про
    /// стан періоду має бути перевіреним без бази, бо саме воно вирішує, чи
    /// можна редагувати документ.
    ///
    /// ⛔ Саме рішення живе тепер у домені (<see cref="PeriodStateCalculator.Plan"/>),
    /// а не тут: доки воно лежало в <c>Ecr.Infrastructure</c>, прикладний шар
    /// не мав до нього шляху, і активація проєкту не могла відкрити період
    /// сама — вона чекала наступного годинного прогону (директива №09 `W8`,
    /// `S-11`). Тут лишився перехідник до вже наявних викликів.
    /// </remarks>
    public static IReadOnlyList<Transition> Plan(
        IReadOnlyList<Period> periods,
        DateTime utcNow,
        TimeZoneInfo siteTimeZone,
        PeriodStateCalculator calculator)
    {
        ArgumentNullException.ThrowIfNull(calculator);

        return [.. calculator
            .Plan(periods, utcNow, siteTimeZone)
            .Select(t => new Transition(t.Period, t.Target))];
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var projects = await db.Projects
            .Where(p => p.Status == ProjectStatus.Active)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var utcNow = clock.UtcNow;
        _yearReopens = 0;
        var skipped = new List<SkippedEntry>();
        var failures = new List<FailedEntry>();

        for (var i = 0; i < projects.Count; i++)
        {
            var project = projects[i];

            // ⛔ Збій одного проєкту не зупиняє решту. Доти виняток на першому ж
            // «битому» проєкті (невідомий пояс, збій коміту, недозволений
            // перехід) обривав прогін, і періоди ВСІХ наступних проєктів
            // лишались у старому стані — щогодини, доки хтось не виправить чужу
            // проблему. Збій не ковтається: Error у журнал, рядок у
            // `itg.MaintenanceRun` (зведення адміністраторам), і наприкінці
            // прогону виняток іде нагору (`QuartzJobAdapter` → `Failed` у `/jobs`).
            try
            {
                var projectSkips = await ProcessProjectAsync(project, utcNow, ct).ConfigureAwait(false);

                foreach (var skip in projectSkips)
                {
                    LogBackwardTransitionSkipped(
                        _logger, project.Code, project.Id, skip.Period.PeriodKeyValue,
                        skip.Current, skip.Computed, SkippedPeriodTransition.Reason);

                    skipped.Add(new SkippedEntry(
                        project.Code,
                        skip.Period.PeriodKeyValue,
                        skip.Current.ToString(),
                        skip.Computed.ToString(),
                        SkippedPeriodTransition.Reason,
                        SkippedPeriodTransition.ReasonKey));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Discard(project);
                LogProjectFailed(_logger, project.Code, project.Id, ex);
                failures.Add(new FailedEntry(project.Code, ex));
            }

            await progress.ReportAsync(
                (i + 1) * 100 / Math.Max(1, projects.Count), project.Code, ct).ConfigureAwait(false);
        }

        // ⛔ Приймальна 08.11 (i3): прострочені винятки «місяць відкрито для документа» — закриваються самі, з журналом.
        // Діяти вони перестають рівно на `OpenUntil` (рішення про запис порівнює строк сам), тут — лише відмітка
        // закриття й запис «Close» в аудит. Збій не зупиняє стани періодів: він — ще один збій прогону.
        try
        {
            await CloseExpiredDocumentReopensAsync(utcNow, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var entry in db.ChangeTracker.Entries<DocumentPeriodReopen>().ToList())
            {
                entry.State = EntityState.Detached;
            }

            LogDocumentReopensFailed(_logger, ex);
            failures.Add(new FailedEntry(DocumentReopensCode, ex));
        }

        await RecordFindingsAsync(skipped, failures, utcNow, ct).ConfigureAwait(false);

        await EnqueueOrphanScanAfterReopenAsync(ct).ConfigureAwait(false);

        switch (failures.Count)
        {
            case 0:
                return;

            // ⚠ Один збій — його ж виняток, без обгортки: тип вирішує, чи варто
            // `QuartzJobAdapter` повторювати прогін (`IsWorthRetrying`), і
            // обгортка зробила б «вердикт» (`DomainException`) транзієнтним.
            case 1:
                ExceptionDispatchInfo.Capture(failures[0].Error).Throw();
                return;

            default:
                throw new AggregateException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"PeriodStateJob: не оброблено проєктів — {failures.Count}: {string.Join(", ", failures.Select(f => f.ProjectCode))}."),
                    failures.Select(f => f.Error));
        }
    }

    /// <summary>
    /// Ставить разовий пошук осиротілих рядків, якщо прогін системно відкрив
    /// хоч один період (D-204, «вікно року»).
    /// </summary>
    /// <remarks>
    /// ⛔ Нічний <c>OrphanScanJob</c> обходить <c>Open</c>/<c>Grace</c>/<c>Closed</c>
    /// (✎ rule h4, 08.11), але раз на ніч і за бюджетом курсора: щойно відкритий
    /// рік може показувати застарілі позначки до наступного проходу.
    /// Постановка скорочує це до хвилин.
    /// <para>
    /// ⚠ Сканер глобальний (курсор на весь набір), окремого проходу «лише цей
    /// період» порт <see cref="IOrphanScanner"/> не має — тож це прогін
    /// набору, що вже включає відкриті періоди.
    /// </para>
    /// <para>
    /// ⚠ Збій постановки прогону НЕ валить: стани періодів уже закомічено, а
    /// нічний прохід однаково дійде до цих рядків. Але й не мовчить — журнал.
    /// </para>
    /// </remarks>
    private async Task EnqueueOrphanScanAfterReopenAsync(CancellationToken ct)
    {
        if (_yearReopens == 0 || jobs is null)
        {
            return;
        }

        try
        {
            await jobs
                // ⚠ Маркер, а не клас: так само ставить ручний Reopen
                // (`ReopenPeriodHandler`), і лише спільний префікс ключа дає
                // витіснення між ними.
                .EnqueueExclusiveAsync<IOrphanScanJob>(OrphanScanAfterReopenTarget, payload: null, ct)
                .ConfigureAwait(false);

            LogOrphanScanEnqueued(_logger, _yearReopens);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogOrphanScanNotEnqueued(_logger, _yearReopens, ex);
        }
    }

    /// <summary><c>CorrelationId</c> журналу закриття прострочених винятків документа.</summary>
    public const string DocumentReopenCorrelationId = "period-state:document-reopen";

    /// <summary>Скільки прострочених винятків документа закривати за прогін (решта — наступним, за 10 хв).</summary>
    public const int MaxExpiredDocumentReopens = 500;

    /// <summary>Мітка збою закриття винятків у знахідках прогону (замість коду проєкту).</summary>
    private const string DocumentReopensCode = "document-reopen";

    /// <summary>
    /// Закриває прострочені винятки «закритий місяць відкрито для документа» (<c>doc.DocumentPeriodReopen</c>) і
    /// пише «Close» в <c>aud.StructureChange</c> — у тій самій транзакції (журнал не розходиться з тим, що описує).
    /// </summary>
    /// <param name="utcNow">Момент прогону.</param>
    /// <param name="ct">Токен скасування.</param>
    private async Task CloseExpiredDocumentReopensAsync(DateTime utcNow, CancellationToken ct)
    {
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⚠ Повтор стратегії — з чистого трекера: відкочена спроба лишила б винятки «закритими» лише в пам'яті.
            foreach (var entry in db.ChangeTracker.Entries<DocumentPeriodReopen>().ToList())
            {
                entry.State = EntityState.Detached;
            }

            var expired = await (
                    from x in db.DocumentPeriodReopens
                    where x.ClosedAt == null && x.OpenUntil <= utcNow
                    // ⚠ Без `AsNoTracking` на приєднаних наборах: воно діє на ВЕСЬ запит, і закриття не збереглося б.
                    join d in db.Documents on x.DocumentId equals d.Id
                    join p in db.Projects on d.ProjectId equals p.Id
                    orderby x.OpenUntil, x.Id
                    select new
                    {
                        Exception = x,
                        d.BusinessKey,

                        // Версія ПЕРІОДУ винятку (шкала версій проєкту), а не чинна версія проєкту.
                        // ✎ B74 P2: шкала шаблону документа напряму; NULL TemplateId — основний шаблон (як досі).
                        TemplateVersionId = d.TemplateId == null
                            ? EcrDbContext.VersionOf(d.ProjectId, x.PeriodKeyValue)
                            : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, x.PeriodKeyValue),
                    })
                .Take(MaxExpiredDocumentReopens)
                .ToListAsync(innerCt)
                .ConfigureAwait(false);

            if (expired.Count == 0)
            {
                return;
            }

            foreach (var row in expired)
            {
                row.Exception.Close(utcNow, userId: null, DocumentPeriodReopen.ClosedExpired);
            }

            await db.SaveChangesAsync(innerCt).ConfigureAwait(false);

            await _audit.WriteStructureChangesAsync(
                [.. expired.Select(row => Application.Periods.OpenDocumentPeriodReopenHandler.CloseRecord(
                    row.Exception, row.TemplateVersionId, row.BusinessKey, utcNow, userId: null,
                    DocumentReopenCorrelationId))],
                innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Переводить періоди одного проєкту; повертає пропущені зворотні переходи.</summary>
    /// <param name="project">Активний проєкт (відстежується контекстом).</param>
    /// <param name="utcNow">Момент прогону.</param>
    /// <param name="ct">Токен скасування.</param>
    private async Task<IReadOnlyList<SkippedPeriodTransition>> ProcessProjectAsync(
        Project project, DateTime utcNow, CancellationToken ct)
    {
        // Пояс майданчика, а не пояс сервера: період, що закривається
        // «31 числа о 23:59», має закритися о 23:59 там, де сидять люди
        // (D-68).
        var zone = ResolveZone(project.TimeZoneId);

        // ⛔ Читання під UPDLOCK і запис — В ОДНІЙ транзакції, з комітом
        // на КОЖНИЙ проєкт (аудит 2026-09-16, §6.1). До цього фіксу
        // транзакції не було зовсім: `UPDLOCK` поза явною транзакцією
        // звільняється щойно завершується сам `SELECT` — задовго до
        // `AdvanceTo` і задовго до `SaveChangesAsync`, який до цього
        // викликався один раз ПІСЛЯ циклу по всіх активних проєктах.
        // Тобто коментар обіцяв взаємовиключення, а блокування не
        // тримало нічого.
        //
        // Сценарій: задача читає період о T1 і вирішує закрити його. До
        // власного коміту користувач відкриває період через Reopen —
        // бачить ще Open, дозволяє, комітить. Задача потім комітить уже
        // обчислений перехід у Closed, тихо перекриваючи Reopen: конфлікту
        // немає, бо в `Period` немає RowVersion.
        //
        // ⚠ Коміт по одному проєкту, а не один фінальний: «довгі
        // транзакції заборонені» (D-29), а блокування, взяте на першому
        // проєкті, трималося б до кінця прогону по всіх.
        var toMaterialize = new List<int>();
        var opened = new List<Period>();
        var leftScheduled = new List<int>();
        RecalcIntentRef? openedIntent = null;
        RecalcIntentRef? reopenedIntent = null;
        var stillScheduled = new List<int>();
        var graceStarted = new List<Period>();
        var skipped = new List<SkippedPeriodTransition>();
        var reopened = 0;
        var attempt = 0;

        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⚠ Стратегія повторів може виконати замикання вдруге — переліки
            // збираються заново, а не дописуються.
            toMaterialize.Clear();
            opened.Clear();
            leftScheduled.Clear();
            stillScheduled.Clear();
            graceStarted.Clear();
            skipped.Clear();
            reopened = 0;
            reopenedIntent = null;

            // ⛔ Аудит 2026-09-28, B5. І ТРЕКЕР — теж заново. Попередня спроба
            // відкотилась у базі, але лишила періоди проєкту в трекері вже
            // зміненими (`Grace` після системного Reopen): `FromSql` нижче
            // повертає ВІДСТЕЖУВАНІ екземпляри як є (identity resolution не
            // перезаписує їх значеннями з бази), план бачить `Grace` і Reopen
            // не повторює — а `SaveChanges` зберігає період уже без рядка
            // аудиту, що відкотився разом із першою спробою. Якщо ж упав сам
            // коміт ПІСЛЯ `SaveChanges`, зміни вже прийняті трекером, і період
            // не зберігся б узагалі. Відв'язати — і прочитати з бази наново.
            DetachPeriods(project.Id);

            // Проєкт відстежується на весь прогін: на повторі його `CurrentPeriod`
            // з першої спроби теж міг лишитись прийнятим трекером, хоч у базі
            // відкотився. Перечитати лише на повторі — перша спроба бере свіжий.
            if (attempt++ > 0)
            {
                await db.Entry(project).ReloadAsync(innerCt).ConfigureAwait(false);
            }

            // ⚠ UPDLOCK: Reopen бере той самий рядок так само (ФВ-1.10a).
            // Тепер блокування справді тримається до кінця транзакції.
            var periods = await db.Periods
                .FromSql($"""
                    SELECT * FROM doc.Period WITH (UPDLOCK, ROWLOCK)
                     WHERE ProjectId = {project.Id}
                    """)
                .ToListAsync(innerCt)
                .ConfigureAwait(false);

            // ⚠ Зворотні переходи (межі змінились після зміни політики) план
            // не застосовує, а повертає окремо — їх показуємо, а не кидаємо.
            //
            // ⚠ ФВ-1.8: річне вікно проєкту — те саме, що передають рішення про
            // запис (`AccessDecisionService`) і активація: інакше задача закрила б
            // грудень, а запис його ще дозволяв би (або навпаки).
            // ✎ project-window (етап 2, §5.2 п. 6): автоповернення вимкнено — вікно року станів не тримає (HoldsYear = false), але межі обрізає (F-1).
            var window = await windowResolver.ResolveAsync(windowDefaults, ProjectWindowFacts.Of(project), innerCt)
                .ConfigureAwait(false);
            var yearGrace = window.PeriodGrace;
            var plan = calculator.PlanTransitions(periods, utcNow, zone, yearGrace);
            skipped.AddRange(plan.Skipped);

            foreach (var (period, target) in plan.Transitions)
            {
                var before = period.State;
                period.AdvanceTo(target, utcNow);

                // ⚠ Лише «щойно відкрито» (`Scheduled → Open`): прогін, що застав період
                // уже в `Grace`/`Closed` (простій задачі), нагадувати «заповніть» не має.
                if (before == PeriodState.Scheduled && period.State == PeriodState.Open)
                {
                    opened.Add(period);
                }

                // ✎ D-575: період вийшов зі Scheduled у стан, де пишуть (Open/Grace), — його формули досі не
                // обчислювались; перерахунок ставиться після коміту.
                if (PeriodOpenedRecalculationTrigger.Requires(before, period.State))
                {
                    leftScheduled.Add(period.PeriodKeyValue);
                }

                // ⚠ Лише `Open → Grace` самого плану (не системний Reopen `Closed → Grace` нижче).
                if (before == PeriodState.Open && period.State == PeriodState.Grace)
                {
                    graceStarted.Add(period);
                }

                // ⚠ Зокрема `Scheduled → … → Closed` за один прогін (задача
                // простояла весь Open+Grace): задача нічого не запише, але
                // лишить `SkippedPeriodClosed` у журналі покриття — інакше
                // точки лишились би сирими мовчки.
                if (PeriodMaterializationTrigger.Requires(before, period.State))
                {
                    toMaterialize.Add(period.PeriodKeyValue);
                }
            }

            // ⚠ ФВ-1.8, D-204: закриті періоди року у вікні року — системний
            // Reopen тим самим доменним `Period.Reopen`, що й ручний (ФВ-1.10):
            // `Closed → Grace`, `ReopenedUntil` = кінець вікна, причина. Далі
            // період — звичайний Grace: запис з IsLateEdit, перерахунок, а
            // наприкінці вікна калькулятор сам закриває його (`Grace → Closed`).
            //
            // ⚠ Аудит — у ЦІЙ транзакції (`AuditWriter` пише тим самим
            // підключенням), як у `ReopenPeriodHandler`: журнал не має
            // розходитися з тим, що він описує.
            // Мітка версії в журналі періодів — одне читання на обидва записи нижче (системне відкриття і його закриття).
            var journalVersionId = project.TemplateVersionId;
            foreach (var reopen in plan.YearReopens)
            {
                var period = reopen.Period;
                var before = period.State;
                period.Reopen(reopen.Until, reopen.Reason, utcNow);
                reopened++;

                await _audit.WriteStructureChangeAsync(
                    new StructureChangeRecord(
                        utcNow,
                        TemplateVersionId: journalVersionId,
                        EntityType: "Period",
                        EntityId: period.Id,
                        ChangeClass: ChangeClass.Guarded,
                        Operation: "Reopen",
                        OldJson: JsonSerializer.Serialize(new { state = before.ToString() }),
                        NewJson: JsonSerializer.Serialize(new { state = period.State.ToString(), until = reopen.Until }),
                        ChangeReason: reopen.Reason,
                        ChangedByUserId: SystemUserId,
                        CorrelationId: AuditCorrelationId),
                    innerCt).ConfigureAwait(false);

                // `Closed → Grace` — перевідкриття: матеріалізація підхоплює
                // точки, пропущені як `SkippedPeriodClosed` (той самий тригер,
                // що в ручного Reopen).
                if (PeriodMaterializationTrigger.Requires(before, period.State))
                {
                    toMaterialize.Add(period.PeriodKeyValue);
                }
            }

            // ✎ project-window (етап 2, рішення людини 6): автоповернення вимкнено — місяці, вже відкриті СИСТЕМОЮ вікном
            // року, закриваються цим прогоном, із записом у журнал (як і системне відкриття). Ручні відкриття — ні.
            if (!window.YearEndAutoReopen)
            {
                foreach (var period in periods)
                {
                    var until = period.ReopenedUntil;
                    if (!period.CloseSystemYearReopen(utcNow))
                    {
                        continue;
                    }

                    await _audit.WriteStructureChangeAsync(
                        new StructureChangeRecord(
                            utcNow,
                            TemplateVersionId: journalVersionId,
                            EntityType: "Period",
                            EntityId: period.Id,
                            ChangeClass: ChangeClass.Guarded,
                            Operation: YearReopenClosedOperation,
                            OldJson: JsonSerializer.Serialize(new { state = nameof(PeriodState.Grace), until }),
                            NewJson: JsonSerializer.Serialize(new { state = period.State.ToString() }),
                            ChangeReason: YearReopenClosedReason,
                            ChangedByUserId: SystemUserId,
                            CorrelationId: AuditCorrelationId),
                        innerCt).ConfigureAwait(false);
                }
            }

            // Pinned не чіпається: «пін» — рішення людини, і задача не має
            // його скасовувати (D-77).
            if (project.CurrentPeriodMode == CurrentPeriodMode.Auto)
            {
                project.SetCurrentPeriodAutomatically(
                    calculator.SelectCurrentPeriod(periods, utcNow, zone)?.Id, utcNow);
            }

            // ✎ D-575: періоди, що лишились не відкритими після переходів цього прогону (для зняття застарілих помилок).
            stillScheduled.AddRange(periods.Where(p => p.State == PeriodState.Scheduled).Select(p => p.PeriodKeyValue));

            await db.SaveChangesAsync(innerCt).ConfigureAwait(false);

            // Point 61: a number that nothing gives any more was kept because the month was closed.
            if (unlocked is not null && plan.YearReopens.Count > 0)
            {
                reopenedIntent = await unlocked
                    .MarkAsync(
                        new UnlockedMonths(project.Id, PeriodKeys: [.. plan.YearReopens.Select(r => r.Period.PeriodKeyValue)], InsideOpenWindow: true), innerCt)
                    .ConfigureAwait(false);
            }

            // ⛔ L2-06 (аудит 2026-10-03): черга в базі — постановка ВСЕРЕДИНІ
            // транзакції переходу, останнім оператором (MI-02 (в)): збій
            // постановки відкочує й перехід, і повтор задачі побачить його знову.
            if (materialization.EnlistsInCallerTransaction)
            {
                await materialization
                    .EnqueueAfterTransitionAsync(project.Id, toMaterialize, innerCt)
                    .ConfigureAwait(false);
            }

            // integ-recalc-self-heal (A2): the recalculation of the opened periods commits with the transition.
            openedIntent = await recalcOutbox
                .TryAddAsync(
                    openedRecalculation is null || leftScheduled.Count == 0
                        ? null
                        : RecalcIntents.ForOpenedPeriods(project.Id, leftScheduled),
                    innerCt)
                .ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        // Лише закомічені: відкочена транзакція нічого не відкривала.
        _yearReopens += reopened;
        if (unlocked is not null)
        {
            await unlocked.EnqueueAsync(reopenedIntent, ct).ConfigureAwait(false);
        }

        // ⛔ Матеріалізація з переходу — ПІСЛЯ коміту, не в
        // транзакції: черга не транзакційна, і задача, поставлена до коміту,
        // бачила б `Scheduled` або пережила б відкат переходу. Постановка
        // саме звідси, а не зі збору: за вимкненого або рідкого розкладу збір
        // відкриття не побачить ніколи, і точки, зібрані до нього, лишились би
        // сирими назавжди.
        if (!materialization.EnlistsInCallerTransaction)
        {
            await EnqueueMaterializationAfterCommitAsync(project, toMaterialize, ct).ConfigureAwait(false);
        }

        // ✎ D-575: відкритий період — перерахунок його документів (формули там досі не обчислювались); після коміту.
        if (openedRecalculation is not null && leftScheduled.Count > 0)
        {
            await recalcOutbox
                .AfterCommitAsync(openedIntent, () => openedRecalculation.RequestAsync(project.Id, leftScheduled, ct), ct)
                .ConfigureAwait(false);
        }

        await SweepAwaitingOpenAsync(project, stillScheduled, ct).ConfigureAwait(false);

        await NotifyAsync(
            project, opened, NotificationEventKind.PeriodOpened, "period-opened",
            "notifications.periodOpened.subject", "notifications.periodOpened.body", ct)
            .ConfigureAwait(false);
        await NotifyAsync(
            project, graceStarted, NotificationEventKind.PeriodGraceStarted, "period-grace",
            "notifications.periodGraceStarted.subject", "notifications.periodGraceStarted.body", ct)
            .ConfigureAwait(false);

        return skipped;
    }

    /// <summary>
    /// ✎ D-575 / P-1123-18: прибирає з періодів АКТИВНОГО проєкту, що лишаються не відкритими (<c>Scheduled</c>), застарілі
    /// помилки формул (<c>calc.FormulaError</c>) і застарілі результати методологій (актуальний <c>calc.CalculationRun</c>
    /// з його <c>calc.CalculationResult</c>) — комірки порожні, доки місяць не відкриється. Значення комірок не чіпаються.
    /// </summary>
    /// <remarks>
    /// ⛔ Перерахунок у такий період більше не ходить (D-575: <c>RecalculationService</c>, <c>RecalculationJob</c>), тож
    /// пораховане до D-575 (28 × #N/A і 14 результатів грудня Land на репетиціях W15z/b11) жило б до відкриття місяця.
    /// Рішення людини P-1123-18: «прибрати їх одразу» — щогодини тут і раз на старті застосунку
    /// (<see cref="SweepAwaitingOpenAsync(CancellationToken)"/>).
    /// <para>
    /// ⚠ Прогони — ТИМ САМИМ шляхом, що прибирання D-560: прогін знімається з актуальності (<c>Superseded</c>, як при
    /// перемиканні) і віддається <see cref="ICalculationResultStore.PurgeSupersededRunsAsync"/> (той самий порядок видалення,
    /// FK, умова «лише неактуальні» в кожному DELETE); вимкнене прибирання — рядки доїсть нічна задача, а читачі вже не
    /// бачать неактуального прогону. Період, у якому є ЗАТВЕРДЖЕНИЙ аркуш, не чіпається (попередження в журнал).
    /// </para>
    /// Збій лише в журнал: прогін станів уже закомічено, наступний прогін повторить.
    /// </remarks>
    private async Task SweepAwaitingOpenAsync(Project project, List<int> periodKeys, CancellationToken ct)
    {
        if (periodKeys.Count == 0)
        {
            return;
        }

        try
        {
            var keys = periodKeys.Distinct().ToList();
            var dropped = await db.FormulaErrors
                .Where(e => keys.Contains(e.PeriodKey)
                            && db.Documents.Any(d => d.Id == e.DocumentId && d.ProjectId == project.Id))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);

            if (dropped > 0)
            {
                LogAwaitingOpenErrorsDropped(_logger, project.Code, project.Id, dropped);
            }

            await DropAwaitingOpenRunsAsync(project, keys, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogAwaitingOpenErrorsDropFailed(_logger, project.Code, project.Id, ex);
        }
    }

    /// <summary>✎ P-1123-18: актуальні прогони не відкритих періодів — з актуальності і в прибирання D-560.</summary>
    private async Task DropAwaitingOpenRunsAsync(Project project, List<int> keys, CancellationToken ct)
    {
        // ⛔ Затверджене не чіпається ніколи: період із затвердженим аркушем (стану бути не повинно) — пропуск і попередження.
        var approved = await db.ApprovalStates
            .AsNoTracking()
            .Where(a => keys.Contains(a.PeriodKey)
                        && a.Status == DocumentStatus.Approved
                        && db.Documents.Any(d => d.Id == a.DocumentId && d.ProjectId == project.Id))
            .Select(a => a.PeriodKey)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var key in approved)
        {
            LogAwaitingOpenApprovedSkipped(_logger, project.Code, project.Id, key);
        }

        var sweep = keys.Except(approved).ToList();
        if (sweep.Count == 0)
        {
            return;
        }

        var runs = await db.CalculationRuns
            .AsNoTracking()
            .Where(r => r.ProjectId == project.Id
                        && r.PeriodKey != null && sweep.Contains(r.PeriodKey.Value)
                        && r.Status == Domain.Entities.Calculations.CalculationRun.CurrentStatus)
            .Select(r => new SupersededRun(r.Id, r.PeriodKey ?? 0, r.DocumentId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (runs.Count == 0)
        {
            return;
        }

        var ids = runs.Select(r => r.RunId).ToList();
        var superseded = await db.CalculationRuns
            .Where(r => ids.Contains(r.Id) && r.Status == Domain.Entities.Calculations.CalculationRun.CurrentStatus)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(r => r.Status, Domain.Entities.Calculations.CalculationRun.SupersededStatus), ct)
            .ConfigureAwait(false);
        LogAwaitingOpenRunsSuperseded(_logger, project.Code, project.Id, superseded, sweep.Count);

        if (results is not null)
        {
            await results.PurgeSupersededRunsAsync(runs, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// ✎ P-1123-18: той самий прохід раз на старті застосунку — щоб після вікна стара видача не чекала годинної задачі.
    /// Стан — ЕФЕКТИВНИЙ на зараз (лише вперед від збереженого, як у рішенні про запис): період, чия межа відкриття вже
    /// минула, а задача станів ще не пройшла, вважається відкритим і не чіпається.
    /// </summary>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки проєктів оглянуто.</returns>
    public async Task<int> SweepAwaitingOpenAsync(CancellationToken ct)
    {
        var projects = await db.Projects
            .AsNoTracking()
            .Where(p => p.Status == ProjectStatus.Active)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var now = clock.UtcNow;

        foreach (var project in projects)
        {
            try
            {
                var yearGrace = (await windowResolver.ResolveAsync(windowDefaults, ProjectWindowFacts.Of(project), ct)
                    .ConfigureAwait(false)).PeriodGrace;
                var periods = await db.Periods
                    .AsNoTracking()
                    .Where(p => p.ProjectId == project.Id)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                var keys = periods
                    .Where(p => calculator.Effective(p, now, yearGrace) == PeriodState.Scheduled)
                    .Select(p => p.PeriodKeyValue)
                    .ToList();

                await SweepAwaitingOpenAsync(project, keys, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogAwaitingOpenErrorsDropFailed(_logger, project.Code, project.Id, ex);
            }
        }

        return projects.Count;
    }

    /// <summary>
    /// Подія <see cref="NotificationEventKind.PeriodOpened"/> (<c>Scheduled → Open</c>) або
    /// <see cref="NotificationEventKind.PeriodGraceStarted"/> (<c>Open → Grace</c>) на кожен такий період.
    /// </summary>
    /// <param name="project">Проєкт.</param>
    /// <param name="periods">Періоди, що перейшли в закоміченій транзакції.</param>
    /// <param name="kind">Подія матриці правил.</param>
    /// <param name="keyPrefix">Префікс ключа дедуплікації.</param>
    /// <param name="subjectKey">Ключ теми в каталозі.</param>
    /// <param name="bodyKey">Ключ тіла в каталозі.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ ПІСЛЯ коміту і без права валити прогін: сповіщення не транзакційні, а недоступна пошта
    /// не мусить повертати періоди проєкту в `Scheduled` чи ламати решту проєктів. Збій — у журнал.
    /// <para>
    /// ⚠ Текст — мовою каталогу за замовчуванням (як зведення збоїв): адресати каналу — явний
    /// перелік (J-4), мови одержувача система не знає. Підстановки <c>{project}</c>/<c>{period}</c>;
    /// ключ дедуплікації — проєкт+період, тож повторний прогін не дублює лист.
    /// </para>
    /// </remarks>
    private async Task NotifyAsync(
        Project project, List<Period> periods, NotificationEventKind kind, string keyPrefix,
        string subjectKey, string bodyKey, CancellationToken ct)
    {
        if (periods.Count == 0 || notifications is null || catalog is null)
        {
            return;
        }

        try
        {
            var texts = await catalog
                .GetAsync(Application.Localization.UiStringResolver.DefaultLanguage, ct)
                .ConfigureAwait(false);

            foreach (var period in periods)
            {
                var label = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{period.PeriodKeyValue} ({period.PeriodStart:yyyy-MM-dd} – {period.PeriodEnd:yyyy-MM-dd})");

                // The channel names the period once more, in the language of each reader.
                var args = new Dictionary<string, string>
                {
                    ["project"] = project.Code,
                    ["period"] = label,
                    [Application.Localization.UiStringResolver.PeriodKindDetail] = project.PeriodKind.ToString(),
                };
                var named = Application.Localization.UiStringResolver.WithLocalizedPeriods(texts, args)["period"];

                string Fill(string key)
                    => texts.Strings.GetValueOrDefault(key, key)
                        .Replace("{project}", project.Code, StringComparison.Ordinal)
                        .Replace("{period}", named, StringComparison.Ordinal);

                await notifications
                    .DispatchAsync(
                        new NotificationEvent(
                            kind,
                            NotificationSeverity.Info,
                            string.Create(CultureInfo.InvariantCulture, $"{keyPrefix}:{project.Code}:{period.PeriodKeyValue}"),
                            Fill(subjectKey),
                            Fill(bodyKey),
                            new NotificationText(subjectKey, bodyKey, args)),
                        ct)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogOpenedNotificationFailed(_logger, project.Code, project.Id, ex);
        }
    }

    /// <summary>
    /// Відкидає незбережені зміни проєкту, на якому прогін упав.
    /// </summary>
    /// <param name="project">Проєкт, що не пройшов.</param>
    /// <remarks>
    /// ⛔ Контекст спільний на весь прогін. Транзакція провалу відкотилась, але
    /// трекер лишив би періоди цього проєкту <c>Modified</c> (півзастосований
    /// <c>AdvanceTo</c>), і <c>SaveChangesAsync</c> НАСТУПНОГО проєкту записав
    /// би їх повз власну транзакцію й повз рішення про збій — або впав би на
    /// тому самому рядку, перетворивши один збій на збій усіх наступних.
    /// Не <c>ChangeTracker.Clear()</c>: решта проєктів прогону відстежується
    /// і має зберегти свій <c>CurrentPeriod</c>.
    /// </remarks>
    private void Discard(Project project)
    {
        DetachPeriods(project.Id);

        var projectEntry = db.Entry(project);
        if (projectEntry.State is EntityState.Modified)
        {
            projectEntry.CurrentValues.SetValues(projectEntry.OriginalValues);
            projectEntry.State = EntityState.Unchanged;
        }
    }

    /// <summary>Відв'язує від трекера всі періоди проєкту.</summary>
    /// <param name="projectId">Проєкт.</param>
    private void DetachPeriods(int projectId)
    {
        foreach (var entry in db.ChangeTracker.Entries<Period>()
                     .Where(e => e.Entity.ProjectId == projectId)
                     .ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    /// <summary>
    /// Пише знахідки прогону в <c>itg.MaintenanceRun</c> — туди, звідки їх
    /// бере зведення адміністраторам (<see cref="NotificationJob"/>).
    /// </summary>
    /// <remarks>
    /// ⚠ Рішення: наявний журнал обслуговування, а не нова таблиця. Рядок
    /// лише коли є що сказати: успішний прогін уже видно в <c>itg.JobProgress</c>
    /// (<c>QuartzJobAdapter</c>), а щогодинний «Succeeded» — шум. Пропуск
    /// зворотного переходу — <c>Degraded</c>, збій проєкту — <c>Failed</c>;
    /// обидва потрапляють у зведення (<c>Status != "Succeeded"</c>).
    /// <para>
    /// ⚠ Збій самого запису не ковтається: він стає ще одним збоєм прогону й
    /// іде нагору разом із рештою — інакше пропуск, який бачив лише журнал,
    /// залишився б непоміченим адміністратором.
    /// </para>
    /// </remarks>
    private async Task RecordFindingsAsync(
        List<SkippedEntry> skipped, List<FailedEntry> failures, DateTime utcNow, CancellationToken ct)
    {
        if (skipped.Count == 0 && failures.Count == 0)
        {
            return;
        }

        var status = failures.Count > 0 ? MaintenanceRunFailure.FailedStatus : "Degraded";
        var details = JsonSerializer.Serialize(
            new
            {
                skippedCount = skipped.Count,
                skipped = skipped
                    .OrderBy(s => s.Project, StringComparer.Ordinal)
                    .ThenBy(s => s.Period)
                    .Take(MaxDetailItems),
                failedCount = failures.Count,
                failed = failures
                    .Take(MaxDetailItems)
                    .Select(f => new { project = f.ProjectCode, error = Shorten(JobFailureText.For(f.Error, JobCorrelation.Current ?? "period state " + f.ProjectCode)) }),
            },
            DetailsOptions);

        MaintenanceRun? run = null;

        try
        {
            // ⚠ Та сама знахідка, уже записана за останню добу, — не повторюємо
            // (див. RepeatFindingsAfter). Порівняння точне: деталі детерміновані
            // (упорядковані, без часу), тож нова знахідка чи зниклий пропуск
            // дають новий рядок одразу.
            var repeatFrom = utcNow - RepeatFindingsAfter;
            var last = await db.MaintenanceRuns
                .AsNoTracking()
                .Where(r => r.JobCode == Code && r.StartedAt > repeatFrom && r.StartedAt <= utcNow)
                .OrderByDescending(r => r.StartedAt)
                .ThenByDescending(r => r.Id)
                .Select(r => new { r.Status, r.DetailsJson })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);

            if (last is not null && last.Status == status && last.DetailsJson == details)
            {
                return;
            }

            run = new MaintenanceRun(Code, utcNow);
            run.Complete(status, details, utcNow);
            db.MaintenanceRuns.Add(run);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Незаписаний рядок не лишається в трекері: контекст спільний зі
            // сховищем прогресу, і його наступне збереження впало б на ньому ж.
            if (run is not null)
            {
                db.Entry(run).State = EntityState.Detached;
            }

            LogFindingsNotRecorded(_logger, skipped.Count, failures.Count, ex);
            failures.Add(new FailedEntry(Code, ex));
        }
    }

    private static string Shorten(string message)
        => message.Length > MaxErrorLength ? string.Concat(message.AsSpan(0, MaxErrorLength), "…") : message;

    /// <summary>Правила поясу майданчика за збереженим ідентифікатором IANA.</summary>
    /// <remarks>
    /// ⛔ Мовчазного UTC тут НЕМАЄ і бути не може. Він був: порожній
    /// ідентифікатор повертав <c>TimeZoneInfo.Utc</c> — при тому, що сусідній
    /// коментар обіцяв протилежне. Для майданчика на <c>Asia/Atyrau</c> це
    /// зсунуло б кожну межу періоду на п'ять годин, і «31 числа о 23:59»
    /// закривалося б о 18:59 за місцем — тобто рівно посеред робочого дня,
    /// коли форми ще дозаповнюють. Помітили б це лише за скаргою «не встиг
    /// подати», і причину шукали б де завгодно, крім порожньої колонки.
    ///
    /// ⚠ Виняток тут — не аварія задачі, а єдиний спосіб дізнатися, що в базі
    /// лежить пояс, якого система не знає. Він зупиняє лише свій проєкт:
    /// решта обробляється, а виняток іде нагору наприкінці прогону.
    /// </remarks>
    private static TimeZoneInfo ResolveZone(string? timeZoneId)
        => SiteTimeZone.Create(timeZoneId).ToTimeZoneInfo();

    /// <summary>
    /// Постановка матеріалізації після коміту переходу (Quartz) з обмеженим повтором.
    /// </summary>
    /// <remarks>
    /// ⛔ L2-06 (аудит 2026-10-03): перехід уже закомічено, і повтор задачі його
    /// не побачить — тож транзієнтний збій постановки повторюється тут
    /// (<see cref="MaterializationRetries"/>, 1/2/4 с), а остаточний — <c>Error</c>
    /// з переліком періодів: інакшого сліду, які точки лишились сирими, немає.
    /// </remarks>
    private async Task EnqueueMaterializationAfterCommitAsync(
        Project project, List<int> periodKeys, CancellationToken ct)
    {
        for (var retry = 1; ; retry++)
        {
            try
            {
                await materialization
                    .EnqueueAfterTransitionAsync(project.Id, periodKeys, ct)
                    .ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && retry <= MaterializationRetries)
            {
                LogMaterializationRetrying(_logger, project.Code, project.Id, retry, ex);
                await Task.Delay(MaterializationRetryDelay(retry), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogMaterializationLost(
                    _logger, project.Code, project.Id,
                    string.Join(",", periodKeys.Select(k => k.ToString(CultureInfo.InvariantCulture))), ex);
                throw;
            }
        }
    }

    /// <summary>Пропущений зворотний перехід — пункт <c>DetailsJson</c>.</summary>
    private sealed record SkippedEntry(string Project, int Period, string From, string To, string Reason, string ReasonKey);

    /// <summary>Проєкт, на якому прогін упав.</summary>
    private sealed record FailedEntry(string ProjectCode, Exception Error);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "PeriodStateJob: період {PeriodKey} проєкту {ProjectCode} ({ProjectId}) — зворотний перехід {From} → {To} пропущено. {Reason}")]
    private static partial void LogBackwardTransitionSkipped(
        ILogger logger, string projectCode, int projectId, int periodKey, PeriodState from, PeriodState to, string reason);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "PeriodStateJob: проєкт {ProjectCode} ({ProjectId}) не оброблено; решта проєктів обробляється далі.")]
    private static partial void LogProjectFailed(ILogger logger, string projectCode, int projectId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "PeriodStateJob: не вдалося записати знахідки прогону в itg.MaintenanceRun (пропусків {Skipped}, збоїв {Failed}).")]
    private static partial void LogFindingsNotRecorded(ILogger logger, int skipped, int failed, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "PeriodStateJob: прострочені винятки «місяць відкрито для документа» не закрито; діяти вони вже перестали, відмітку й журнал допише наступний прогін.")]
    private static partial void LogDocumentReopensFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "PeriodStateJob: системно відкрито періодів — {Count}; поставлено разовий пошук осиротілих рядків.")]
    private static partial void LogOrphanScanEnqueued(ILogger logger, int count);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "PeriodStateJob: проєкт {ProjectCode} ({ProjectId}) — сповіщення «період відкрито» не розіслано; стани періодів уже збережено.")]
    private static partial void LogOpenedNotificationFailed(ILogger logger, string projectCode, int projectId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "PeriodStateJob: проєкт {ProjectCode} ({ProjectId}) — знято {Count} застарілих помилок формул не відкритих періодів (D-575).")]
    private static partial void LogAwaitingOpenErrorsDropped(ILogger logger, string projectCode, int projectId, int count);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "PeriodStateJob: проєкт {ProjectCode} ({ProjectId}) — застарілі помилки формул не відкритих періодів (D-575) "
            + "не знято; стани вже збережено, наступний прогін повторить.")]
    private static partial void LogAwaitingOpenErrorsDropFailed(ILogger logger, string projectCode, int projectId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "PeriodStateJob: проєкт {ProjectCode} ({ProjectId}) — знято з актуальності {Count} прогонів методологій не відкритих періодів ({Periods}) (P-1123-18); рядки прибирає шлях D-560.")]
    private static partial void LogAwaitingOpenRunsSuperseded(ILogger logger, string projectCode, int projectId, int count, int periods);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "PeriodStateJob: проєкт {ProjectCode} ({ProjectId}) — не відкритий період {PeriodKey} має ЗАТВЕРДЖЕНИЙ аркуш; його результати методологій не прибираються (P-1123-18).")]
    private static partial void LogAwaitingOpenApprovedSkipped(ILogger logger, string projectCode, int projectId, int periodKey);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "PeriodStateJob: системно відкрито періодів — {Count}, але пошук осиротілих рядків НЕ поставлено; "
            + "позначки оновить нічний прохід.")]
    private static partial void LogOrphanScanNotEnqueued(ILogger logger, int count, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "PeriodStateJob: проєкт {ProjectCode} ({ProjectId}) — постановка матеріалізації після переходу не вдалась, повтор {Retry}.")]
    private static partial void LogMaterializationRetrying(
        ILogger logger, string projectCode, int projectId, int retry, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "PeriodStateJob: проєкт {ProjectCode} ({ProjectId}) — матеріалізацію періодів {PeriodKeys} НЕ поставлено після переходу; "
            + "точки цих періодів лишаться сирими, доки її не поставлять вручну.")]
    private static partial void LogMaterializationLost(
        ILogger logger, string projectCode, int projectId, string periodKeys, Exception exception);
}
