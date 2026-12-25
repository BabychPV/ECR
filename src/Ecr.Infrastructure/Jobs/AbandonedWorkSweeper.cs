// src/Ecr.Infrastructure/Jobs/AbandonedWorkSweeper.cs
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Прибирання покинутої роботи: завислі <c>itg.JobProgress</c>,
/// <c>itg.CollectionRun</c>, <c>itg.MaintenanceRun</c> (U4, U11) і
/// <c>calc.CalculationRun</c> (P3) плюс
/// ретенція завершених записів прогресу (аудит P2) і технічних журналів (PSS-13).
/// </summary>
/// <remarks>
/// ⛔ Раніше прибирання було ОДНЕ — на старті, і лише для
/// <c>itg.JobProgress</c> зі старим биттям. Перезапуск, коротший за
/// <see cref="IJobProgressStore.StaleAfter"/> (оновлення MSI, рестарт служби),
/// лишав покинуті задачі «виконуваними» до наступного ДОВГОГО перезапуску, а
/// журнали прогонів збору й обслуговування не прибирав ніхто взагалі.
/// Тепер той самий прохід іде і на старті, і періодично
/// (<c>RecurringScheduleService</c>).
/// <para>
/// ⚠ Безпечний для кількох інстансів одночасно: кожен запис умовний (рядок
/// досі активний і досі застарілий), тож два проходи поспіль закривають рядок
/// рівно один раз.
/// </para>
/// </remarks>
/// <param name="db">Context.</param>
/// <param name="progress">Progress of jobs.</param>
/// <param name="logger">Log; <c>null</c> - none.</param>
/// <param name="lost">Keeps the recalculations of the closed jobs; <c>null</c> (tests) - they are lost.</param>
public sealed class AbandonedWorkSweeper(
    EcrDbContext db, IJobProgressStore progress, ILogger? logger = null, LostRecalculations? lost = null)
{
    /// <summary>Catalogue key of the reason for jobs abandoned in the middle of work.</summary>
    public const string AbandonedJobKey = "jobs.abandoned";

    /// <summary>
    /// Reason for jobs abandoned in the middle of work (periodic sweep): an envelope of <see cref="AbandonedJobKey"/>,
    /// <c>itg.JobProgress.Error</c> is read in the language of the reader.
    /// </summary>
    public static readonly string AbandonedJobReason =
        JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(AbandonedJobKey));

    /// <summary>Ключ каталогу причини покинутого прогону збору (аудит U12).</summary>
    public const string AbandonedCollectionRunKey = "jobs.collectionAbandoned";

    /// <summary>
    /// Причина для прогону збору, який ніхто не закрив, — конверт
    /// (<see cref="JobProgressMessageEnvelope"/>, <c>Q-326</c>), а не речення (U12):
    /// <c>itg.CollectionRun.ErrorMessage</c> читають мовою читача.
    /// </summary>
    public static readonly string AbandonedCollectionRunReason =
        JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(AbandonedCollectionRunKey));

    /// <summary>Причина для прогонів обслуговування, які ніхто не закрив.</summary>
    /// <remarks>
    /// ⚠ Лишається текстом: <c>DetailsJson</c> прогону обслуговування йде в лист
    /// зведення сирим (гілка обслуговування <c>NotificationJob</c> не резолвить
    /// конвертів), тож конверт тут дав би JSON у листі.
    /// </remarks>
    public const string AbandonedRunReason =
        "The run was not closed: the job was cancelled or the process stopped before the run recorded its result.";

    /// <summary>
    /// Вік, після якого прогін збору вважається покинутим НЕЗАЛЕЖНО від того,
    /// чи йде зараз якийсь інший збір.
    /// </summary>
    /// <remarks>
    /// ⚠ Подвоєна стеля прогону (<c>CollectionRunner.DefaultMaxRunDuration</c>,
    /// 15 хв, Q-250): живий прогін свій watchdog закриває сам, тож старший за
    /// дві стелі — гарантовано без господаря. Константою, а не посиланням: цей
    /// шар адаптера PI не бачить.
    /// </remarks>
    public static readonly TimeSpan CollectionRunAbandonedAfter = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Вік, після якого прогін обслуговування НЕВІДОМОЇ задачі вважається покинутим.
    /// </summary>
    /// <remarks>
    /// ⚠ Лише для коду, якому не знайдено типу задачі (див.
    /// <see cref="KindOf"/>): для решти живість видно з биття її задачі, і
    /// такої межі не треба. Доба — з запасом більша за будь-який нічний прохід.
    /// </remarks>
    public static readonly TimeSpan MaintenanceRunAbandonedAfter = TimeSpan.FromHours(24);

    /// <summary>Ключ каталогу причини покинутого прогону розрахунку (P3, ФВ-9.8).</summary>
    public const string AbandonedCalculationRunKey = "jobs.calculationRunAbandoned";

    /// <summary>
    /// Причина для прогону розрахунку, який ніхто не закрив, — конверт
    /// (<see cref="JobProgressMessageEnvelope"/>), як і для прогону збору.
    /// </summary>
    public static readonly string AbandonedCalculationRunReason =
        JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(AbandonedCalculationRunKey));

    /// <summary>
    /// Вік, після якого прогін розрахунку вважається покинутим НЕЗАЛЕЖНО від того,
    /// чи йде зараз якийсь інший перерахунок.
    /// </summary>
    /// <remarks>
    /// ⚠ Судження: у перерахунку немає власного watchdog (на відміну від збору,
    /// де стеля — 15 хв), а ціль річного перерахунку — до 20 хв (J-1, ПРД-13).
    /// Дві години — шість цілей: живий прогін так довго не йде, а покинутий при
    /// живих сусідах (перерахунок ставиться на КОЖНУ правку, тож «хтось живий»
    /// — звичайний стан) закривається того ж робочого дня. Без живих
    /// перерахунків межа — <see cref="IJobProgressStore.StaleAfter"/>, як у збору.
    /// </remarks>
    public static readonly TimeSpan CalculationRunAbandonedAfter = TimeSpan.FromHours(2);

    /// <summary>Імена типів задачі, що пишуть <c>calc.CalculationRun</c>: маркер і клас.</summary>
    /// <remarks>
    /// ⚠ Точне ім'я типу після «.», а не суфікс «RecalculationJob»: той зачепив би й
    /// <c>IFormulaRecalculationJob</c>, яка прогонів розрахунку не пише.
    /// </remarks>
    private static readonly string[] CalculationJobNames =
        ["." + nameof(IRecalculationJob), "." + nameof(RecalculationJob)];

    /// <summary>Скільки рядків видаляти одним запитом ретенції (прогрес задач і технічні журнали).</summary>
    /// <remarks>
    /// ✎ рев'ю L4 (PSS-13): 4 000, а не 5 000 — нижче порогу ескалації блокувань (≈5 000 на один оператор), щоб
    /// видалення не брало блокування таблиці, яку опитують екрани й диспетчер.
    /// </remarks>
    public const int PurgeBatch = 4_000;

    /// <summary>Стеля часу одного проходу ретенції (J1-05).</summary>
    /// <remarks>
    /// ⛔ Один пакет на прохід (раз на годину) — це не більше 120 тис. рядків на добу, а кожен
    /// PATCH ставить нову задачу формул: під навантаженням вставок більше, ніж видалень, і
    /// <c>itg.JobProgress</c> росла б без меж. Пакети йдуть один за одним, доки є кандидати,
    /// але не довше за цю межу — щоб прохід не тримав таблицю, яку опитують екрани.
    /// </remarks>
    public static readonly TimeSpan PurgeTimeBudget = TimeSpan.FromSeconds(20);

    /// <summary>Стеля кандидатів кожного журналу за прохід.</summary>
    private const int MaxRunsPerSweep = 500;

    /// <summary>Суфікс типу задачі збору: і маркер <c>ICollectionJob</c>, і клас <c>CollectionJob</c>.</summary>
    private const string CollectionJobSuffix = "CollectionJob";

    private static readonly JsonSerializerOptions DetailsOptions = new(JsonSerializerDefaults.Web)
    {
        // Той самий вибір, що в `MaintenanceRunFailure`: текст іде в лист зведення.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Код прогону обслуговування → ім'я класу задачі, яка його пише.
    /// </summary>
    /// <remarks>
    /// ⚠ З відбиття, а не рукописним переліком: нова задача з
    /// <c>MaintenanceRun</c> інакше мовчки випала б із прибирання. Код —
    /// статична властивість <c>Code</c> класу задачі (так їх оголошено всі).
    /// </remarks>
    private static readonly Lazy<Dictionary<string, string>> KindByCode = new(BuildKindMap);

    /// <summary>Один прохід.</summary>
    /// <param name="jobReason">Причина для завислих задач (старт і періодичний прохід пишуть різне).</param>
    /// <param name="utcNow">Поточний момент у UTC.</param>
    /// <param name="purge">Чи виконувати ретенцію завершених записів прогресу.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="startingInstance">
    /// Лише на СТАРТІ: процес, що стартує (<c>JobProgressStore.CurrentHostName</c> — повне ім'я,
    /// <c>JobProgressStore.CurrentRole</c>, <c>JobProgressStore.CurrentInstanceId</c>).
    /// Тоді активні рядки попередніх процесів цієї машини Й ЦІЄЇ РОЛІ
    /// закриваються НЕЗАЛЕЖНО від биття.
    /// <c>null</c> — періодичний прохід: лише за віком биття.
    /// </param>
    public async Task<SweepOutcome> SweepAsync(
        string jobReason, DateTime utcNow, bool purge, CancellationToken ct,
        (string MachineName, string Role, string InstanceId)? startingInstance = null)
    {
        // ⛔ Before their rows are closed: a lost recalculation must hold its months without a gap.
        if (lost is not null)
        {
            if (startingInstance is { } self)
            {
                await lost.StoreAsync(
                        JobProgressStore.OfPreviousProcesses(db, self.MachineName, self.Role, self.InstanceId), ending: false, ct)
                    .ConfigureAwait(false);
            }

            await lost.StoreAsync(JobProgressStore.Stale(db, utcNow), ending: false, ct).ConfigureAwait(false);
        }

        // ⚠ Задачі — ПЕРШИМИ: живість прогонів нижче визначається саме за
        // активними задачами, і покинута задача, ще не закрита, тримала б
        // «живим» і свій покинутий прогін.
        // ⚠ Друга служба ТІЄЇ Ж РОЛІ (чи перекритий рецикл) на ту саму базу з цієї ж
        // машини закриє тут задачі ЖИВОГО першого процесу — див. operations-runbook.md,
        // п. 1.1. Api й воркер на одному хості — різні ролі, один одного не закривають (P3).
        var previous = startingInstance is { } me
            ? await progress
                .FailPreviousInstanceAsync(me.MachineName, me.Role, me.InstanceId, jobReason, utcNow, ct)
                .ConfigureAwait(false)
            : 0;

        var jobs = previous + await progress.FailStaleAsync(jobReason, utcNow, ct).ConfigureAwait(false);

        var live = await LiveJobCodesAsync(utcNow, ct).ConfigureAwait(false);
        var collection = await CloseCollectionRunsAsync(utcNow, live, ct).ConfigureAwait(false);
        var maintenance = await CloseMaintenanceRunsAsync(utcNow, live, ct).ConfigureAwait(false);
        var calculation = await CloseCalculationRunsAsync(utcNow, live, ct).ConfigureAwait(false);

        var purged = purge
            ? await PurgeAsync(
                utcNow - IJobProgressStore.RetainFinishedFor, utcNow - IJobProgressStore.RetainRoutineSucceededFor, ct)
                .ConfigureAwait(false)
            : 0;

        var logs = purge
            ? await PurgeTechnicalLogsAsync(utcNow, ct).ConfigureAwait(false)
            : 0;

        return new SweepOutcome(jobs, collection, maintenance, purged, calculation, logs);
    }

    /// <summary>Код прогонів архівації аудиту (<c>arc.usp_ArchiveAuditBefore</c>): слід переносу аудиту — не видаляється ніколи.</summary>
    public const string AuditArchiveJobCode = "audit-archive";

    /// <summary>
    /// PSS-13: ретенція технічних журналів — <c>itg.NotificationOutbox</c> (лише завершені: <c>Sent</c>/<c>Failed</c>),
    /// <c>itg.NotificationDelivery</c>, <c>itg.MaintenanceRun</c> (лише закриті і не останні свого коду й стану).
    /// </summary>
    /// <param name="utcNow">Поточний момент у UTC.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки рядків видалено.</returns>
    /// <remarks>
    /// ⚠ Строк — налаштування <see cref="RetentionSettings.TechnicalLogDaysKey"/> (типово 400 днів, рішення людини
    /// 20.11 №7), читається на кожному проході: зміна діє з наступного проходу, без перевидання.
    /// <para>
    /// ⛔ Що НЕ видаляється і чому:
    /// <list type="bullet">
    /// <item><c>itg.CollectionRun</c> / <c>itg.CollectionCoverage</c> — не журнал, а походження даних: покриття
    /// читає пошук прогалин збору (<c>ReadCoverageIslandsAsync</c> — без нього старі інтервали вважались би
    /// незібраними і збиралися б знову) і «Звідки це значення» (D-463); на прогін посилаються
    /// <c>ext.RawDataPoint.CollectionRunId</c> і FK покриття;</item>
    /// <item><c>Pending</c>/<c>Sending</c> у черзі сповіщень — ще не доставлені;</item>
    /// <item>останній рядок кожної пари (код задачі, стан) у <c>itg.MaintenanceRun</c> — його читають «останній
    /// прогін» (<c>NightlyCatchUp</c>, <c>FlertSyncStatusReader</c>, <c>PeriodStateJob</c>, зведення); вік прогону —
    /// за <c>FinishedAt</c> (щойно закритий цим же проходом покинутий прогін не зникає), відкриті не чіпаються;</item>
    /// <item>рядки <see cref="AuditArchiveJobCode"/> — ніколи (✎ рев'ю L8): це слід переносу аудиту (що, коли, хто
    /// переніс у <c>arc.Audit*</c>), а архівний аудит теж не видаляється;</item>
    /// <item><c>aud.*</c>/<c>arc.Audit*</c> — не чіпаються взагалі (тригери незмінності; архівація — SWITCH);</item>
    /// <item><c>itg.JobRunHistory</c> — завершені запуски задач (статистика продуктивності) за <c>FinishedAt</c>;</item>
    /// <item><c>sec.LoginAttempt</c> — ретенція в лані PSS-24 (той самий ключ, <see cref="RetentionSettings"/>).</item>
    /// </list>
    /// </para>
    /// Пакетами по <see cref="PurgeBatch"/>, доки є кандидати, у спільній межі <see cref="PurgeTimeBudget"/>.
    /// </remarks>
    private async Task<int> PurgeTechnicalLogsAsync(DateTime utcNow, CancellationToken ct)
    {
        var policy = await RetentionSettings.ReadAsync(db, ct, logger).ConfigureAwait(false);
        var cutoff = utcNow.AddDays(-policy.TechnicalLogDays);
        var batch = PurgeBatch;
        var auditCode = AuditArchiveJobCode;

        Func<Task<int>>[] steps =
        [
            () => db.Database.ExecuteSqlAsync(
                $"""
                DELETE TOP ({batch}) FROM itg.NotificationOutbox
                WHERE State IN (N'Sent', N'Failed') AND CreatedAt < {cutoff};
                """,
                ct),
            () => db.Database.ExecuteSqlAsync(
                $"""
                -- L3 (рев'ю): межа за Id — перший рядок, молодший за строк; без неї прохід щогодини сканував би
                -- всю таблицю (індексу за At немає). Рядки пишуться в порядку часу, тож старші — нижче за межу.
                DECLARE @upper bigint = (SELECT TOP (1) Id FROM itg.NotificationDelivery WHERE At >= {cutoff} ORDER BY Id);
                WITH c AS (SELECT TOP ({batch}) Id FROM itg.NotificationDelivery
                           WHERE (@upper IS NULL OR Id < @upper) AND At < {cutoff} ORDER BY Id)
                DELETE d FROM itg.NotificationDelivery AS d JOIN c ON c.Id = d.Id;
                """,
                ct),
            () => db.Database.ExecuteSqlAsync(
                $"""
                WITH c AS (
                    SELECT TOP ({batch}) r.Id FROM itg.MaintenanceRun AS r
                    WHERE r.FinishedAt < {cutoff} AND r.JobCode <> {auditCode}
                      AND EXISTS (SELECT 1 FROM itg.MaintenanceRun AS n
                                  WHERE n.JobCode = r.JobCode AND n.Status = r.Status AND n.Id > r.Id)
                    ORDER BY r.Id)
                DELETE m FROM itg.MaintenanceRun AS m JOIN c ON c.Id = m.Id;
                """,
                ct),
            // ✎ Статистика продуктивності: історія завершених запусків — той самий строк. Кластерний індекс веде
            // за `FinishedAt`, тож це зріз початку таблиці, а не перегляд.
            () => db.Database.ExecuteSqlAsync(
                $"""
                DELETE TOP ({batch}) FROM itg.JobRunHistory WHERE FinishedAt < {cutoff};
                """,
                ct),
        ];

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var purged = 0;
        foreach (var step in steps)
        {
            int deleted;
            do
            {
                deleted = await step().ConfigureAwait(false);
                purged += deleted;
            }
            while (deleted >= PurgeBatch && System.Diagnostics.Stopwatch.GetElapsedTime(started) < PurgeTimeBudget);
        }

        return purged;
    }

    /// <summary>
    /// Ретенція пакетами, доки є кандидати, у межах <see cref="PurgeTimeBudget"/> (J1-05).
    /// </summary>
    /// <param name="olderThan">Межа віку завершених рядків.</param>
    /// <param name="routineOlderThan">Межа віку успішної рутини (PERF-15).</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки рядків видалено.</returns>
    private async Task<int> PurgeAsync(DateTime olderThan, DateTime routineOlderThan, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var purged = 0;
        int batch;

        do
        {
            batch = await progress.PurgeFinishedAsync(olderThan, PurgeBatch, ct).ConfigureAwait(false);
            purged += batch;
        }
        while (batch >= PurgeBatch && System.Diagnostics.Stopwatch.GetElapsedTime(started) < PurgeTimeBudget);

        // ✎ PERF-15: успішна рутина (перерахунок формул) — за добу, а не за 30 діб; див. `PurgeRoutineSucceededAsync`.
        do
        {
            batch = await progress
                .PurgeRoutineSucceededAsync(routineOlderThan, PurgeBatch, ct).ConfigureAwait(false);
            purged += batch;
        }
        while (batch >= PurgeBatch && System.Diagnostics.Stopwatch.GetElapsedTime(started) < PurgeTimeBudget);

        return purged;
    }

    /// <summary>Коди задач, які зараз ЖИВІ (активні, зі свіжим биттям).</summary>
    private async Task<IReadOnlyList<string>> LiveJobCodesAsync(DateTime utcNow, CancellationToken ct)
    {
        var threshold = utcNow - IJobProgressStore.StaleAfter;

        return await db.JobProgresses
            .AsNoTracking()
            .Where(p => (p.State == "Running" || p.State == "Queued") && p.HeartbeatAt >= threshold)
            .Select(p => p.JobCode)
            .Distinct()
            .OrderBy(code => code)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>Закриває прогони збору без господаря.</summary>
    /// <remarks>
    /// ⚠ Прогін не знає свого <c>jobId</c> (колонки немає — міграція), тож
    /// господаря видно лише непрямо: якщо зараз не живе ЖОДНА задача збору,
    /// будь-який «Running» старший за <see cref="IJobProgressStore.StaleAfter"/> —
    /// сирота; якщо якась живе — сиротою вважається лише старший за
    /// <see cref="CollectionRunAbandonedAfter"/>.
    /// <para>
    /// ⚠ Доповнює, а не дублює закриття в <c>CollectionRunner</c> (d03d5828):
    /// той закриває прогін на винятку й на скасуванні, але якщо саме в цю мить
    /// недоступна база, закрити нікому — це підбирає прохід тут.
    /// </para>
    /// </remarks>
    private async Task<int> CloseCollectionRunsAsync(
        DateTime utcNow, IReadOnlyList<string> live, CancellationToken ct)
    {
        var staleBefore = utcNow - IJobProgressStore.StaleAfter;
        var hardBefore = utcNow - CollectionRunAbandonedAfter;
        var anyCollectionAlive = live.Any(c => c.EndsWith(CollectionJobSuffix, StringComparison.Ordinal));
        var startedBefore = anyCollectionAlive ? hardBefore : staleBefore;

        var candidates = await db.CollectionRuns
            .AsNoTracking()
            .Where(r => r.Status == "Running" && r.StartedAt < startedBefore)
            .OrderBy(r => r.StartedAt)
            .Select(r => r.Id)
            .Take(MaxRunsPerSweep)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (candidates.Count == 0)
        {
            return 0;
        }

        // ⛔ Умова «досі Running» повторюється в записі: прогін міг закритися
        // сам між вибіркою і цим рядком, і його справжній результат важливіший.
        return await db.CollectionRuns
            .Where(r => candidates.Contains(r.Id) && r.Status == "Running")
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(r => r.Status, CollectionFailure.FailedStatus)
                    .SetProperty(r => r.FinishedAt, utcNow)
                    .SetProperty(r => r.ErrorMessage, AbandonedCollectionRunReason),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Закриває прогони розрахунку (<c>calc.CalculationRun</c>) без господаря.</summary>
    /// <remarks>
    /// ⚠ Той самий непрямий критерій, що для збору: прогін не знає свого
    /// <c>jobId</c>, тож без ЖОДНОЇ живої задачі перерахунку сирота — будь-який
    /// <c>Running</c>, старший за <see cref="IJobProgressStore.StaleAfter"/>; якщо
    /// якась жива — лише старший за <see cref="CalculationRunAbandonedAfter"/>.
    /// <para>
    /// ⛔ Лише <c>Running</c>: <c>Current</c>/<c>Superseded</c>/<c>Failed</c> —
    /// завершені прогони, і перемикання актуальності тут не зачіпається ніяк.
    /// </para>
    /// </remarks>
    private async Task<int> CloseCalculationRunsAsync(
        DateTime utcNow, IReadOnlyList<string> live, CancellationToken ct)
    {
        var anyCalculationAlive = live.Any(
            c => CalculationJobNames.Any(name => c.EndsWith(name, StringComparison.Ordinal)));
        var startedBefore = utcNow - (anyCalculationAlive ? CalculationRunAbandonedAfter : IJobProgressStore.StaleAfter);

        var candidates = await db.CalculationRuns
            .AsNoTracking()
            .Where(r => r.Status == "Running" && r.StartedAt < startedBefore)
            .OrderBy(r => r.StartedAt)
            .Select(r => r.Id)
            .Take(MaxRunsPerSweep)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (candidates.Count == 0)
        {
            return 0;
        }

        // ⛔ «Досі Running» — і в записі: прогін міг завершитися сам між вибіркою
        // і цим рядком, і його справжній результат важливіший.
        return await db.CalculationRuns
            .Where(r => candidates.Contains(r.Id) && r.Status == "Running")
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(r => r.Status, "Failed")
                    .SetProperty(r => r.FinishedAt, utcNow)
                    .SetProperty(r => r.ErrorMessage, AbandonedCalculationRunReason),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Закриває прогони обслуговування без господаря.</summary>
    private async Task<int> CloseMaintenanceRunsAsync(
        DateTime utcNow, IReadOnlyList<string> live, CancellationToken ct)
    {
        var staleBefore = utcNow - IJobProgressStore.StaleAfter;

        var candidates = await db.MaintenanceRuns
            .AsNoTracking()
            .Where(r => r.Status == "Running" && r.StartedAt < staleBefore)
            .OrderBy(r => r.StartedAt)
            .Select(r => new { r.Id, r.JobCode, r.StartedAt })
            .Take(MaxRunsPerSweep)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var orphans = candidates
            .Where(r => KindOf(r.JobCode) is { } kind
                ? !live.Any(c => c.EndsWith(kind, StringComparison.Ordinal))
                : r.StartedAt < utcNow - MaintenanceRunAbandonedAfter)
            .Select(r => r.Id)
            .ToList();

        if (orphans.Count == 0)
        {
            return 0;
        }

        var details = JsonSerializer.Serialize(new { error = AbandonedRunReason }, DetailsOptions);

        return await db.MaintenanceRuns
            .Where(r => orphans.Contains(r.Id) && r.Status == "Running")
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(r => r.Status, MaintenanceRunFailure.FailedStatus)
                    .SetProperty(r => r.FinishedAt, utcNow)
                    .SetProperty(r => r.DetailsJson, details),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Ім'я класу задачі, що пише прогони з кодом <paramref name="code"/>; <c>null</c> — невідомий.</summary>
    /// <param name="code">Код прогону обслуговування.</param>
    public static string? KindOf(string code)
        => KindByCode.Value.TryGetValue(code, out var kind) ? kind : null;

    private static Dictionary<string, string> BuildKindMap()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var type in typeof(AbandonedWorkSweeper).Assembly.GetTypes())
        {
            if (type.IsAbstract || !typeof(IBackgroundJob).IsAssignableFrom(type))
            {
                continue;
            }

            if (type.GetProperty("Code", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) is string code)
            {
                map[code] = type.Name;
            }
        }

        return map;
    }
}

/// <summary>Підсумок одного проходу прибирання.</summary>
/// <param name="Jobs">Задач позначено <c>Failed</c>.</param>
/// <param name="CollectionRuns">Прогонів збору закрито.</param>
/// <param name="MaintenanceRuns">Прогонів обслуговування закрито.</param>
/// <param name="Purged">Завершених записів прогресу видалено.</param>
/// <param name="CalculationRuns">Прогонів розрахунку закрито (P3).</param>
/// <param name="LogsPurged">Рядків технічних журналів видалено за строком зберігання (PSS-13).</param>
public sealed record SweepOutcome(
    int Jobs, int CollectionRuns, int MaintenanceRuns, int Purged, int CalculationRuns = 0, int LogsPurged = 0)
{
    /// <summary>Чи зробив прохід хоч щось.</summary>
    public bool Any => Jobs + CollectionRuns + MaintenanceRuns + Purged + CalculationRuns + LogsPurged > 0;
}
