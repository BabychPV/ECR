using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Збір даних із зовнішнього джерела за розкладом.
/// </summary>
/// <remarks>
/// Простій джерела має бути **затримкою, а не втратою** (ФВ-11.3):
/// обслуговування PI AF відбуватиметься незалежно від нашої згоди. Тому
/// відмова джерела не робить задачу невдалою — діапазон іде в catch-up.
/// <para>
/// ⛔ Виняток один і він наш дефект, а не властивість контуру (<c>H-20</c>):
/// <c>401</c>/<c>403</c>. Такий збір задачу **валить**, нічого не ставить у
/// чергу і надсилає алерт негайно, не чекаючи погодинного зведення. Доти збір
/// із неправильними обліковими даними завершувався успішно з нулем рядків, і
/// відрізнити його від справного джерела, яке просто мовчить, не міг ніхто.
/// </para>
/// </remarks>
public sealed partial class CollectionJob(
    ICollectionRunner runner,
    EcrDbContext db,
    IBackgroundJobScheduler jobs,
    IClock clock,
    INotificationOutbox outbox,
    Integration.OutboxDispatcher dispatcher,
    IRegistrySyncJob registrySync,
    IRowStore? rowStore = null,
    ICellFillers? fillers = null,
    ILogger<CollectionJob>? logger = null) : ICollectionJob
{
    /// <summary>How many of the shared cells the line of the log names; it always tells the whole count.</summary>
    private const int SharedCellsNamed = 5;

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "CollectionJob: source entity {SourceEntityId}: {Count} cells are filled by more than one machine, their numbers replace each other: {Cells}. Leave one for each cell")]
    private static partial void LogSharedCells(ILogger logger, int sourceEntityId, int count, string cells);

    /// <summary>New pairs are refused where they are set up; those from before that go on, and the log says so once per run.</summary>
    private async Task NameSharedCellsAsync(int sourceEntityId, CancellationToken ct)
    {
        if (fillers is null)
        {
            return;
        }

        var shared = await fillers.SharedOfSourceAsync(sourceEntityId, ct).ConfigureAwait(false);
        if (shared.Count > 0)
        {
            var named = shared.Take(SharedCellsNamed).Select(c => $"{c.Column}/{c.RowKey ?? "*"} ({string.Join(", ", c.Kinds)})");
            LogSharedCells(
                _logger, sourceEntityId, shared.Count, string.Join("; ", named) + (shared.Count > SharedCellsNamed ? "; ..." : string.Empty));
        }
    }

    /// <summary>Код задачі в черзі.</summary>
    public static string Code => "collection";

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var request = CollectionJobRequest.Parse(payload);

        // fx-source-entity-active-toggle (огляд #1280): сутність вимкнено з інтерфейсу — задача (тик розкладу, що встиг
        // спрацювати, «Зібрати» з черги, вікно наздоганяння) завершується чисто з причиною, без читання джерела, синку
        // довідника/подій і руху розкладу. Невдача тут означала б «Failed» на кожен тик за стан, який адміністратор обрав сам.
        if (await db.SourceEntities.AsNoTracking()
                .AnyAsync(e => e.Id == request.SourceEntityId && !e.IsActive, ct)
                .ConfigureAwait(false))
        {
            await progress
                .ReportKeyAsync(
                    100,
                    "jobs.collectionEntityInactive",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["sourceEntityId"] = request.SourceEntityId.ToString(CultureInfo.InvariantCulture),
                    },
                    ct)
                .ConfigureAwait(false);

            return;
        }

        var schedule = await ScheduleAsync(request.SourceEntityId, ct).ConfigureAwait(false);

        var now = clock.UtcNow;

        // ФВ-13.15: розклад із залежністю чекає успішного прогону залежного розкладу того ж
        // з'єднання. ⚠ Лише плановий запуск (без вікна й не з кнопки «Зібрати»): ручний і
        // наздоганяння не блокуються. Пропуск — затримка, не втрата: наступний запуск за cron
        // перевірить знову, а прогалину закриє наздоганяння; вічно залежність не блокує
        // (`CollectionSchedule.IsDependencyMet`).
        if (schedule?.DependsOnScheduleId is { } dependsOnId
            && request is { Manual: not true, FromUtc: null, ToUtc: null })
        {
            var dependency = await db.CollectionSchedules
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == dependsOnId, ct)
                .ConfigureAwait(false);

            if (!schedule.IsDependencyMet(dependency, now))
            {
                await progress
                    .ReportKeyAsync(
                        100,
                        "jobs.collectionDependencyWaiting",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["sourceEntityId"] = request.SourceEntityId.ToString(CultureInfo.InvariantCulture),
                            ["dependsOn"] = dependsOnId.ToString(CultureInfo.InvariantCulture),
                        },
                        ct)
                    .ConfigureAwait(false);

                // Пропуск видно в журналі покриття (не лише в прогресі задачі). Подія — не покриття:
                // інтервал лишається прогалиною. Мітка — початок години: пропуски одного розкладу
                // в межах години дедуплікуються (`RecordCoverageEventAsync`), журнал не засипається.
                var slot = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
                await new Persistence.CollectionStore(db, clock)
                    .RecordCoverageEventAsync(
                        request.SourceEntityId,
                        sourcePath: null,
                        slot,
                        slot,
                        CollectionCoverage.SkippedDependency,
                        "dependencyWaiting",
                        new JobProgressMessageEnvelope(
                            "coverageEvents.skippedDependency",
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["sourceEntityId"] = request.SourceEntityId.ToString(CultureInfo.InvariantCulture),
                                ["dependsOn"] = dependsOnId.ToString(CultureInfo.InvariantCulture),
                            }),
                        ct)
                    .ConfigureAwait(false);

                return;
            }
        }

        await NameSharedCellsAsync(request.SourceEntityId, ct).ConfigureAwait(false);

        // ⛔ Сутність, прив'язана до довідника, — не часовий ряд (ФВ-8.11, S5):
        // її атрибути — поточні значення полів записів, і збирати їх у
        // ext.RawDataPoint з матеріалізацією в комірки означало б записати
        // довідник у документи. Той самий розклад і та сама кнопка «Зібрати»
        // ведуть у синк довідника замість збору.
        if (await IsRegistryBoundAsync(request.SourceEntityId, ct).ConfigureAwait(false))
        {
            await registrySync.ExecuteAsync(request.SourceEntityId, ct).ConfigureAwait(false);

            if (schedule is not null)
            {
                // Прогін фіксується, watermark — ні: у синку довідника немає
                // «зібраного до» моменту.
                await SaveRunAsync(db, schedule, now, watermark: null, ct).ConfigureAwait(false);
            }

            return;
        }

        // HSE301 A5b: сутність — шаблон ПОДІЙ (є активний `SourceEventMap`). Точок вона не має:
        // збирач шукав би за її кодом-шаблоном сирий тег. Без мапінгів атрибутів точок збір
        // замінює синк подій (той самий розклад і та сама кнопка); з мапінгами — після збору.
        var hasEventMap = await db.SourceEventMaps
            .AsNoTracking()
            .AnyAsync(m => m.SourceEntityId == request.SourceEntityId && m.IsActive, ct)
            .ConfigureAwait(false);

        if (hasEventMap
            && !await db.EntityFieldMaps.AsNoTracking()
                .AnyAsync(m => m.SourceEntityId == request.SourceEntityId, ct)
                .ConfigureAwait(false))
        {
            // ✎ integ-pi-source-wizard lane 3: плановий прогін сутності з роллю «час зміни» — дельтою від межі, але
            // поки сьогодні не було УСПІШНОГО повного читання — повне (`CollectionSchedule.DeltaSince`: доказ — межа, яку ставить
            // сам синк після успіху, а не LastRunAt постановки в чергу; огляд #1144 MED-2).
            var delta = request is { Manual: not true, FromUtc: null, ToUtc: null } && schedule is not null
                ? schedule.DeltaSince(now)
                : null;
            var sync = await EnqueueEventSyncAsync(request, ct, delta).ConfigureAwait(false);
            await PassTheRequestOnAsync(request, sync, progress, ct).ConfigureAwait(false);

            if (schedule is not null)
            {
                // Прогін фіксується, watermark — ні: «зібраного до» моменту в синку подій немає; межу дельти рухає сам синк.
                await SaveRunAsync(db, schedule, now, watermark: null, ct).ConfigureAwait(false);
            }

            return;
        }

        var to = request.ToUtc ?? now;

        // ⚠ Початок береться з LookbackDays, а НЕ з Watermark. Watermark —
        // оптимізація, а не стан (ER-I-03): перекриття назад закриє проміжок
        // повторно, а природний ключ ext.RawDataPoint не дасть подвоїти точки.
        var from = request.FromUtc ?? to.AddDays(-(schedule?.LookbackDays ?? DefaultLookbackDays));

        await progress
            .ReportKeyAsync(
                5,
                "jobs.collectionRange",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["sourceEntityId"] = request.SourceEntityId.ToString(CultureInfo.InvariantCulture),
                    ["from"] = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["to"] = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                },
                ct)
            .ConfigureAwait(false);

        CollectionRunSummary? summary;
        try
        {
            // ⚠ Ідемпотентність забезпечує збирач: повторний запуск того самого
            // діапазону не дублює даних. Тому задача НЕ перевіряє «а чи вже
            // збирали» — така перевірка була б другим місцем, де живе те саме
            // правило, і розійшлася б із першим.
            summary = await runner
                .RunAsync(request.SourceEntityId, from, to, progress, ct)
                .ConfigureAwait(false);
        }
        catch (SourceAuthenticationException failure)
        {
            await AlertAuthenticationAsync(request.SourceEntityId, failure, ct).ConfigureAwait(false);

            // ⛔ Кидаємо далі. Задача мусить стати `Failed`: `Succeeded` тут
            // означав би, що система вважає роботу зробленою — і наступного
            // разу спробує рівно те саме з тими самими обліковими даними.
            //
            // ⛔ Watermark НЕ рухається і матеріалізація НЕ ставиться: після
            // відмови в автентифікації в черзі не лишається нічого, що
            // повторило б запит.
            throw;
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // ⛔ Аудит 31.10 (D-462): прогін упав ПІСЛЯ того, як частину шматків уже записано й зниклі точки видалено
            // (кожен шматок комітиться сам). Без матеріалізації комірки лишалися б зі старими числами, а наступний
            // прогін тих точок уже не бачить — перерахувати їх нема кому. Тож вікно прогону (видалення — лише в ньому)
            // ставиться на матеріалізацію й тоді; збій постановки не ховає справжньої причини.
            try
            {
                await EnqueueMaterializationAsync(request.SourceEntityId, from, to, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Найкраща спроба: причина задачі — `failure`, вона летить далі.
            }

            throw;
        }

        // ⛔ I1-06: `Degraded` (джерело відмовило чи не вклалося в час; діапазон непокритий і піде в наздоганяння) -
        // НЕ успішний прогін розкладу. `LastRunAt` читає залежність (ФВ-13.15: «спершу залежний, потім цей»), і
        // «відбіг» на відмові джерела пускав залежні розклади збирати, коли їхні вхідні дані не підтягнуто; а
        // watermark рухається лише за успішним прогоном. Залежність не блокує вічно (`MaxDependencyStaleness`), а
        // наступний тик за cron повторить збір.
        if (schedule is not null && summary?.Degraded != true)
        {
            // Watermark рухається лише за успішним прогоном і лише вперед. Огляд #1092: нічого не прочитано
            // (сутність без адрес) — прогін фіксується, watermark — ні.
            await SaveRunAsync(db, schedule, now, summary?.NothingRead == true ? null : to, ct).ConfigureAwait(false);
        }

        // ⛔ Аудит I1-01: наздоганяння читає прогалини до 45 діб ДО `from` — їхні точки мусять дійти
        // й до комірок минулого періоду. Раніше матеріалізація ставилася лише на [from, to], і
        // місяць у Grace, чиї дані дочитали пізніше, лишався із заниженим числом: Grace→Closed
        // матеріалізації не ставить, а повторного збору за той діапазон ніхто не запускає.
        var materializeFrom = summary?.ReadFromUtc is { } readFrom && readFrom < from ? readFrom : from;
        await EnqueueMaterializationAsync(request.SourceEntityId, materializeFrom, to, ct).ConfigureAwait(false);

        if (hasEventMap)
        {
            var sync = await EnqueueEventSyncAsync(request, ct).ConfigureAwait(false);
            await PassTheRequestOnAsync(request, sync, progress, ct).ConfigureAwait(false);
        }

        await ContinueAsync(request, from, to, summary, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Скільки разів поспіль продовжується ОДИН ручний діапазон (D-462).</summary>
    /// <remarks>
    /// ⚠ Запобіжник, а не робочий режим: кожне продовження мусить просунутися (<c>resume &gt; from</c>), тож
    /// ланцюг скінченний і без стелі; стеля лише не дає джерелу, що віддає по краплі, тримати чергу добу.
    /// Сто прогонів по 15 хв — понад добу читання одного діапазону.
    /// </remarks>
    public const int MaxContinuations = 100;

    /// <summary>
    /// Ставить продовження ручного діапазону, який прогін не встиг прочитати до кінця за ліміт (D-462).
    /// </summary>
    /// <param name="request">Завдання цього прогону.</param>
    /// <param name="from">Початок прочитаного діапазону.</param>
    /// <param name="to">Кінець діапазону — фіксований для всього ланцюга.</param>
    /// <param name="summary">Підсумок прогону: <see cref="CollectionRunSummary.ResumeFromUtc"/> — місце зупинки.</param>
    /// <param name="progress">Прогрес задачі; несе її ідентифікатор (автор продовження — автор задачі).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ P1 аудиту PI: ручний збір довгого діапазону, що не вкладався в 15 хв, обривався і наступного разу
    /// починав спочатку — і обривався там само; наздоганяння бачить лише 45 діб. Тепер продовження стоїть у черзі
    /// (стійка контрольна точка — сам payload: <c>FromUtc</c> = місце зупинки), і кожен прогін читає далі.
    /// <para>
    /// ⚠ Лише явний діапазон (кнопка «Зібрати» з межами): плановий прогін за годинником продовжується наступним
    /// тиком і наздоганянням — шматки, прочитані до обриву, уже покриті. Продовження — звичайна задача збору:
    /// той самий лок запису точок і та сама ідемпотентність (природний ключ), тож паралельний ручний чи
    /// плановий збір тієї ж сутності нічого не подвоїть.
    /// </para>
    /// </remarks>
    private async Task ContinueAsync(
        CollectionJobRequest request,
        DateTime from,
        DateTime to,
        CollectionRunSummary? summary,
        IJobProgress progress,
        CancellationToken ct)
    {
        if (request.FromUtc is null
            || summary?.ResumeFromUtc is not { } resume
            || resume <= from
            || resume >= to)
        {
            return;
        }

        var next = (request.Continuation ?? 0) + 1;

        if (next > MaxContinuations)
        {
            return;
        }

        var author = progress is IJobIdentity identity
            ? await jobs.GetCreatedByUserIdAsync(identity.JobId, ct).ConfigureAwait(false)
            : null;

        await jobs
            .EnqueueAsync<ICollectionJob>(
                new CollectionJobRequest(request.SourceEntityId, resume, to, Manual: true, Continuation: next),
                ct,
                author)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Ставить синк подій сутності (HSE301 A5b): ціль — сутність, БЕЗ витіснення — сплеск постановок
    /// (розклад плюс кнопка) зливається в одну задачу, а виконувана не переривається.
    /// </summary>
    /// <param name="request">Завдання збору: вікно, якщо його задано, іде в синк без змін.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="changedSinceUtc">✎ integ-pi-source-wizard lane 3: межа дельти; <c>null</c> — повне читання.</param>
    private Task<string> EnqueueEventSyncAsync(CollectionJobRequest request, CancellationToken ct, DateTime? changedSinceUtc = null)
        => jobs.EnqueueCoalescedAsync<ISourceEventSyncJob>(
            SourceEventSyncTarget.Of(request.SourceEntityId),
            new SourceEventSyncRequest(request.SourceEntityId, request.FromUtc, request.ToUtc, ChangedSinceUtc: changedSinceUtc),
            ct);

    /// <summary>
    /// "Read now" for an entity of events: the read itself is the synchronization queued here, so who pressed is shown it and its result.
    /// </summary>
    private async Task PassTheRequestOnAsync(CollectionJobRequest request, string queuedJobId, IJobProgress progress, CancellationToken ct)
    {
        if (request.Manual == true && progress is IJobIdentity identity
            && await jobs.GetCreatedByUserIdAsync(identity.JobId, ct).ConfigureAwait(false) is { } person
            && await jobs.WasAskedByAsync(identity.JobId, person, ct).ConfigureAwait(false))
        {
            await jobs.MarkAskedAsync(queuedJobId, person, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ставить у чергу і НЕГАЙНО надсилає алерт про відмову в автентифікації.
    /// </summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="failure">Відмова, як її сформулював збирач.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Негайно, а не зі зведенням (<c>D-125</c>). Зведення ходить щогодини;
    /// збір, який не автентифікується, не збере нічого й за цю годину, і за
    /// решту ночі. Алерт, що приходить уранці, повідомляє про втрачений
    /// нічний прогін, а не запобігає йому.
    ///
    /// ⚠ Подія однаково лягає в чергу: без запису в <c>itg.NotificationOutbox</c>
    /// ненадісланий лист (пошта лежить, транспорт не налаштований) зник би
    /// безслідно, і «алерт надіслано» означало б лише «ми спробували».
    ///
    /// ⚠ Адресати — <c>null</c>: їх визначає політика розсилки за
    /// <c>sec.User.ReceivesAlerts</c>, як і для решти подій.
    /// </remarks>
    private async Task AlertAuthenticationAsync(
        int sourceEntityId, SourceAuthenticationException failure, CancellationToken ct)
    {
        var source = await db.SourceEntities
            .AsNoTracking()
            .Where(e => e.Id == sourceEntityId)
            .Select(e => new { e.Code, e.DataSourceId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var code = source?.Code ?? sourceEntityId.ToString(CultureInfo.InvariantCulture);

        var enqueued = source is null
            ? await EnqueueAuthenticationAlertAsync(code, failure.Message, ct).ConfigureAwait(false)
            : await EnqueueConnectionAlertOnceAsync(source.DataSourceId, code, failure.Message, ct)
                .ConfigureAwait(false);

        if (!enqueued)
        {
            // ⛔ J1-01: з'єднання вже алертили у вікні тиші — нового листа немає, і чужу чергу
            // цей тик теж не чіпає. Сама відмова лишається в журналі прогону та у зведенні.
            return;
        }

        // ⛔ J1-01: відправляється ЛИШЕ подія цього виду. Повний `FlushAsync` з кожної
        // сутності, що впала на тику, при недоступній пошті робив `Attempts++` усім
        // `Pending` (зведенням теж) — і «5 спроб = 5 годин» вичерпувалось за хвилини.
        await dispatcher.FlushAsync(CollectionFailure.AlertEventCode, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Скільки часу повторна відмова в автентифікації ТОГО САМОГО з'єднання не дає нового
    /// негайного листа (J1-01).
    /// </summary>
    /// <remarks>
    /// ⛔ Розклад збору — на СУТНІСТЬ, а облікові дані — на З'ЄДНАННЯ. Протермінований
    /// пароль валив усі сутності з'єднання на кожному тику їхнього cron, і кожна клала
    /// окремий негайний лист усім адміністраторам: 50 сутностей з погодинним cron —
    /// 1 200 листів на добу кожному, поки хтось не змінить пароль. Одна година (рішення
    /// людини 10.10, D-353; було 6 год) — перша відмова лишається «негайною», а нагадування
    /// приходить не частіше раз на годину, доки проблему не усунуто; між листами відмови
    /// видно в погодинному зведенні.
    /// </remarks>
    public static readonly TimeSpan AuthAlertQuietPeriod = TimeSpan.FromHours(1);

    /// <summary>Скільки мс чекати замок дедуплікації алерту з'єднання.</summary>
    private const int AuthAlertLockTimeoutMs = 15000;

    /// <summary>
    /// Мітка з'єднання в кінці тексту алерту — за нею шукається попередній лист того ж
    /// з'єднання (J1-01).
    /// </summary>
    /// <param name="dataSourceId">Ідентифікатор з'єднання (<c>ext.DataSource</c>).</param>
    /// <returns>Рядок, яким закінчується тіло алерту.</returns>
    /// <remarks>
    /// ⚠ Мітка в ТЕКСТІ, а не окрема колонка: колонка — це міграція схеми заради ключа
    /// дедуплікації однієї події. <c>#</c> перед числом не дає <c>#12</c> збігтися з <c>#112</c>.
    /// </remarks>
    public static string ConnectionTag(int dataSourceId)
        => "[connection #" + dataSourceId.ToString(CultureInfo.InvariantCulture) + "]";

    /// <summary>
    /// Кладе алерт з'єднання в чергу, якщо в межах <see cref="AuthAlertQuietPeriod"/> його ще
    /// не клали (або попередній провалився остаточно).
    /// </summary>
    /// <param name="dataSourceId">З'єднання сутності.</param>
    /// <param name="code">Код сутності — для теми листа.</param>
    /// <param name="message">Текст відмови від збирача.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>true</c>, якщо подію покладено і закомічено.</returns>
    /// <remarks>
    /// ⛔ Перевірка й вставка — під транзакційним <c>sp_getapplock</c> на з'єднання: сутності
    /// одного з'єднання з однаковим cron падають на ТОМУ САМОМУ тику паралельно (кожна —
    /// окремий Quartz <c>JobKey</c>), і без замка всі вони побачили б «ще не алертили».
    /// Таймаут замка — не привід мовчати: лист кладеться без дедуплікації (дубль краще за тишу).
    ///
    /// ⚠ <c>Failed</c> не рахується: лист, що так і не пішов, вікна тиші не відкриває.
    /// </remarks>
    private async Task<bool> EnqueueConnectionAlertOnceAsync(
        int dataSourceId, string code, string message, CancellationToken ct)
    {
        var tag = ConnectionTag(dataSourceId);
        var body = message
            + "\n\nRepeated failures of this connection within "
            + ((int)AuthAlertQuietPeriod.TotalHours).ToString(CultureInfo.InvariantCulture)
            + " h send no separate mails; they appear in the hourly digest.\n"
            + tag;

        var strategy = db.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async () =>
        {
            // ⚠ Повтор стратегії виконує замикання знову над тим самим трекером: подія,
            // додана невдалою спробою, не має поїхати другим рядком.
            foreach (var stale in db.ChangeTracker.Entries<NotificationOutboxItem>()
                         .Where(e => e.State == EntityState.Added
                                     && e.Entity.EventCode == CollectionFailure.AlertEventCode)
                         .ToList())
            {
                stale.State = EntityState.Detached;
            }

            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            var result = new Microsoft.Data.SqlClient.SqlParameter("@rc", System.Data.SqlDbType.Int)
            {
                Direction = System.Data.ParameterDirection.Output,
            };
            await db.Database.ExecuteSqlRawAsync(
                "EXEC @rc = sp_getapplock @Resource = @res, @LockMode = N'Exclusive', "
                + "@LockOwner = N'Transaction', @LockTimeout = @timeout;",
                [
                    result,
                    new Microsoft.Data.SqlClient.SqlParameter(
                        "@res", "ecr.collection-auth-alert." + dataSourceId.ToString(CultureInfo.InvariantCulture)),
                    new Microsoft.Data.SqlClient.SqlParameter("@timeout", AuthAlertLockTimeoutMs),
                ],
                ct).ConfigureAwait(false);

            if (result.Value is int rc && rc >= 0)
            {
                var quietFrom = clock.UtcNow - AuthAlertQuietPeriod;
                var alreadyAlerted = await db.NotificationOutbox
                    .AsNoTracking()
                    .AnyAsync(
                        n => n.EventCode == CollectionFailure.AlertEventCode
                             && n.CreatedAt >= quietFrom
                             && n.State != "Failed"
                             && n.Body.EndsWith(tag),
                        ct)
                    .ConfigureAwait(false);

                if (alreadyAlerted)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    return false;
                }
            }

            await outbox
                .EnqueueAsync(
                    CollectionFailure.AlertEventCode,
                    CollectionFailure.AlertSubject(code),
                    body,
                    recipients: null,
                    ct)
                .ConfigureAwait(false);

            // ⚠ Порт кладе подію в набір змін і НЕ зберігає його сам — саме щоб
            // подія їхала комітом того, що її породило. Тут породжувача-транзакції
            // немає, тому коміт робиться явно, і лише після нього має сенс
            // відправляти.
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }

    /// <summary>Алерт без дедуплікації — для сутності, якої вже немає в базі (з'єднання невідоме).</summary>
    /// <param name="code">Ідентифікатор сутності текстом.</param>
    /// <param name="message">Текст відмови від збирача.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Завжди <c>true</c>.</returns>
    private async Task<bool> EnqueueAuthenticationAlertAsync(string code, string message, CancellationToken ct)
    {
        await outbox
            .EnqueueAsync(
                CollectionFailure.AlertEventCode,
                CollectionFailure.AlertSubject(code),
                message,
                recipients: null,
                ct)
            .ConfigureAwait(false);

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Ставить у чергу перенесення зібраних точок у комірки (<c>D-118</c>).
    /// </summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="from">Початок зібраного інтервалу.</param>
    /// <param name="to">Кінець інтервалу, виключно.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ ОКРЕМА задача, а не продовження цієї. Збір і матеріалізація мають
    /// різну ціну відмови: невдалий збір повторюється безслідно, а невдалий
    /// запис у комірки лишає документ напівзаповненим. Об'єднати їх означало б
    /// повторювати збір щоразу, коли не вдався запис.
    ///
    /// ⚠ Ставиться ПІСЛЯ успішного збору — не при відкритті документа (бюджет
    /// 400 мс) і не при поданні (запізно).
    ///
    /// ⚠ Адресат шукається за мапінгами: одна сутність джерела може живити
    /// кілька таблиць у кількох документах, і кожна пара «документ + таблиця»
    /// отримує власне завдання. Спільне завдання на всі означало б, що збій в
    /// одному документі зупиняє перенесення в решту.
    /// </remarks>
    private async Task EnqueueMaterializationAsync(
        int sourceEntityId, DateTime from, DateTime to, CancellationToken ct)
    {
        // ⛔ D16-03: задача — лише в екземпляри, чий ПЕРІОД перетинає вікно
        // збору. Раніше її отримував кожен екземпляр усіх періодів, і всі вони
        // згортали одне вікно — одне й те саме число в січень і лютий, а
        // `Scheduled`-періоди щопрогону писали хибне «пізній збір лишається
        // сирим». За станом НЕ фільтруємо: закритий період, що перетинає вікно,
        // і далі має отримати `SkippedPeriodClosed`.
        //
        // ⚠ Точна межа — у поясі проєкту (`Period.UtcBounds`), тож у запиті лише
        // грубий фільтр за датами з запасом у добу в обидва боки (пояс ≤ ±14 год),
        // а точний — у пам'яті.
        //
        // ⛔ Період, що ВІДКРИВСЯ поза вікном, тут НЕ добирається (була гілка
        // `StateChangedAt >= LastRunAt`, 8d1929e1). Задачу йому ставить сам
        // перехід — `IMaterializationScheduler` після коміту `PeriodStateJob` і
        // активації проєкту; друга постановка звідси давала б дубль на кожне
        // відкриття, а за вимкненого розкладу не спрацювала б узагалі. Тут
        // лишається постановка за перетином вікна — для точок, зібраних уже
        // під час `Open`.
        //
        // ⛔ RC14B P3-2: екземпляри таблиць свіжого документа ще не існують (створюються ліниво
        // першим читанням) - спершу заводимо їх, інакше добір нижче не знайде адресата, і перший
        // збір одразу після створення документа нічого не запише.
        var periodEndNotBefore = DateOnly.FromDateTime(from).AddDays(-1);
        var periodStartNotAfter = DateOnly.FromDateTime(to).AddDays(1);
        await MaterializationTargets
            .EnsureInstancesAsync(
                db, rowStore, sourceEntityId, projectId: null, periodKeys: null,
                periodEndNotBefore, periodStartNotAfter, ct)
            .ConfigureAwait(false);

        // ⛔ Every document: with a limit the documents and months beyond it kept their values raw, without a word.
        var targets = (await MaterializationTargets
                .FindAsync(
                    db,
                    sourceEntityId,
                    projectId: null,
                    periodKeys: null,
                    periodEndNotBefore,
                    periodStartNotAfter,
                    ct)
                .ConfigureAwait(false))
            .Where(t => t.UtcBounds().Overlaps(from, to))
            .ToList();

        await MaterializationTargets.EnqueueAsync(jobs, targets, (from, to), ct).ConfigureAwait(false);
    }

    /// <summary>Скільки днів перекривати, коли розкладу немає.</summary>
    /// <remarks>
    /// Сім діб — той самий запас, що й у <c>ext.CollectionSchedule</c> за
    /// замовчуванням. Розбіжність між ручним і плановим збором була б
    /// найгіршою: обидва «працюють», а дані різні.
    /// </remarks>
    private const int DefaultLookbackDays = 7;

    /// <summary>Фіксує успішний прогін на розкладі.</summary>
    /// <remarks>
    /// ⛔ Розклад прочитано ДО збору, а збір триває години: відколи рядок має
    /// <c>rowversion</c>, правка cron посеред збору дала б конфлікт версії — і
    /// успішний збір став би <c>Failed</c>. Тому на конфлікт рядок
    /// перечитується і прогін фіксується поверх чужої правки, не затираючи її.
    /// </remarks>
    public static async Task SaveRunAsync(
        EcrDbContext db,
        Domain.Entities.External.CollectionSchedule schedule,
        DateTime now,
        DateTime? watermark,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(schedule);

        schedule.MarkRun(now, watermark);

        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            await db.Entry(schedule).ReloadAsync(ct).ConfigureAwait(false);
            schedule.MarkRun(now, watermark);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Сутність наповнює довідник (<c>ext.SourceEntity.RegistryDefId</c>).</summary>
    private Task<bool> IsRegistryBoundAsync(int sourceEntityId, CancellationToken ct)
        => db.SourceEntities
            .AsNoTracking()
            .AnyAsync(e => e.Id == sourceEntityId && e.RegistryDefId != null, ct);

    /// <summary>Розклад сутності; <c>null</c> — збір запустили руками.</summary>
    private Task<Domain.Entities.External.CollectionSchedule?> ScheduleAsync(
        int sourceEntityId, CancellationToken ct)
        => db.CollectionSchedules
            .FirstOrDefaultAsync(s => s.SourceEntityId == sourceEntityId && s.IsEnabled, ct);
}

/// <summary>Завдання на збір.</summary>
/// <param name="SourceEntityId">Сутність джерела.</param>
/// <param name="FromUtc">Початок; <c>null</c> — за <c>LookbackDays</c> розкладу.</param>
/// <param name="ToUtc">Кінець; <c>null</c> — «зараз».</param>
/// <param name="Manual"><c>true</c> — запуск людиною (кнопка «Зібрати»): залежність розкладу не перевіряється (ФВ-13.15).</param>
/// <param name="Continuation">
/// D-462: порядковий номер продовження ручного діапазону, що не вклався в ліміт прогону; <c>null</c> — перший прогін.
/// ⚠ <c>null</c> не серіалізується — payload планового збору (ключ періодичної задачі) лишається тим самим.
/// </param>
public sealed record CollectionJobRequest(
    int SourceEntityId,
    DateTime? FromUtc,
    DateTime? ToUtc,
    bool? Manual = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? Continuation = null)
{
    /// <summary>Налаштування розбору; спільні на всі виклики.</summary>
    private static readonly System.Text.Json.JsonSerializerOptions Options =
        new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>Розбирає завдання черги.</summary>
    /// <param name="payload">Завдання: типізоване або JSON.</param>
    public static CollectionJobRequest Parse(object? payload)
    {
        if (payload is CollectionJobRequest typed)
        {
            return typed;
        }

        var json = payload as string ?? System.Text.Json.JsonSerializer.Serialize(payload);

        var request = System.Text.Json.JsonSerializer.Deserialize<CollectionJobRequest>(json, Options)
                      ?? throw new InvalidOperationException(
                          "Collection job cannot be parsed: unknown payload shape.");

        // ⛔ Нульова сутність — не «збирати все». Задача без адресата мовчки
        // не збирала б нічого, і побачити це можна було б лише за порожнім
        // журналом покриття через місяць.
        if (request.SourceEntityId <= 0)
        {
            throw new InvalidOperationException(
                "Collection job names no source entity: nothing to collect.");
        }

        return request;
    }
}
