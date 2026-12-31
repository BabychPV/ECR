// src/Ecr.Infrastructure/Jobs/DbJobQueue.cs
using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Черга фонових задач у <c>itg.JobProgress</c> (<c>MI-02</c>, <c>D14-01</c>, <c>D-208</c>).
/// </summary>
/// <remarks>
/// ⚠ Кожен запит — сирий SQL на з'єднанні <see cref="EcrDbContext"/> і в його
/// ПОТОЧНІЙ транзакції: постановка, відкочена разом із бізнес-зміною, не лишає
/// рядка. Моменти черги (<c>AvailableAt</c>, <c>LeaseUntil</c>) — лише
/// <c>SYSUTCDATETIME()</c>; <see cref="IClock"/> — для колонок показу.
///
/// ⚠ Перед кожним запитом — <c>SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON</c>
/// (правка В «Аудиту»): без них запис у таблицю з фільтрованими індексами
/// відкидається помилкою 1934, а сесію могли лишити з OFF (див. <see cref="RunAsync{T}"/>).
///
/// ⛔ Лейн у SQL — лише параметр <c>@lane</c> зі значенням з <c>JobLanes.All</c>,
/// жодної конкатенації вводу; тип <c>varchar(32)</c> явно — <c>nvarchar</c>
/// дав би CONVERT_IMPLICIT на ключі <c>IX_JobProgress_Claim</c>.
///
/// ⚠ Claim іде по ОДНОМУ лейну за запит, а не <c>Lane IN (…)</c>: з рівністю
/// порядок індексу (Lane, State, AvailableAt, EnqueueSeq, JobId) збігається з ORDER BY, і
/// TOP(1) зупиняється на першому рядку. <c>IN</c> дав би сортування всіх
/// кандидатів — і UPDLOCK на кожному з них до кінця транзакції захоплювача,
/// тобто сусідній хост із READPAST не бачив би жодного.
///
/// ✎ PSS-02/04/06 (аудит 20.11, <c>D-561</c>): у лейнах, де задачі беруть лок документа перерахунку
/// (<see cref="JobLanes.Recalc"/>, <see cref="JobLanes.Interactive"/>), claim не бере задачу документа, який уже
/// рахує <c>Running</c> цих лейнів (<see cref="DocumentExclusion"/>); у <see cref="JobLanes.Recalc"/> — не більше
/// <see cref="QuartzJobTypeLimiter.RecalcFanOutMaxConcurrency"/> дітей розкладу проєкту одночасно
/// (<see cref="FanOutCapPrologue"/>); задачі, чию роботу виконує інша задача того самого документа, «паркуються»
/// (<see cref="ParkCoveredAsync"/>) і закриваються разом із нею.
/// </remarks>
/// <param name="db">Контекст scope — з'єднання й транзакція черги.</param>
/// <param name="clock">Годинник колонок показу.</param>
/// <param name="limits">
/// Межі задач за типом; з неї — <c>Jobs:Recalculation:FanOutMaxConcurrency</c> (PSS-02). <c>null</c> (ручна збірка в
/// тестах) — без межі дітей розкладу.
/// </param>
public sealed class DbJobQueue(EcrDbContext db, IClock clock, QuartzJobTypeLimiter? limits = null) : IJobQueue
{
    /// <summary>B125: контекст, у транзакції якого йде постановка, — щоб сигнал воркеру пішов після її коміту.</summary>
    internal EcrDbContext Context => db;

    private const string SessionOptions = "SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON;\n";

    // Спільна частина UPDATE захоплення: новий токен, власник, оренда за годинником СУБД.
    private const string ClaimSet = """
            ClaimToken = @token, InstanceId = @owner,
            LeaseUntil = DATEADD(millisecond, @leaseMs, SYSUTCDATETIME()),
            HeartbeatAt = @shown, UpdatedAt = @shown
        """;

    private const string ClaimOutput = """
        OUTPUT inserted.JobId, inserted.JobCode, inserted.Lane, inserted.Payload, inserted.TargetKey,
               ISNULL(inserted.Attempt, 0), ISNULL(inserted.ReclaimCount, 0), inserted.LeaseUntil,
               inserted.CreatedByUserId, inserted.CorrelationId, inserted.DocumentId,
               CASE WHEN (CASE WHEN ISJSON(inserted.Payload) = 1 THEN JSON_VALUE(inserted.Payload, '$.chainAfter') END) IS NOT NULL
                    THEN NULL ELSE DATEDIFF_BIG(millisecond, inserted.AvailableAt, SYSUTCDATETIME()) END
        """;

    /// <summary>
    /// Переклейм простроченої <c>Running</c>: Attempt не чіпає, ReclaimCount + 1 (правка Б). ✎ integ-calc-trigger-batch (AC-5):
    /// ОДИН запит на всі лейни claim (<c>@lane0</c>…), а не запит на лейн: порядок — лейн у порядку викликача
    /// (<c>JobWorker.Rotate</c>, J1-04), далі FIFO лейна — той самий вибір, що давав прохід по лейнах (перший лейн із
    /// простроченою задачею, у ньому — найраніша). Задачі під чужим локом пропускає READPAST, як і доти.
    /// </summary>
    /// <param name="laneCount">Скільки лейнів у claim (1…<see cref="JobLanes.All"/>).</param>
    /// <param name="exceptFanOut">Без дітей розкладу (<see cref="ClaimExceptFanOutAsync"/>).</param>
    /// <returns>Текст запиту з параметрами <c>@lane0</c>…<c>@lane{n-1}</c>.</returns>
    /// <remarks>
    /// Різних текстів (і планів у кеші) — не більше <c>2 × JobLanes.All.Count</c>: текст залежить лише від кількості
    /// лейнів і <paramref name="exceptFanOut"/>, а самі лейни й їхній порядок — параметри; множина обмежена складом
    /// лейнів worker'а, не навантаженням.
    /// </remarks>
    internal static string ReclaimSqlFor(int laneCount, bool exceptFanOut)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(laneCount, 1);
        var lanes = string.Join(", ", Enumerable.Range(0, laneCount).Select(i => $"@lane{i}"));
        var rank = laneCount == 1
            ? string.Empty
            : "CASE q.Lane " + string.Concat(Enumerable.Range(0, laneCount - 1).Select(i => $"WHEN @lane{i} THEN {i} "))
              + $"ELSE {laneCount - 1} END, ";
        return """
            /* ecr:jobqueue-reclaim */
            WITH candidate AS (
                SELECT TOP (1) q.*
                FROM itg.JobProgress AS q WITH (ROWLOCK, READPAST, UPDLOCK)
            """ + "\n" + $"    WHERE q.Lane IN ({lanes}) AND q.Lane IS NOT NULL" + "\n" + """
                  AND q.[State] = 'Running' AND q.LeaseUntil < CAST(SYSUTCDATETIME() AS datetime2(3))
                  AND q.CancelRequestedAt IS NULL
                  AND ISNULL(q.ReclaimCount, 0) < @maxReclaims
            """ + "\n" + (exceptFanOut ? "      AND q.FanOutParentJobId IS NULL\n" : string.Empty)
            + $"    ORDER BY {rank}q.AvailableAt, q.EnqueueSeq, q.JobId)" + "\n" + """
            UPDATE candidate SET
            """ + "\n" + ClaimSet + "\n" + """
                , ReclaimCount = ISNULL(ReclaimCount, 0) + 1
            """ + "\n" + ClaimOutput + ";";
    }

    /// <summary>
    /// Захоплення <c>Queued</c>: один UPDATE по CTE TOP(1). NOT EXISTS — БЕЗ
    /// READPAST (правка А): <c>Running</c> під чужим локом читається останньою
    /// закоміченою версією (RCSI), а не пропускається.
    /// </summary>
    /// <remarks>
    /// ⛔ «Зараз» — <c>CAST(SYSUTCDATETIME() AS datetime2(3))</c>, не голий
    /// <c>SYSUTCDATETIME()</c>: <c>AvailableAt</c> пишеться як <c>datetime2(3)</c>, а
    /// перетворення ОКРУГЛЮЄ (до 0,5 мс угору). Без CAST задача, поставлена в ту
    /// саму мілісекунду, що й claim, лежала «в майбутньому» і claim повертав null.
    /// Те саме для <c>LeaseUntil</c> у переклеймі й <see cref="ExpireAsync"/>.
    /// </remarks>
    internal const string ClaimQueuedSql = """
        /* ecr:jobqueue-claim */
        WITH candidate AS (
            SELECT TOP (1) q.*
            FROM itg.JobProgress AS q WITH (ROWLOCK, READPAST, UPDLOCK)
            WHERE q.Lane = @lane AND q.Lane IS NOT NULL
              AND q.[State] = 'Queued' AND q.AvailableAt <= CAST(SYSUTCDATETIME() AS datetime2(3))
              AND NOT EXISTS (
                  SELECT 1 FROM itg.JobProgress AS r
                  WHERE r.TargetKey = q.TargetKey AND r.TargetKey IS NOT NULL AND r.[State] = 'Running')
            ORDER BY q.AvailableAt, q.EnqueueSeq, q.JobId)
        UPDATE candidate SET
            [State] = 'Running', Attempt = ISNULL(Attempt, 0) + 1, ReclaimCount = ISNULL(ReclaimCount, 0),
            CancelRequestedAt = NULL, [Message] = NULL, Error = NULL, ErrorCode = NULL,
            StartedAt = CASE WHEN (CASE WHEN ISJSON(Payload) = 1 THEN JSON_VALUE(Payload, '$.chainAfter') END) IS NOT NULL
                             THEN ISNULL(StartedAt, @shown) ELSE @shown END,
            [Percent] = CASE WHEN (CASE WHEN ISJSON(Payload) = 1 THEN JSON_VALUE(Payload, '$.chainAfter') END) IS NOT NULL
                             THEN [Percent] ELSE 0 END,
        """ + "\n" + ClaimSet + "\n" + ClaimOutput + ";";

    /// <summary>
    /// Захоплення <c>Queued</c> лише задач коду <c>@priorityCode</c> — той самий
    /// <see cref="ClaimQueuedSql"/> з одним додатковим фільтром (AN-123, L1-04).
    /// </summary>
    /// <remarks>
    /// ⚠ Окремий прохід перед звичайним, а не <c>ORDER BY CASE</c> у спільному claim: той
    /// зламав би впорядкований пошук <c>IX_JobProgress_Claim</c> для ВСІХ лейнів (сортування
    /// всіх <c>Queued</c> лейна на кожен claim), а так зайвий запит — лише в лейні з
    /// пріоритетом (<see cref="JobLaneMap.PriorityJobCodeOf"/>), де черга коротка.
    /// </remarks>
    internal static readonly string ClaimPriorityQueuedSql = ClaimQueuedSql.Replace(
        "AND q.[State] = 'Queued'", "AND q.JobCode = @priorityCode AND q.[State] = 'Queued'", StringComparison.Ordinal);

    /// <summary>
    /// ✎ PSS-02 (<c>D-561</c>, огляд H2): умова проходу «спершу ручні» в лейні перерахунку — задача, яку поставила
    /// людина (<c>CreatedByUserId</c>), не дитина розкладу й не прохід читача (той несе автора свого прогону, але це
    /// каскад). Ручна задача не стоїть у FIFO за дітьми річного розкладу і за кроками ланцюжків.
    /// </summary>
    internal const string ManualFilter = """
              AND q.CreatedByUserId IS NOT NULL AND q.FanOutParentJobId IS NULL
              AND ISNULL(CASE WHEN ISJSON(q.Payload) = 1 THEN JSON_VALUE(q.Payload, '$.foreignOwnerPass') END, N'false') <> N'true'
        """;

    /// <summary>
    /// ✎ CALC-ENGINE-PERF 18.12 (крок 4, лише з <see cref="QuartzJobTypeLimiter.InteractiveReservedKey"/> ≥ 1): прохід
    /// автоперерахунку після правки людини — системна задача (без автора) з ціллю <c>…-auto</c> / <c>…-auto-s{аркуш}</c>
    /// (<see cref="QuartzJobTypeLimiter.IsAfterEditTarget"/>).
    /// </summary>
    internal const string AfterEditFilter = """
              AND q.CreatedByUserId IS NULL AND q.FanOutParentJobId IS NULL
              AND (q.TargetKey LIKE N'%-auto' OR q.TargetKey LIKE N'%-auto-s%')
        """;

    /// <summary>
    /// integ-recalc-queue: the waiter <c>f</c> is somebody's work (<see cref="QueueYieldRule.PersonAfter"/>): a job a person queued
    /// (<see cref="ManualFilter"/>), a recalculation after an edit (<see cref="AfterEditFilter"/>) or a source cascade that a
    /// person's edit caused (<c>$.personEdit</c>).
    /// </summary>
    /// <remarks>
    /// Review N1: this says only for whom a chain stops, never who is claimed next. Except for presses the claim knows one line,
    /// oldest first, and a chain that stopped goes to its end - so nobody waits longer than one month of each older job.
    /// </remarks>
    private const string PersonWaiter = """
        ((f.CreatedByUserId IS NOT NULL
          AND ISNULL(CASE WHEN ISJSON(f.Payload) = 1 THEN JSON_VALUE(f.Payload, '$.foreignOwnerPass') END, N'false') <> N'true')
         OR (f.CreatedByUserId IS NULL
             AND (f.TargetKey LIKE N'%-auto' OR f.TargetKey LIKE N'%-auto-s%'
                  OR (f.TargetKey LIKE N'%-dependents'
                      AND CASE WHEN ISJSON(f.Payload) = 1 THEN JSON_VALUE(f.Payload, '$.personEdit') END = N'true'))))
        """;

    /// <summary>Момент «запарковано» в <c>AvailableAt</c>: claim такий рядок не бере ніколи (PSS-06).</summary>
    internal const string ParkedAt = "CAST(N'9999-12-31T00:00:00' AS datetime2(3))";

    /// <summary>
    /// ✎ PSS-04 (<c>D-561</c>): задачу документа, який уже рахує <c>Running</c> лейна з локом документа
    /// (<c>@docLaneA</c>/<c>@docLaneB</c> — <see cref="JobLanes.Recalc"/> і <see cref="JobLanes.Interactive"/>), claim не бере.
    /// </summary>
    /// <remarks>
    /// ⛔ Доти така задача бралася, секунду чекала лок документа (<see cref="RecalculationDocumentLock.BusyWait"/>),
    /// відкладалася на 5 с і бралася знову — і так увесь чужий прогін (10–12 хв на місяць Land): слоти пулу йшли на
    /// claim → відкладення, а стеля відкладень (30 хв) валила задачу <c>Failed</c>. Тепер вона просто чекає в черзі
    /// без спроб, а її відлік стелі не йде. Лок документа лишається запобіжником коректності (гонка двох claim у різних
    /// лейнах, Quartz) — тут лише оптимізація.
    /// <para>
    /// ⚠ <c>DocumentId &lt;= 0</c> — розклад проєкту (документа немає), <c>NULL</c> — задача без документа: не
    /// виключаються. Пошук — фільтрованим <c>IX_JobProgress_Document_Active</c> (міграція <c>PSS04JobQueueDocumentIndex</c>);
    /// підказка, як і в постановці: фільтр, що розійдеться із запитом, дасть 8622, а не тихий скан.
    /// </para>
    /// </remarks>
    internal const string DocumentExclusion = """
              AND (q.DocumentId IS NULL OR q.DocumentId <= 0 OR NOT EXISTS (
                  SELECT 1 FROM itg.JobProgress AS d WITH (INDEX(IX_JobProgress_Document_Active))
                  WHERE d.DocumentId = q.DocumentId AND d.DocumentId IS NOT NULL AND d.[State] = 'Running'
                    AND d.Lane IN (@docLaneA, @docLaneB)))
        """;

    /// <summary>
    /// ✎ PSS-04 (огляд H2): у лейні перерахунку — не брати задачу документа, на який ЧЕКАЄ доступна задача формул
    /// (правка комірки, лейн <see cref="JobLanes.Interactive"/>): її бере воркер Api, а крок ланцюжка, що стоїть у FIFO
    /// попереду (зберігає своє місце), бере документ одразу після неї. Пряма правка не чекає місяця перерахунку.
    /// </summary>
    internal const string EditFirstExclusion = """
              AND (q.DocumentId IS NULL OR q.DocumentId <= 0 OR NOT EXISTS (
                  SELECT 1 FROM itg.JobProgress AS e WITH (INDEX(IX_JobProgress_Document_Active))
                  WHERE e.DocumentId = q.DocumentId AND e.DocumentId IS NOT NULL AND e.[State] = 'Queued'
                    AND e.Lane = @docLaneB AND e.AvailableAt <= CAST(SYSUTCDATETIME() AS datetime2(3))))
        """;

    /// <summary>
    /// ✎ PSS-02 (<c>D-561</c>): скільки дітей розкладу проєкту (<c>FanOutParentJobId IS NOT NULL</c>) уже виконується
    /// в лейні — під applock транзакції, тож два claim не займуть одне й те саме останнє місце.
    /// </summary>
    /// <remarks>
    /// ⛔ Межа «м'яка» лише для НЕ-дітей: ручний перерахунок, автоперерахунок і залежні беруться повз неї (обганяють
    /// дітей річного розкладу — відхід від <c>D-232</c>/<c>D-473</c>, рішення людини 20.11). Лок — лише на час claim
    /// (мілісекунди), не дочекались за 5 с — дітей цим claim не беремо (<c>@fanOutRoom = 0</c>).
    /// </remarks>
    /// <remarks>
    /// ✎ Огляд M4 (рішення координатора за §6 п. 2): обганяють лише ручні й автоперерахунок. Системні залежні
    /// (ціль <c>…-dependents</c>, <c>@cascadeLike</c>) поки діє розклад (є діти, що чекають чи виконуються) — під тією
    /// самою межею й рахуються в ній; без розкладу — як доти.
    /// </remarks>
    internal const string FanOutCapPrologue = """
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        DECLARE @fanOutRoom bit = 0, @capLock int = -1, @scheduleActive bit = 0, @heavyRoom bit = 1;
        EXEC @capLock = sys.sp_getapplock @Resource = N'ecr:jobqueue:recalc-fanout-cap', @LockMode = 'Exclusive',
            @LockOwner = 'Transaction', @LockTimeout = 5000;
        IF EXISTS (SELECT 1 FROM itg.JobProgress AS s
                   WHERE s.Lane = @lane AND s.Lane IS NOT NULL AND s.[State] IN ('Queued', 'Running')
                     AND s.FanOutParentJobId IS NOT NULL)
            SET @scheduleActive = 1;
        IF @capLock >= 0
            AND (SELECT COUNT(*) FROM itg.JobProgress AS c
                 WHERE c.Lane = @lane AND c.Lane IS NOT NULL AND c.[State] = 'Running'
                   AND (c.FanOutParentJobId IS NOT NULL OR (@scheduleActive = 1 AND ISNULL(c.TargetKey, N'') LIKE @cascadeLike))) < @fanOutCap
            SET @fanOutRoom = 1;
        IF @heavyLimit > 0
           AND (@capLock < 0
                OR (SELECT COUNT(*) FROM itg.JobProgress AS hv WITH (INDEX(IX_JobProgress_Claim))
                    WHERE hv.Lane = @lane AND hv.Lane IS NOT NULL AND hv.[State] = 'Running') >= @heavyLimit)
            SET @heavyRoom = 0;
        """;

    /// <summary>
    /// ✎ PERF-05 (<c>D-564c</c>, рішення людини 21.11 §6 п. 3): умова кандидата під ГЛОБАЛЬНОЮ стелею важких перерахунків
    /// (<see cref="QuartzJobTypeLimiter.RecalcMaxConcurrentKey"/>): усі <c>Running</c> лейна (ручні, авто, каскад, діти, кроки
    /// ланцюжків, проходи читачів) рахуються під тим самим applock, що межа дітей (<see cref="FanOutCapPrologue"/>), тож межа
    /// строга на весь пул процесів. <c>@heavyLimit</c> — стеля для проходу «спершу ручні» і «стеля − 1» для решти: останнє
    /// місце — людині (D-561 (з) на рівні пулу). Межа дітей — окрема межа над тими самими рядками, подвійного рахунку немає.
    /// </summary>
    internal const string HeavyCapFilter = """
              AND @heavyRoom = 1
        """;

    /// <summary>
    /// ✎ PERF-10 (<c>D-564c</c>): «черга людей» у проході «спершу ручні» — скільки задач ТІЄЇ САМОЇ людини вже виконується в
    /// лейні чи стоїть у черзі ручних попереду цієї (<c>q</c>). Прохід бере найменший ранг, далі FIFO: людина з десятьма
    /// натисканнями не займає всю чергу — інша людина з одним стає другою, а не одинадцятою. Системні задачі (FIFO-прохід) — на
    /// своєму місці. Ланцюжок рахується одним рядком (крок — той самий рядок).
    /// </summary>
    /// <remarks>
    /// ✎ Огляд M2: лише пошуком індексу <c>IX_JobProgress_User_Active</c> (Lane, State, CreatedByUserId) INCLUDE (AvailableAt,
    /// FanOutParentJobId, ✎ JQ-FIFO EnqueueSeq), без читання Payload (прохід читача з автором людини рахується в її ранг — оцінка, не межа), і НЕ в
    /// claim під UPDLOCK і applock стелі: вибір робить окремий запит <see cref="FairPickSql"/> на знімку RCSI, claim бере вже
    /// названий рядок.
    /// </remarks>
    internal const string FairRankSql = """
        (SELECT COUNT(*) FROM itg.JobProgress AS fr WITH (INDEX(IX_JobProgress_User_Active))
          WHERE fr.Lane = @lane AND fr.Lane IS NOT NULL AND fr.[State] IN ('Queued', 'Running') AND fr.CreatedByUserId = q.CreatedByUserId
            AND (fr.[State] = 'Running'
                 OR (fr.[State] = 'Queued' AND fr.AvailableAt <> CAST(N'9999-12-31T00:00:00' AS datetime2(3))
                     AND fr.FanOutParentJobId IS NULL
                     AND (fr.AvailableAt < q.AvailableAt OR (fr.AvailableAt = q.AvailableAt AND (ISNULL(fr.EnqueueSeq, 0) < ISNULL(q.EnqueueSeq, 0) OR (ISNULL(fr.EnqueueSeq, 0) = ISNULL(q.EnqueueSeq, 0) AND fr.JobId < q.JobId)))))))
        """;

    /// <summary>Скільки найраніших ручних задач КОЖНОЇ людини розглядає «черга людей» (<see cref="FairPickSql"/>).</summary>
    internal const int FairPerUser = 5;

    /// <summary>Стеля кандидатів «черги людей» (людей × <see cref="FairPerUser"/>).</summary>
    internal const int FairWindow = 500;

    /// <summary>Скільки кандидатів за рангом пробує claim, перш ніж узяти ручні FIFO (<see cref="FairPickSql"/>).</summary>
    internal const int FairCandidates = 5;

    /// <summary>
    /// ✎ PERF-10 / огляд M2, повторний огляд L-b: кандидати «черги людей» — до <see cref="FairPerUser"/> найраніших доступних
    /// ручних задач КОЖНОЇ людини (людина з тисячею натискань не витісняє інших з вікна), не більше <see cref="FairWindow"/>,
    /// і з них <see cref="FairCandidates"/> найкращих за рангом людини (<see cref="FairRankSql"/>), далі FIFO. Без блокувань
    /// (RCSI): claim пробує кандидатів по черзі як названий рядок (<c>@preferred</c>) зі всіма своїми умовами (документ
    /// зайнятий, узяли раніше — наступний кандидат); жоден — звичайний прохід ручних (FIFO).
    /// </summary>
    internal static readonly string FairPickSql = $$"""
        /* ecr:jobqueue-fair-pick */
        SELECT TOP ({{FairCandidates}}) q.JobId
          FROM (SELECT TOP ({{FairWindow}}) w.JobId, w.AvailableAt, w.EnqueueSeq, w.CreatedByUserId
                  FROM (SELECT q.JobId, q.AvailableAt, q.EnqueueSeq, q.CreatedByUserId,
                               ROW_NUMBER() OVER (PARTITION BY q.CreatedByUserId ORDER BY q.AvailableAt, q.EnqueueSeq, q.JobId) AS UserRow
                          FROM itg.JobProgress AS q WITH (INDEX(IX_JobProgress_User_Active))
                         WHERE q.Lane = @lane AND q.Lane IS NOT NULL AND q.[State] = 'Queued' AND q.CreatedByUserId IS NOT NULL
                           AND q.AvailableAt <= CAST(SYSUTCDATETIME() AS datetime2(3))
                           {{ManualFilter.Trim()}}) AS w
                 WHERE w.UserRow <= {{FairPerUser}}
                 ORDER BY w.UserRow, w.AvailableAt, w.EnqueueSeq, w.JobId) AS q
         ORDER BY {{FairRankSql.Trim()}}, q.AvailableAt, q.EnqueueSeq, q.JobId;
        """;

    /// <summary>Умова кандидата під межею дітей розкладу (<see cref="FanOutCapPrologue"/>).</summary>
    internal const string FanOutCapFilter = """
              AND ((q.FanOutParentJobId IS NULL AND NOT (@scheduleActive = 1 AND ISNULL(q.TargetKey, N'') LIKE @cascadeLike))
                   OR @fanOutRoom = 1)
        """;

    /// <summary>
    /// Текст claim <c>Queued</c> для лейна: з виключенням документа (<see cref="DocumentExclusion"/>), межею дітей
    /// розкладу (<see cref="FanOutCapPrologue"/>) і пріоритетним кодом (<see cref="ClaimPriorityQueuedSql"/>) — за потреби.
    /// </summary>
    /// <param name="documentExclusive">Лейн із локом документа.</param>
    /// <param name="fanOutCap">Межа дітей розкладу діє.</param>
    /// <param name="priority">Прохід лише пріоритетного коду.</param>
    /// <param name="recalcLane">Лейн перерахунку: поступитися правці комірки документа (<see cref="EditFirstExclusion"/>).</param>
    /// <param name="manualOnly">Прохід «спершу ручні» (<see cref="ManualFilter"/>).</param>
    /// <param name="heavyCap">✎ PERF-05: глобальна стеля важких перерахунків діє (<see cref="HeavyCapFilter"/>).</param>
    /// <param name="preferred">✎ PERF-10: лише рядок <c>@preferred</c> — кандидат «черги людей» (<see cref="FairPickSql"/>).</param>
    /// <param name="afterEditOnly">✎ CALC-ENGINE-PERF (крок 4): лише автоперерахунок після правки (<see cref="AfterEditFilter"/>).</param>
    internal static string ClaimQueuedSqlFor(
        bool documentExclusive, bool fanOutCap, bool priority, bool recalcLane = false, bool manualOnly = false,
        bool heavyCap = false, bool preferred = false, bool afterEditOnly = false)
    {
        var sql = priority ? ClaimPriorityQueuedSql : ClaimQueuedSql;
        var extra = (documentExclusive ? DocumentExclusion : string.Empty)
                    + (recalcLane ? EditFirstExclusion : string.Empty)
                    + (manualOnly ? ManualFilter : string.Empty)
                    + (afterEditOnly ? AfterEditFilter : string.Empty)
                    + (fanOutCap ? FanOutCapFilter : string.Empty)
                    + (heavyCap ? HeavyCapFilter : string.Empty)
                    + (preferred ? "\n              AND q.JobId = @preferred\n" : string.Empty);
        if (extra.Length > 0)
        {
            // ⛔ Якір — ORDER BY кандидата; не знайшовся (текст claim змінили) — гучна відмова, а не тихий claim без умов.
            const string Anchor = "ORDER BY q.AvailableAt, q.EnqueueSeq, q.JobId)";
            if (!sql.Contains(Anchor, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Queue claim: no ORDER BY anchor for the document exclusion and child limit conditions.");
            }

            sql = sql.Replace(Anchor, extra.Trim() + "\n    " + Anchor, StringComparison.Ordinal);
            if (sql.Contains(Anchor + "\n" + Anchor, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Queue claim: the ORDER BY anchor repeated.");
            }
        }

        return fanOutCap || heavyCap ? FanOutCapPrologue + "\n" + sql + "\nCOMMIT TRANSACTION;" : sql;
    }

    /// <summary>
    /// ✎ Огляд M4: шаблон <c>LIKE</c> цілі системних залежних (<c>…-dependents</c>, <c>CalculationTrigger.DependentsTargetOf</c>),
    /// що під межею розкладу, поки той діє. «З затвердженими» (<c>…-dependents-approved</c>) — явна дія адміністратора, не під нею.
    /// </summary>
    internal const string CascadeTargetLike = "%-dependents";

    /// <summary>Чи лейн бере лок документа перерахунку (виключення документа на claim, PSS-04).</summary>
    internal static bool IsDocumentExclusiveLane(string lane)
        => string.Equals(lane, JobLanes.Recalc, StringComparison.Ordinal)
           || string.Equals(lane, JobLanes.Interactive, StringComparison.Ordinal);

    /// <summary>
    /// Рядки, запарковані задачею <c>@id</c> (PSS-06): <c>Queued</c> лейна <c>@parkLane</c> з <see cref="ParkedAt"/> і
    /// конвертом <see cref="IJobQueue.ParkedMessageKey"/>, що називає її.
    /// </summary>
    private const string ParkedBy =
        "p.Lane = @parkLane AND p.Lane IS NOT NULL AND p.[State] = 'Queued' AND p.AvailableAt = " + ParkedAt
        + " AND JSON_VALUE(p.[Message], '$.k') = @parkKey AND JSON_VALUE(p.[Message], '$.p.jobId') = @id";

    /// <summary>
    /// ✎ Огляд M1: період <c>@settlePeriod</c> покривна СПРАВДІ порахувала (і він уже актуальний): запарковані нею на
    /// цей період — <c>Succeeded</c>. Лише поки оренда покривної жива.
    /// </summary>
    /// <remarks>
    /// integ-recalc-queue: a covered job of several months (<c>$.p.months</c> = <c>,202603,202605,</c>, <see cref="CoveredJob.Months"/>)
    /// loses the computed month from that list and is closed only when the list is empty - whatever the order of the months, and
    /// never for a month the chain skipped. The list lives in the row, so it survives a crash between two steps.
    /// </remarks>
    private const string SettleParkedSql =
        "DECLARE @settled TABLE ([State] nvarchar(32));\n"
        + "UPDATE p SET [State] = CASE WHEN ISNULL(l.months, N',') = N',' THEN 'Succeeded' ELSE p.[State] END, "
        + "[Percent] = CASE WHEN ISNULL(l.months, N',') = N',' THEN 100 ELSE p.[Percent] END, "
        + "[Message] = CASE WHEN ISNULL(l.months, N',') = N',' THEN p.[Message] ELSE JSON_MODIFY(p.[Message], '$.p.months', l.months) END, "
        + "UpdatedAt = @shown, HeartbeatAt = @shown "
        + "OUTPUT inserted.[State] INTO @settled "
        + "FROM itg.JobProgress AS p WITH (INDEX(IX_JobProgress_Claim)) "
        + "CROSS APPLY (SELECT REPLACE(JSON_VALUE(p.[Message], '$.p.months'), "
        + "N',' + CAST(@settlePeriod AS nvarchar(11)) + N',', N',') AS months) AS l WHERE " + ParkedBy
        + " AND ((JSON_VALUE(p.[Message], '$.p.months') IS NULL "
        + "AND TRY_CAST(JSON_VALUE(p.[Message], '$.p.period') AS int) = @settlePeriod) "
        + "OR l.months <> JSON_VALUE(p.[Message], '$.p.months'))"
        + " AND EXISTS (SELECT 1 FROM itg.JobProgress AS c WHERE c.JobId = @id AND c.ClaimToken = @token AND c.[State] = 'Running');";

    /// <summary>
    /// Момент, на який повертається запаркована (огляд L8): її власний <c>AvailableAt</c> до паркування (<c>$.p.at</c>
    /// конверта) — місце в FIFO не губиться; без нього — зараз.
    /// </summary>
    private const string ParkedOriginalAt = "TRY_CAST(JSON_VALUE(p.[Message], '$.p.at') AS datetime2(3))";

    /// <summary>
    /// Покривна задача не порахувала їхній період: запарковані нею — знову в черзі на своє колишнє місце FIFO.
    /// ✎ Огляд M1: це й доля всього, що лишилось запаркованим на кінці покривної, — закриває <c>Succeeded</c> лише явне
    /// <see cref="SettleParkedAsync"/> за порахованим періодом.
    /// </summary>
    private const string RestoreParkedSql =
        "UPDATE p SET AvailableAt = ISNULL(" + ParkedOriginalAt + ", SYSUTCDATETIME()), [Message] = NULL, UpdatedAt = @shown "
        + "FROM itg.JobProgress AS p WITH (INDEX(IX_JobProgress_Claim)) WHERE " + ParkedBy + ";";

    /// <summary>Те саме, що <see cref="RestoreParkedSql"/>, лише для періодів не пізніших за <c>@restoreThrough</c> (крок ланцюжка).</summary>
    private const string RestoreParkedThroughSql =
        "UPDATE p SET AvailableAt = ISNULL(" + ParkedOriginalAt + ", SYSUTCDATETIME()), [Message] = NULL, UpdatedAt = @shown "
        + "FROM itg.JobProgress AS p WITH (INDEX(IX_JobProgress_Claim)) WHERE " + ParkedBy
        + " AND TRY_CAST(JSON_VALUE(p.[Message], '$.p.period') AS int) <= @restoreThrough;";

    /// <summary>
    /// ✎ Огляд H1: payload <c>{0}</c> без полів ланцюжка (PSS-04) — нова постановка на ціль ланцюжка, що чекає між
    /// кроками, починає його з ПЕРШОГО періоду: її зміна могла торкнутися вже зроблених місяців.
    /// </summary>
    /// <remarks>
    /// ✎ L1b / D3: і <c>$.chainTotal</c> — шкала «період k з N» починається з першого кроку заново. ✎ PERF-01/02: і план
    /// (<c>$.chainPlan</c>, <c>$.chainSkipped</c>, <c>$.chainRecheck</c>) — перший крок вирішує знову. ✎ PERF-06 (<c>D-566</c>):
    /// і <c>$.cascadeAppend</c> — його періоди вже в <c>$.cascadePeriods</c> (об'єднання), з якого перший крок планує знову.
    /// </remarks>
    internal const string ChainResetTemplate =
        "JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY("
        + "{0}, '$.chainAfter', NULL), '$.chainDone', NULL), "
        + "'$.chainReaders', NULL), '$.chainStartedAt', NULL), '$.chainElapsedMs', NULL), '$.chainTotal', NULL), "
        + "'$.chainPlan', NULL), '$.chainSkipped', NULL), '$.chainRecheck', NULL), '$.cascadeAppend', NULL), '$.chainRefused', NULL)";

    /// <summary>
    /// ✎ PERF-01/02 (<c>D-564a</c>/<c>D-564b</c>): поля натискання з <c>@payload</c> (нова постановка) у <c>@existing</c>
    /// (рядок, у який вона зливається): місяці на екрані — об'єднанням; «Повний перерахунок» — АБО; позначка батька іншого
    /// розкладу — нового (як доти). ✎ PERF-06: періоди й затравки каскаду — об'єднанням, ланка джерел — менша (огляд F4).
    /// Ставить <c>@rewrite</c>, якщо щось змінилося. Обидва — вже перевірений JSON.
    /// </summary>
    private const string MergePressFieldsSql = """
                IF JSON_QUERY(@payload, '$.screenPeriods') IS NOT NULL
                   AND EXISTS (SELECT [value] FROM OPENJSON(@payload, '$.screenPeriods')
                               EXCEPT SELECT [value] FROM OPENJSON(@existing, '$.screenPeriods'))
                BEGIN
                    -- SQL Server 2016: без STRING_AGG — склейка FOR XML PATH (значення — числа ключів періодів).
                    SET @existing = JSON_MODIFY(@existing, '$.screenPeriods', JSON_QUERY(N'[' + STUFF((
                        SELECT N',' + u.v
                        FROM (SELECT [value] AS v FROM OPENJSON(@existing, '$.screenPeriods')
                              UNION SELECT [value] FROM OPENJSON(@payload, '$.screenPeriods')) AS u
                        ORDER BY TRY_CAST(u.v AS int)
                        FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'') + N']'));
                    SET @rewrite = 1;
                END
                IF JSON_QUERY(@payload, '$.adminClosedPeriods') IS NOT NULL
                   AND EXISTS (SELECT [value] FROM OPENJSON(@payload, '$.adminClosedPeriods')
                               EXCEPT SELECT [value] FROM OPENJSON(@existing, '$.adminClosedPeriods'))
                BEGIN
                    -- SQL Server 2016: без STRING_AGG — склейка FOR XML PATH (значення — числа ключів періодів).
                    SET @existing = JSON_MODIFY(@existing, '$.adminClosedPeriods', JSON_QUERY(N'[' + STUFF((
                        SELECT N',' + u.v
                        FROM (SELECT [value] AS v FROM OPENJSON(@existing, '$.adminClosedPeriods')
                              UNION SELECT [value] FROM OPENJSON(@payload, '$.adminClosedPeriods')) AS u
                        ORDER BY TRY_CAST(u.v AS int)
                        FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'') + N']'));
                    SET @rewrite = 1;
                END
                IF JSON_QUERY(@payload, '$.readerPasses') IS NOT NULL
                   AND EXISTS (SELECT [value] FROM OPENJSON(@payload, '$.readerPasses')
                               EXCEPT SELECT [value] FROM OPENJSON(@existing, '$.readerPasses'))
                BEGIN
                    -- fx-year-needs-no-second-press: the higher count of every month (ReaderPassHistory).
                    SET @existing = JSON_MODIFY(@existing, '$.readerPasses', JSON_QUERY(N'[' + STUFF((
                        SELECT N',' + u.v
                        FROM (SELECT [value] AS v FROM OPENJSON(@existing, '$.readerPasses')
                              UNION SELECT [value] FROM OPENJSON(@payload, '$.readerPasses')) AS u
                        ORDER BY TRY_CAST(u.v AS int)
                        FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'') + N']'));
                    SET @rewrite = 1;
                END
                IF JSON_QUERY(@payload, '$.cascadePeriods') IS NOT NULL
                   AND EXISTS (SELECT [value] FROM OPENJSON(@payload, '$.cascadePeriods')
                               EXCEPT SELECT [value] FROM OPENJSON(@existing, '$.cascadePeriods'))
                BEGIN
                    -- ✎ PERF-06 (D-566): періоди каскаду правок джерела за вікно — об'єднанням (жоден не губиться).
                    SET @existing = JSON_MODIFY(@existing, '$.cascadePeriods', JSON_QUERY(N'[' + STUFF((
                        SELECT N',' + u.v
                        FROM (SELECT [value] AS v FROM OPENJSON(@existing, '$.cascadePeriods')
                              UNION SELECT [value] FROM OPENJSON(@payload, '$.cascadePeriods')) AS u
                        ORDER BY TRY_CAST(u.v AS int)
                        FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'') + N']'));
                    SET @rewrite = 1;
                END
                IF JSON_QUERY(@payload, '$.cascadeSeeds') IS NOT NULL
                   AND EXISTS (SELECT [value] FROM OPENJSON(@payload, '$.cascadeSeeds')
                               EXCEPT SELECT [value] FROM OPENJSON(@existing, '$.cascadeSeeds'))
                BEGIN
                    -- ✎ PERF-06 (D-566, огляд F2): місяці-затравки пізніших читачів — так само об'єднанням.
                    SET @existing = JSON_MODIFY(@existing, '$.cascadeSeeds', JSON_QUERY(N'[' + STUFF((
                        SELECT N',' + u.v
                        FROM (SELECT [value] AS v FROM OPENJSON(@existing, '$.cascadeSeeds')
                              UNION SELECT [value] FROM OPENJSON(@payload, '$.cascadeSeeds')) AS u
                        ORDER BY TRY_CAST(u.v AS int)
                        FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'') + N']'));
                    SET @rewrite = 1;
                END
                IF JSON_QUERY(@existing, '$.sourceMonths') IS NOT NULL
                BEGIN
                    -- ✎ PERF-06b (D-572): місяці правки річного/квартального джерела (`-auto`). Нова постановка без місяців
                    -- (правка не-місячної колонки, збір PI) — увесь рік: місяці знято; з місяцями — об'єднанням.
                    IF JSON_QUERY(@payload, '$.sourceMonths') IS NULL
                    BEGIN
                        SET @existing = JSON_MODIFY(@existing, '$.sourceMonths', NULL);
                        SET @rewrite = 1;
                    END
                    ELSE IF EXISTS (SELECT [value] FROM OPENJSON(@payload, '$.sourceMonths')
                                    EXCEPT SELECT [value] FROM OPENJSON(@existing, '$.sourceMonths'))
                    BEGIN
                        SET @existing = JSON_MODIFY(@existing, '$.sourceMonths', JSON_QUERY(N'[' + STUFF((
                            SELECT N',' + u.v
                            FROM (SELECT [value] AS v FROM OPENJSON(@existing, '$.sourceMonths')
                                  UNION SELECT [value] FROM OPENJSON(@payload, '$.sourceMonths')) AS u
                            ORDER BY TRY_CAST(u.v AS int)
                            FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'') + N']'));
                        SET @rewrite = 1;
                    END
                END
                IF TRY_CAST(JSON_VALUE(@payload, '$.sourceHop') AS int)
                   < ISNULL(TRY_CAST(JSON_VALUE(@existing, '$.sourceHop') AS int), 0)
                BEGIN
                    -- ✎ PERF-06 (огляд F4): ланка джерел злитої задачі — МЕНША з двох: задача ланки 7, що поглинула правку
                    -- ланки 1, інакше впиралась би в стелю ланцюжка джерел (MaxHops) на 6 ланок раніше. Немає — ланка 0.
                    SET @existing = JSON_MODIFY(@existing, '$.sourceHop', TRY_CAST(JSON_VALUE(@payload, '$.sourceHop') AS int));
                    SET @rewrite = 1;
                END
                IF JSON_QUERY(@existing, '$.approverSheets') IS NOT NULL
                BEGIN
                    -- ✎ M5 (D-442, D-577): аркуші правки погоджувача — ПЕРЕТИН: без позначки «після подання» лише аркуш, який
                    -- правив погоджувач у кожній злитій постановці; постановка без поля знімає звільнення (позначка).
                    SET @existing = JSON_MODIFY(@existing, '$.approverSheets', JSON_QUERY(N'[' + ISNULL(STUFF((
                        SELECT N',' + e.[value]
                        FROM OPENJSON(@existing, '$.approverSheets') AS e
                        WHERE JSON_QUERY(@payload, '$.approverSheets') IS NOT NULL
                          AND EXISTS (SELECT 1 FROM OPENJSON(@payload, '$.approverSheets') AS p WHERE p.[value] = e.[value])
                        ORDER BY TRY_CAST(e.[value] AS int)
                        FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N''), N'') + N']'));
                    SET @rewrite = 1;
                END
                IF ISNULL(JSON_VALUE(@existing, '$.skipIfFresh'), N'false') = N'true'
                   AND ISNULL(JSON_VALUE(@payload, '$.skipIfFresh'), N'false') <> N'true'
                BEGIN
                    -- ✎ Огляд H2 (b): злитий запит без «пропустити, якщо актуально» (натискання, хук джерела, збір) має виконатись.
                    SET @existing = JSON_MODIFY(@existing, '$.skipIfFresh', CAST(0 AS bit));
                    SET @rewrite = 1;
                END
                IF ISNULL(JSON_VALUE(@payload, '$.personEdit'), N'false') = N'true'
                   AND ISNULL(JSON_VALUE(@existing, '$.personEdit'), N'false') <> N'true'
                BEGIN
                    -- integ-recalc-queue: a change by a person merged into a system job - the job now carries a person's change.
                    SET @existing = JSON_MODIFY(@existing, '$.personEdit', CAST(1 AS bit));
                    SET @rewrite = 1;
                END
                IF ISNULL(JSON_VALUE(@existing, '$.includeApproved'), N'false') = N'true'
                   AND TRY_CONVERT(datetime2(7), JSON_VALUE(@payload, '$.overrideConfirmedAt'), 127)
                       > ISNULL(TRY_CONVERT(datetime2(7), JSON_VALUE(@existing, '$.overrideConfirmedAt'), 127), '0001-01-01')
                BEGIN
                    -- integ-recalc-self-heal: confirmed again while the job waits - the later moment holds, with its author and reason.
                    SET @existing = JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(@existing,
                        '$.overrideConfirmedAt', JSON_VALUE(@payload, '$.overrideConfirmedAt')),
                        '$.overrideUserId', CAST(JSON_VALUE(@payload, '$.overrideUserId') AS int)),
                        '$.overrideReason', JSON_VALUE(@payload, '$.overrideReason'));
                    SET @rewrite = 1;
                END
                IF ISNULL(JSON_VALUE(@payload, '$.settingsChanged'), N'false') = N'true'
                   AND ISNULL(JSON_VALUE(@existing, '$.settingsChanged'), N'false') <> N'true'
                BEGIN
                    -- integ-recalc-queue (review H2): a changed setting merged into a waiting cascade - no running chain may cover it.
                    SET @existing = JSON_MODIFY(@existing, '$.settingsChanged', CAST(1 AS bit));
                    SET @rewrite = 1;
                END
                IF ISNULL(JSON_VALUE(@payload, '$.forceFull'), N'false') = N'true'
                   AND ISNULL(JSON_VALUE(@existing, '$.forceFull'), N'false') <> N'true'
                BEGIN
                    SET @existing = JSON_MODIFY(@existing, '$.forceFull', CAST(1 AS bit));
                    SET @rewrite = 1;
                END
                IF JSON_VALUE(@payload, '$.fanOutParentJobId') IS NOT NULL
                   AND ISNULL(JSON_VALUE(@existing, '$.fanOutParentJobId'), N'') <> JSON_VALUE(@payload, '$.fanOutParentJobId')
                BEGIN
                    SET @existing = JSON_MODIFY(@existing, '$.fanOutParentJobId', JSON_VALUE(@payload, '$.fanOutParentJobId'));
                    SET @rewrite = 1;
                END
                IF (ISNULL(JSON_VALUE(@payload, '$.foreignOwnerPass'), N'false') = N'true'
                    OR ISNULL(JSON_VALUE(@payload, '$.readerPassMerged'), N'false') = N'true')
                   AND ISNULL(JSON_VALUE(@existing, '$.foreignOwnerPass'), N'false') <> N'true'
                   AND ISNULL(JSON_VALUE(@existing, '$.readerPassMerged'), N'false') <> N'true'
                BEGIN
                    -- ✎ F5 (огляд b9, п. 1): прохід читача злився в натискання — ворота подання (SourceCascadePendingGate)
                    -- тримають місяць, поки задача жива. Поведінки прогону позначка не змінює.
                    SET @existing = JSON_MODIFY(@existing, '$.readerPassMerged', CAST(1 AS bit));
                    SET @rewrite = 1;
                END
        """;

    /// <summary>
    /// Two requests for the events of one source become one run (the rule of <see cref="SourceEventSyncRequest.MergedWith"/>): the wider window,
    /// only the changes when both ask for them, the named documents of both, the removals confirmed in either. Without it the later request is lost: its window is not read, and
    /// whoever waits for its documents sees the job end well.
    /// </summary>
    private static readonly string EventWindowSql = $"""
                IF JSON_VALUE(@payload, '$.sourceEntityId') IS NOT NULL
                   AND EXISTS (SELECT 1 FROM itg.JobProgress WHERE JobId = <<JOB>> AND JobCode = N'{EventSyncCode}')
                BEGIN
                    SET @existing = JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(@existing,
                        '$.fromUtc', {WiderSql("fromUtc", "<")}),
                        '$.toUtc', {WiderSql("toUtc", ">")}),
                        '$.changedSinceUtc', {WiderSql("changedSinceUtc", "<")}),
                        '$.repeat', NULLIF(IIF(ISNULL(TRY_CAST(JSON_VALUE(@payload, '$.repeat') AS int), 0) > ISNULL(TRY_CAST(JSON_VALUE(@existing, '$.repeat') AS int), 0),
                            TRY_CAST(JSON_VALUE(@payload, '$.repeat') AS int), TRY_CAST(JSON_VALUE(@existing, '$.repeat') AS int)), 0)),
                        '$.busy', JSON_QUERY(CASE WHEN JSON_QUERY(@existing, '$.busy') IS NOT NULL AND JSON_QUERY(@payload, '$.busy') IS NOT NULL
                            THEN N'[' + STUFF((
                                SELECT N',' + b.[value]
                                FROM (SELECT [value] FROM OPENJSON(@existing, '$.busy') UNION SELECT [value] FROM OPENJSON(@payload, '$.busy')) AS b
                                FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'') + N']' END));
                    IF JSON_VALUE(@payload, '$.confirmRemoval') = N'true'
                        SET @existing = JSON_MODIFY(JSON_MODIFY(@existing,
                            '$.confirmedRemovals', JSON_QUERY(ISNULL((
                                SELECT c.MapId AS mapId, MIN(c.Candidates) AS candidates,
                                       CASE WHEN COUNT(c.[Rows]) < COUNT(*) THEN NULL
                                            WHEN MIN(c.[Rows] COLLATE Latin1_General_BIN2) = MAX(c.[Rows] COLLATE Latin1_General_BIN2) THEN MIN(c.[Rows] COLLATE Latin1_General_BIN2)
                                            ELSE N'' END AS [rows]
                                FROM (SELECT p.MapId, p.Candidates, p.[Rows] FROM OPENJSON(@payload, '$.confirmedRemovals') WITH (MapId int '$.mapId', Candidates int '$.candidates', [Rows] nvarchar(64) '$.rows') AS p
                                      UNION ALL
                                      SELECT e.MapId, e.Candidates, e.[Rows] FROM OPENJSON(@existing, '$.confirmedRemovals') WITH (MapId int '$.mapId', Candidates int '$.candidates', [Rows] nvarchar(64) '$.rows') AS e
                                       WHERE JSON_VALUE(@existing, '$.confirmRemoval') = N'true') AS c
                                GROUP BY c.MapId
                                FOR JSON PATH), N'[]'))),
                            '$.confirmRemoval', CAST(1 AS bit));
                    SET @rewrite = 1;
                END
        """;

    /// <summary>Job code of <see cref="ISourceEventSyncJob"/>.</summary>
    private const string EventSyncCode = "Ecr.Application.Ports." + nameof(ISourceEventSyncJob);

    /// <summary>The wider of the two limits; one that is missing or cannot be read is no limit.</summary>
    private static string WiderSql(string field, string wider)
    {
        var (added, waiting) = (Moment("@payload"), Moment("@existing"));
        return $"CASE WHEN {added} IS NULL OR {waiting} IS NULL THEN NULL WHEN {added} {wider} {waiting} "
               + $"THEN JSON_VALUE(@payload, '$.{field}') ELSE JSON_VALUE(@existing, '$.{field}') END";

        string Moment(string json) => $"TRY_CONVERT(datetimeoffset(7), JSON_VALUE({json}, '$.{field}'), 127)";
    }

    /// <summary>
    /// Злиття в рядок, що чекає (<c>@payload</c> — тіло нової постановки). Ставить <c>@existing</c> і <c>@rewrite</c>;
    /// <c>{0}</c> — змінна з <c>JobId</c> рядка.
    /// </summary>
    /// <remarks>
    /// ✎ PERF-02 (<c>D-564b</c>, рішення людини 21.11 §6 п. 1; заміщує H1 «з першого періоду»): рядок — ланцюжок між кроками
    /// (<c>$.chainAfter</c>). Звичайна постановка ланцюжок НЕ скидає: прогрес лишається, а <c>$.chainRecheck</c> велить
    /// наступному кроку перевірити зроблені й пропущені місяці детектором і дописати лише змінені (їхні входи змінились після
    /// їхнього кроку). «Повний перерахунок» (<c>$.forceFull</c>) — як доти: поля ланцюжка знято, з першого періоду.
    /// Далі — поля натискання (<see cref="MergePressFieldsSql"/>).
    /// </remarks>
    private const string CoalescePayloadTemplate = """
            SELECT @existing = Payload FROM itg.JobProgress WHERE JobId = {0};
            IF (CASE WHEN ISJSON(@existing) = 1 THEN JSON_VALUE(@existing, '$.chainAfter') END) IS NOT NULL
            BEGIN
                IF (CASE WHEN ISJSON(@payload) = 1 THEN JSON_VALUE(@payload, '$.forceFull') END) = N'true'
                    SET @existing = <<RESET>>;
                ELSE IF (CASE WHEN ISJSON(@payload) = 1 THEN JSON_QUERY(@payload, '$.cascadePeriods') END) IS NOT NULL
                    SET @existing = <<APPEND>>;
                ELSE
                    SET @existing = JSON_MODIFY(@existing, '$.chainRecheck', CAST(1 AS bit));
                SET @rewrite = 1;
            END
            IF ISJSON(@existing) = 1 AND ISJSON(@payload) = 1
            BEGIN
        <<MERGE>>
        <<EVENTS>>
            END
        """;

    /// <summary>Злиття: <see cref="CoalescePayloadTemplate"/> для рядка <paramref name="jobVar"/>.</summary>
    internal static string CoalescePayloadSql(string jobVar)
        => CoalescePayloadTemplate
            .Replace("<<EVENTS>>", EventWindowSql.Replace("<<JOB>>", jobVar, StringComparison.Ordinal), StringComparison.Ordinal)
            .Replace("{0}", jobVar, StringComparison.Ordinal)
            .Replace("<<RESET>>", ChainReset("@existing"), StringComparison.Ordinal)
            .Replace("<<APPEND>>", CascadeAppend("@existing"), StringComparison.Ordinal)
            .Replace("<<MERGE>>", MergePressFieldsSql, StringComparison.Ordinal);

    /// <summary>
    /// ✎ PERF-06 (<c>D-566</c>): вираз — payload ланцюжка <paramref name="chainPayload"/>, у якого <c>$.cascadeAppend</c>
    /// доповнено періодами каскаду нової постановки (<c>@payload</c>, <c>$.cascadePeriods</c>) об'єднанням. Наступний крок
    /// дописує їх у план завжди (і вже зроблені — їхній крок читав старе джерело), без <c>$.chainRecheck</c>: детектор
    /// кнопки за гілкою джерел B179 (рівень документа) будив би весь рік. Прогрес ланцюжка лишається (<c>D-564b</c>).
    /// ✎ Огляд F2: правка, усі періоди якої покриті задачею «з затвердженими» (<c>cascadePeriods = []</c>, лише затравки
    /// <c>$.cascadeSeeds</c>), дає ПОРОЖНІЙ <c>$.cascadeAppend</c>, а не його відсутність — крок однаково дописує пізніших
    /// читачів затравок (їх зливає <see cref="MergePressFieldsSql"/>).
    /// </summary>
    /// <param name="chainPayload">SQL-вираз із payload ланцюжка (перевірений JSON).</param>
    internal static string CascadeAppend(string chainPayload)
        => $"""
            JSON_MODIFY({chainPayload}, '$.cascadeAppend', JSON_QUERY(N'[' + ISNULL(STUFF((
                        SELECT N',' + u.v
                        FROM (SELECT [value] AS v FROM OPENJSON({chainPayload}, '$.cascadeAppend')
                              UNION SELECT [value] FROM OPENJSON(@payload, '$.cascadePeriods')) AS u
                        ORDER BY TRY_CAST(u.v AS int)
                        FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N''), N'') + N']'))
            """;

    /// <summary>
    /// ✎ PERF-02 (<c>D-564b</c>): ланцюжок поглинає задача позаду на ту саму ціль (<c>@behind</c>, нове натискання) — ВОНА
    /// продовжує ланцюжок із прогресом <c>{0}</c> (payload наступного кроку чи поточного, якщо крок не дороблено) замість
    /// почати з першого періоду: <c>$.chainRecheck</c>, автор натискання, поля натискання (<see cref="MergePressFieldsSql"/>).
    /// «Повний перерахунок» позаду чи ланцюжка немає — як доти (<see cref="CoalescePayloadSql"/>).
    /// </summary>
    /// <param name="chainPayload">SQL-змінна з payload ланцюжка.</param>
    internal static string AbsorbChainSql(string chainPayload) => $$"""
            SET @payload = (SELECT Payload FROM itg.JobProgress WHERE JobId = @behind);
            IF ISJSON({{chainPayload}}) = 1 AND ISJSON(@payload) = 1
               AND (CASE WHEN ISJSON({{chainPayload}}) = 1 THEN JSON_VALUE({{chainPayload}}, '$.chainAfter') END) IS NOT NULL
               AND ISNULL((CASE WHEN ISJSON(@payload) = 1 THEN JSON_VALUE(@payload, '$.forceFull') END), N'false') <> N'true'
            BEGIN
                IF JSON_QUERY(@payload, '$.cascadePeriods') IS NOT NULL
                    -- ✎ PERF-06 (D-566): позаду — каскад правки джерела: ланцюжок дописує його періоди, без детектора.
                    SET @existing = {{CascadeAppend(chainPayload)}};
                ELSE
                    SET @existing = JSON_MODIFY(JSON_MODIFY({{chainPayload}}, '$.chainRecheck', CAST(1 AS bit)),
                        '$.triggeredByUserId', TRY_CAST(JSON_VALUE(@payload, '$.triggeredByUserId') AS int));
                SET @rewrite = 1;
        {{MergePressFieldsSql}}
            END
            ELSE
            BEGIN
                -- ✎ PERF-06 (D-566): поглинута задача каскаду, що ще не стала ланцюжком (перший крок відкладено чи повторюється),
                -- передає свої періоди тій, що позаду: інакше її місяці загубилися б разом із нею.
                -- ✎ F5 (огляд b9, п. 1): так само поглинутий прохід читача (чи натискання з ним) — позначку `readerPassMerged`
                -- отримує задача позаду, інакше ворота подання відпустили б місяць, якого прохід ще не перерахував.
                -- ✎ PERF-06b (D-572): так само місяці правки річного джерела (`sourceMonths`) — у будь-якого з двох: поглинута з
                -- місяцями передає їх позаду (об'єднання), поглинута без місяців знімає їх у задачі позаду (увесь рік).
                SET @payload = CASE WHEN ISJSON({{chainPayload}}) = 1
                                    THEN CASE WHEN JSON_QUERY({{chainPayload}}, '$.cascadePeriods') IS NOT NULL
                                                   OR ISNULL(JSON_VALUE({{chainPayload}}, '$.foreignOwnerPass'), N'false') = N'true'
                                                   OR ISNULL(JSON_VALUE({{chainPayload}}, '$.readerPassMerged'), N'false') = N'true'
                                                   OR JSON_QUERY({{chainPayload}}, '$.sourceMonths') IS NOT NULL
                                                   OR (ISJSON(@payload) = 1 AND JSON_QUERY(@payload, '$.sourceMonths') IS NOT NULL)
                                                   -- A run of events that is tried again and gives way to the one behind: its window goes there.
                                                   OR EXISTS (SELECT 1 FROM itg.JobProgress WHERE JobId = @behind AND JobCode = N'{{EventSyncCode}}')
                                              THEN {{chainPayload}} END
                               END;
        {{CoalescePayloadSql("@behind")}}
            END
        """;

    /// <summary><see cref="ChainResetTemplate"/> над виразом <paramref name="payloadExpression"/>.</summary>
    internal static string ChainReset(string payloadExpression)
        => ChainResetTemplate.Replace("{0}", payloadExpression, StringComparison.Ordinal);

    /// <summary>
    /// <c>SYSUTCDATETIME() + @delayMs</c> для затримки будь-якої довжини (fx-delayed-job-overflow, b85): <c>@delayMs</c> —
    /// <c>bigint</c>, а <c>DATEADD</c> приймає лише <c>int</c> (мілісекунд — до ~24,8 доби), тому цілі доби додаються окремо
    /// від залишку. Годинник — той самий, що в решті черги (UTC бази).
    /// </summary>
    internal const string DelayedFromNow =
        "DATEADD(millisecond, CAST(@delayMs % 86400000 AS int), DATEADD(day, CAST(@delayMs / 86400000 AS int), SYSUTCDATETIME()))";

    /// <summary>
    /// Затримка в мілісекундах для <c>@delayMs</c> (<c>bigint</c>): від нуля до <see cref="JobQueueLimits.MaxDelay"/>; поза
    /// межами — <see cref="ArgumentOutOfRangeException"/> ще до бази (не 500 з переповнення і не «запарковано»).
    /// </summary>
    /// <param name="delay">Затримка.</param>
    /// <param name="paramName">Ім'я аргументу для винятку.</param>
    internal static long DelayMsOf(TimeSpan delay, string paramName)
    {
        if (delay < TimeSpan.Zero || delay > JobQueueLimits.MaxDelay)
        {
            throw new ArgumentOutOfRangeException(
                paramName, delay, $"Job delay must be from 0 to JobQueueLimits.MaxDelay ({JobQueueLimits.MaxDelay.TotalDays:0} days).");
        }

        return (long)delay.TotalMilliseconds;
    }

    /// <summary>
    /// Новий <c>AvailableAt</c> рядка, у який зливається постановка з моментом <c>{0}</c>: раніший із двох; запаркований
    /// (огляд L8) — раніший із його колишнього місця й <c>{0}</c>.
    /// </summary>
    internal static string RevivedAvailableAt(string available)
        => $"CASE WHEN AvailableAt = {ParkedAt} THEN CASE WHEN TRY_CAST(JSON_VALUE([Message], '$.p.at') AS datetime2(3)) < {available} "
           + $"THEN TRY_CAST(JSON_VALUE([Message], '$.p.at') AS datetime2(3)) ELSE {available} END "
           + $"WHEN AvailableAt > {available} THEN {available} ELSE AvailableAt END";

    /// <summary>
    /// Where a payload keeps the moment of its first deferral and the mark of a job put back. F194: written into the statements as a literal,
    /// because SQL Server 2016 takes no variable as the path of a JSON function (error 13610).
    /// </summary>
    private const string SincePath = "$." + JobDeferral.PayloadProperty;

    /// <inheritdoc cref="SincePath"/>
    private const string RequeuedPath = "$." + JobDeferral.RequeuedProperty;

    /// <summary>New cells begin a new series: the limit of deferrals and the mark of the earlier one go.</summary>
    private const string NewSeriesSql = $"""
            IF @merged IS NOT NULL
               AND (JSON_VALUE(@basePayload, '{SincePath}') IS NOT NULL OR JSON_VALUE(@basePayload, '{RequeuedPath}') IS NOT NULL)
               AND EXISTS (SELECT [value] FROM OPENJSON(@addArray) EXCEPT SELECT [value] FROM OPENJSON(@oldArray))
                SET @merged = JSON_MODIFY(JSON_MODIFY(@merged, '{SincePath}', NULL), '{RequeuedPath}', NULL);
        """;

    /// <summary>Змінні злиття масиву payload (<see cref="MergeArraysSql"/>).</summary>
    private const string MergeDeclarations = """
        DECLARE @basePayload nvarchar(max) = NULL, @addPayload nvarchar(max) = NULL, @merged nvarchar(max) = NULL;
        DECLARE @oldArray nvarchar(max), @addArray nvarchar(max), @oldBody nvarchar(max), @addBody nvarchar(max);
        """;

    /// <summary>
    /// <c>@merged</c> = <c>@basePayload</c>, у якого масив <see cref="FormulaRecalculationTarget.MergedArrayPath"/> доповнено
    /// елементами того самого масиву з <c>@addPayload</c>; <c>NULL</c> — не зливається.
    /// </summary>
    /// <remarks>
    /// ⚠ Склейкою тексту двох масивів, а не <c>JSON_MODIFY 'append'</c> поелементно:
    /// append копіює весь рядок на кожен елемент, і батч зі ста комірок у payload на
    /// сотні КБ коштував би десятки МБ копіювання в транзакції PATCH. Результат
    /// перевіряється <c>ISJSON</c>; не JSON, немає масиву в одному з payload або понад
    /// <c>@maxPayload</c> — <c>NULL</c>, і викликач не зливає (O1).
    /// </remarks>
    private const string MergeArraysSql = $"""
            SET @merged = NULL;
            IF ISJSON(@basePayload) = 1 AND ISJSON(@addPayload) = 1
            BEGIN
                SET @oldArray = JSON_QUERY(@basePayload, '{FormulaRecalculationTarget.MergedArrayPath}');
                SET @addArray = JSON_QUERY(@addPayload, '{FormulaRecalculationTarget.MergedArrayPath}');
                IF LEFT(@oldArray, 1) = N'[' AND LEFT(@addArray, 1) = N'['
                BEGIN
                    SET @oldBody = SUBSTRING(@oldArray, 2, LEN(@oldArray) - 2);
                    SET @addBody = SUBSTRING(@addArray, 2, LEN(@addArray) - 2);
                    SET @merged = JSON_MODIFY(@basePayload, '{FormulaRecalculationTarget.MergedArrayPath}', JSON_QUERY(
                        N'[' + @oldBody + CASE WHEN @oldBody <> N'' AND @addBody <> N'' THEN N',' ELSE N'' END
                        + @addBody + N']'));
                    IF ISJSON(@merged) <> 1 OR LEN(@merged) > @maxPayload
                        SET @merged = NULL;
                END
            END
        """;

    /// <summary>
    /// Locks the waiting row <c>@first</c> by its key. One that is being claimed is waited for; it runs by then, does not match and stays
    /// unlocked: a caller with a long transaction must not hold up the heartbeat of a running job.
    /// </summary>
    internal const string LockFirstSql = """
            SELECT @first = f.JobId
            FROM itg.JobProgress AS f WITH (UPDLOCK, ROWLOCK, INDEX(PK_JobProgress), FORCESEEK)
            WHERE f.JobId = @first AND f.[State] = 'Queued';
        """;

    /// <summary>
    /// Takes the target, finds its waiting row without a lock and locks it (<see cref="LockFirstSql"/>). The one order of locks for everybody
    /// who needs more than one row of a target: the target itself, the waiting row, the running row, and only then the entries in the indexes
    /// of targets. Who changes a single row (claim, cancel, complete) takes the row and its entries, and fits into that order.
    /// </summary>
    /// <remarks>
    /// The lock of the target makes the look sure: without it a row that another request has just put there is found only in the index, that
    /// is entry first and row after it, while a third request already goes the right way. It is held until the end of the transaction, like
    /// the entry in the index before, and stands in the same place: after the locks of documents, months and their journal, because a change
    /// queues its jobs with its last statement.
    /// <para>
    /// ⛔ A deadlock on it is no error for the server, only a return code. Nobody goes on without the lock: the number
    /// <see cref="SqlStallClassifier.JobTargetNotLockedNumber"/> is treated like a deadlock everywhere (repeated, else "database busy").
    /// </para>
    /// <para>
    /// The lock is asked for without a time of its own, so the limit of the session counts (<c>@@LOCK_TIMEOUT</c>): a cell change that waits
    /// too long is refused like on any other lock (<see cref="LockWaitGuard.JobTargetLockTimeoutNumber"/>, "the data are busy"); a session
    /// without a limit waits until its command ends.
    /// </para>
    /// </remarks>
    internal const string LockWaitingOfTargetSql = """
            DECLARE @first nvarchar(100) = NULL, @targetLock nvarchar(255) = N'ecr.job-target.' + UPPER(@target), @locked int = 0;
            IF @target IS NOT NULL
                EXEC @locked = sys.sp_getapplock @Resource = @targetLock, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
            IF @locked < 0
            BEGIN
                -- Ends what this statement began; the transaction of a caller is the caller's to end.
                IF @@TRANCOUNT > 1 COMMIT TRANSACTION;
                ELSE ROLLBACK TRANSACTION;
                SET @locked = IIF(@locked = -1, 51222, 51205);
                THROW @locked, N'The lock of a job target was not granted.', 1;
            END;
            IF @target IS NOT NULL
                SELECT @first = p.JobId
                FROM itg.JobProgress AS p WITH (READCOMMITTED, INDEX(UX_JobProgress_Target_Queued), FORCESEEK)
                WHERE p.TargetKey = @target AND p.TargetKey IS NOT NULL AND p.[State] = 'Queued';
            IF @first IS NOT NULL
        """ + "\n" + LockFirstSql;

    /// <summary>
    /// The second step of that order for a request that supersedes the running job: its owner holds the row before any entry of the target,
    /// whether the job completes, is retried or goes on to its next step.
    /// </summary>
    private const string LockSupersededSql = """
            DECLARE @superseded nvarchar(100) = NULL, @runs nvarchar(100) = NULL;
            IF @supersede = 1 AND @target IS NOT NULL
                SELECT @runs = p.JobId
                FROM itg.JobProgress AS p WITH (READCOMMITTED, INDEX(UX_JobProgress_Target_Running), FORCESEEK)
                WHERE p.TargetKey = @target AND p.TargetKey IS NOT NULL AND p.[State] = 'Running';
            IF @runs IS NOT NULL
                SELECT @superseded = f.JobId
                FROM itg.JobProgress AS f WITH (UPDLOCK, ROWLOCK, INDEX(PK_JobProgress), FORCESEEK)
                WHERE f.JobId = @runs AND f.[State] = 'Running';
        """;

    /// <summary>
    /// The same for the owner of a running job that gives it back: its own row is read here without a lock and locked only after the waiting
    /// one, because a request that supersedes the running job goes the same way.
    /// </summary>
    internal const string LockWaitingBehindOwnerSql =
        "SELECT @target = TargetKey FROM itg.JobProgress WITH (READCOMMITTED) " + OwnedBy + ";\n" + LockWaitingOfTargetSql + "\nSET @target = NULL;";

    /// <summary>
    /// Постановка з коалесценцією: UPDLOCK+HOLDLOCK тримає слот цілі в
    /// <c>UX_JobProgress_Target_Queued</c> до кінця транзакції.
    /// </summary>
    /// <remarks>
    /// ⛔ Підказка індексу і <c>TargetKey IS NOT NULL</c> поруч із <c>= @target</c>
    /// — не зайві: без них оптимізатор на малій таблиці обирає скан
    /// <c>PK_JobProgress</c> (перевірено планом), і HOLDLOCK бере діапазон на ВСЮ
    /// таблицю — постановки на різні цілі стають у чергу одна за одною. З
    /// підказкою діапазон — лише ключ цілі; якщо фільтр індексу колись перестане
    /// збігатися із запитом, SQL Server відмовить (8622), а не просканує мовчки.
    /// <para>
    /// ⛔ The row is locked by its own key first and by its entry in the index after it (<see cref="LockWaitingOfTargetSql"/>), in the order of the claim, which
    /// takes the row and then its entry in the index of targets. The other way round they wait for each other (error 1205): the person who
    /// pressed waits for the detection, up to five seconds, and gets "database busy".
    /// </para>
    /// </remarks>
    internal static readonly string EnqueueSql = """
        /* ecr:jobqueue-enqueue */
        BEGIN TRANSACTION;
        DECLARE @jobId nvarchar(100) = NULL, @outcome int = 0;
        DECLARE @existing nvarchar(max) = NULL, @rewrite bit = 0;
        """ + "\n    DECLARE @available datetime2(3) = " + DelayedFromNow + ";\n" + MergeDeclarations + "\n" + LockWaitingOfTargetSql + "\n" + LockSupersededSql + "\n" + """
        IF @target IS NOT NULL
            SELECT @jobId = q.JobId, @basePayload = q.Payload
            FROM itg.JobProgress AS q WITH (UPDLOCK, HOLDLOCK, INDEX(UX_JobProgress_Target_Queued))
            WHERE q.TargetKey = @target AND q.TargetKey IS NOT NULL AND q.[State] = 'Queued';
        IF @jobId IS NOT NULL AND @mergeArray = 1
        BEGIN
            SET @addPayload = @payload;
        """ + "\n" + MergeArraysSql + "\n" + """
            -- Д-1 (O1): НОВІ комірки — нова серія: чужий відлік стелі й позначку перепостановки знято.
        """ + "\n" + NewSeriesSql + "\n" + """
            IF @merged IS NOT NULL
                UPDATE itg.JobProgress SET Payload = @merged WHERE JobId = @jobId;
            ELSE
            BEGIN
                -- Не зливається (межа payload, чужа форма) — наявна лишається в черзі як є, без цілі.
                UPDATE itg.JobProgress SET TargetKey = NULL WHERE JobId = @jobId;
                SET @jobId = NULL;
            END
        END
        IF @jobId IS NOT NULL
        BEGIN
        """ + "\n" + CoalescePayloadSql("@jobId") + "\n" + """
            -- PSS-06: запаркована (її робота — у задачі, що вже читає входи) — знову звичайна: ця постановка новіша.
            UPDATE itg.JobProgress
        """ + "\n    SET AvailableAt = " + RevivedAvailableAt("@available") + ",\n" + """
                [Message] = CASE WHEN AvailableAt = CAST(N'9999-12-31T00:00:00' AS datetime2(3)) THEN NULL ELSE [Message] END,
                Payload = CASE WHEN @rewrite = 1 THEN @existing ELSE Payload END
            WHERE JobId = @jobId;
            SET @outcome = 1;
        END
        ELSE
        BEGIN
            INSERT INTO itg.JobProgress
                (JobId, JobCode, [State], [Percent], StartedAt, UpdatedAt, HeartbeatAt, CreatedAt,
                 CreatedByUserId, CorrelationId, DocumentId, Lane, Payload, AvailableAt, TargetKey, ReclaimCount)
            VALUES (@newId, @code, 'Queued', 0, @shown, @shown, @shown, @shown,
                    @user, @correlation, @document, @lane, @payload, @available, @target, 0);
            SET @jobId = @newId;
        END
        IF @supersede = 1 AND @target IS NOT NULL
            UPDATE r SET CancelRequestedAt = SYSUTCDATETIME()
            FROM itg.JobProgress AS r WITH (INDEX(UX_JobProgress_Target_Running))
            WHERE r.TargetKey = @target AND r.TargetKey IS NOT NULL AND r.[State] = 'Running'
              AND r.CancelRequestedAt IS NULL;
        IF @superseded IS NOT NULL
        """ + "\n" + PassRequestsOnSql("@superseded", "@jobId") + "\n" + """
        COMMIT TRANSACTION;
        SELECT @jobId, @outcome;
        """;

    /// <summary>
    /// ✎ integ-calc-trigger-batch: пакет постановок ОДНИМ зверненням — рядки з <c>@batch</c> (JSON) у табличну змінну, далі
    /// для кожного рядка (у порядку <c>Ord</c>) — ДОСЛІВНО тіло <see cref="EnqueueSql"/> зі своєю вкладеною транзакцією, тим
    /// самим UPDLOCK+HOLDLOCK цілі, злиттям і витісненням. Відрізняється лише одним: дубль ключа (2601/2627 — HOLDLOCK не
    /// спрацював) не перериває пакет — рядок позначається <c>Outcome = -1</c>, і викликач ставить його поштучно (той самий
    /// повтор, що в <see cref="EnqueueAsync"/>). Інша помилка — <c>THROW</c>, як і поштучно.
    /// </summary>
    internal static readonly string EnqueueBatchSql = BuildEnqueueBatchSql();

    /// <summary>
    /// <see cref="EnqueueSql"/> as a command of its own: it ends at the first error. Without that a lock that was not had in time
    /// (error 1222) ends one statement only; the next one waits for the same row again, and a person gets "database busy" after the time
    /// of the command instead of the quick "the data are busy". What the command began is undone; the transaction of a caller is the caller's.
    /// </summary>
    internal static readonly string EnqueueOneSql = $"""
        DECLARE @tranAtStart int = @@TRANCOUNT;
        BEGIN TRY
        {EnqueueSql}
        END TRY
        BEGIN CATCH
            IF @tranAtStart = 0 AND @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
            IF XACT_STATE() = 1 AND @@TRANCOUNT > @tranAtStart COMMIT TRANSACTION;
            THROW;
        END CATCH
        """;

    /// <summary>Рядків в одному зверненні <see cref="EnqueueBatchSql"/> (більше — кілька звернень).</summary>
    internal const int EnqueueBatchSize = 500;

    private static string BuildEnqueueBatchSql()
    {
        const string Marker = "/* ecr:jobqueue-enqueue */";
        const string Result = "SELECT @jobId, @outcome;";
        if (EnqueueSql.Split(Marker).Length != 2 || EnqueueSql.Split(Result).Length != 2)
        {
            // ⛔ Текст постановки змінили — гучна відмова, а не пакет, що тихо розійшовся з поштучним.
            throw new InvalidOperationException("Enqueue batch: EnqueueSql does not have exactly one marker and one result SELECT.");
        }

        var body = EnqueueSql
            .Replace(Marker, string.Empty, StringComparison.Ordinal)
            .Replace(Result, "INSERT INTO @out (Ord, JobId, Outcome) VALUES (@ord, @jobId, @outcome);", StringComparison.Ordinal);
        return $$"""
            /* ecr:jobqueue-enqueue-batch */
            DECLARE @rows TABLE (Ord int NOT NULL PRIMARY KEY, NewId nvarchar(100) NOT NULL, Code nvarchar(64) NOT NULL,
                Lane varchar({{JobLanes.MaxLength}}) NOT NULL, Payload nvarchar(max) NOT NULL, Target nvarchar({{JobProgress.MaxTargetKeyLength}}) NULL,
                UserId int NULL, Correlation nvarchar({{JobProgress.MaxCorrelationIdLength}}) NULL, Document bigint NULL,
                DelayMs bigint NOT NULL, Supersede bit NOT NULL, MergeArray bit NOT NULL);
            INSERT INTO @rows
            SELECT r.o, r.i, r.c, r.l, r.p, r.t, r.u, r.r, r.d, r.w, r.s, r.m
            FROM OPENJSON(@batch) WITH (o int, i nvarchar(100), c nvarchar(64), l varchar({{JobLanes.MaxLength}}),
                p nvarchar(max), t nvarchar({{JobProgress.MaxTargetKeyLength}}), u int, r nvarchar({{JobProgress.MaxCorrelationIdLength}}),
                d bigint, w bigint, s bit, m bit) AS r;
            -- Several targets in one transaction: all their locks first, in one order for everybody.
            DECLARE @locks TABLE (Place int NOT NULL PRIMARY KEY, Name nvarchar(255) NOT NULL);
            IF @targets IS NOT NULL
                INSERT INTO @locks (Place, Name)
                SELECT CAST([key] AS int), N'ecr.job-target.' + UPPER([value] COLLATE DATABASE_DEFAULT) FROM OPENJSON(@targets);
            DECLARE @place int = -1, @next nvarchar(255), @granted int;
            WHILE @targets IS NOT NULL
            BEGIN
                SET @next = NULL;
                SELECT TOP (1) @place = Place, @next = Name FROM @locks WHERE Place > @place ORDER BY Place;
                IF @next IS NULL BREAK;
                EXEC @granted = sys.sp_getapplock @Resource = @next, @LockMode = 'Exclusive', @LockOwner = 'Transaction';
                IF @granted < 0
                BEGIN
                    SET @granted = IIF(@granted = -1, 51222, 51205);
                    THROW @granted, N'The lock of a job target was not granted.', 1;
                END;
            END;
            DECLARE @out TABLE (Ord int NOT NULL PRIMARY KEY, JobId nvarchar(100) NULL, Outcome int NOT NULL);
            DECLARE @ord int = -1, @tranAtStart int = @@TRANCOUNT, @newId nvarchar(100), @code nvarchar(64),
                @lane varchar({{JobLanes.MaxLength}}), @payload nvarchar(max), @target nvarchar({{JobProgress.MaxTargetKeyLength}}), @user int,
                @correlation nvarchar({{JobProgress.MaxCorrelationIdLength}}), @document bigint, @delayMs bigint, @supersede bit,
                @mergeArray bit;
            WHILE 1 = 1
            BEGIN
                SELECT TOP (1) @ord = Ord, @newId = NewId, @code = Code, @lane = Lane, @payload = Payload, @target = Target,
                    @user = UserId, @correlation = Correlation, @document = Document, @delayMs = DelayMs,
                    @supersede = Supersede, @mergeArray = MergeArray
                FROM @rows WHERE Ord > @ord ORDER BY Ord;
                IF @@ROWCOUNT = 0 BREAK;
                BEGIN TRY
            {{body}}
                END TRY
                BEGIN CATCH
                    -- A deadlock without a transaction of the caller has undone this row only. The batch stops at it; the caller queues it
                    -- on its own, with repeats, and sends the rest, as for a duplicate key.
                    IF @tranAtStart = 0 AND ERROR_NUMBER() IN (1205, 51205)
                    BEGIN
                        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                        INSERT INTO @out (Ord, JobId, Outcome) VALUES (@ord, NULL, -1);
                        BREAK;
                    END;
                    -- ⛔ Огляд #1352: приречена транзакція — лише кинути (відкат зробить викликач). Відкат тут і продовження
                    -- поставили б решту пакета в autocommit, тобто задачі для PATCH, який уже відкочено.
                    IF XACT_STATE() = -1 THROW;
                    -- Як поштучно: після помилки оператора COMMIT рядка однаково виконується.
                    IF @@TRANCOUNT > @tranAtStart COMMIT TRANSACTION;
                    IF ERROR_NUMBER() NOT IN (2601, 2627) THROW;
                    -- Дубль ключа: пакет зупиняється на цьому рядку — викликач ставить його поштучно (повтор EnqueueAsync)
                    -- і шле решту наступним пакетом, тож порядок постановки (EnqueueSeq, FIFO) — як у поштучного шляху.
                    INSERT INTO @out (Ord, JobId, Outcome) VALUES (@ord, NULL, -1);
                    BREAK;
                END CATCH
            END
            SELECT Ord, JobId, Outcome FROM @out ORDER BY Ord;
            """;
    }

    // Умова «оренда за цим токеном жива» — спільна для всіх дій власника.
    private const string OwnedBy = "WHERE JobId = @id AND ClaimToken = @token AND [State] = 'Running'";

    private const string AbsorbedMarker = "@@behind@@";

    /// <summary>
    /// The persons who asked for a job have asked for the one that takes its work over (joined behind it, or superseding it): they see its
    /// result, not only that the first one was cancelled. In the transaction of the hand-over, so a chain of them loses nobody.
    /// </summary>
    private static string PassRequestsOnSql(string from, string to) => $"""
        INSERT INTO itg.JobRequest (UserId, JobId, RequestedAt)
                SELECT r.UserId, {to}, r.RequestedAt FROM itg.JobRequest AS r
                WHERE r.JobId = {from} AND {from} <> {to}
                  AND NOT EXISTS (SELECT 1 FROM itg.JobRequest AS b WITH (UPDLOCK, HOLDLOCK) WHERE b.UserId = r.UserId AND b.JobId = {to});
        """;

    // Бази, для яких RCSI уже підтверджено: «сервер|база» → 0. Лише ON (див. EnsureRcsiAsync).
    private static readonly ConcurrentDictionary<string, byte> RcsiConfirmed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Перевірка запиту постановки (одна на поштучну й пакетну) → затримка в мілісекундах.</summary>
    private static long Validated(JobEnqueueRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.JobCode);
        ArgumentNullException.ThrowIfNull(request.PayloadJson);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.JobCode.Length, 64, nameof(request));

        if (!JobLanes.IsKnown(request.Lane))
        {
            throw new ArgumentException($"Unknown lane '{request.Lane}': only JobLanes.All.", nameof(request));
        }

        // Сторож розміру: payload черги ≤ 1 МБ (D-208) — більше не є «аргументами задачі».
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            request.PayloadJson.Length, JobQueueLimits.MaxPayloadLength, nameof(request));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            request.TargetKey?.Length ?? 0, JobProgress.MaxTargetKeyLength, nameof(request));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            request.CorrelationId?.Length ?? 0, JobProgress.MaxCorrelationIdLength, nameof(request));
        var delay = request.Delay ?? TimeSpan.Zero;
        return DelayMsOf(delay, nameof(request));
    }

    /// <inheritdoc />
    public async Task<JobEnqueueResult> EnqueueAsync(JobEnqueueRequest request, CancellationToken ct)
    {
        var delayMs = Validated(request);
        var newId = $"{ShortCode(request.JobCode)}-{Guid.NewGuid():N}";

        // ⚠ 2601/2627 можливі лише якщо HOLDLOCK не спрацював (інший план):
        // унікальний індекс відбив дубль — повтор знайде чужу Queued і зіллється.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await RunAsync(EnqueueOneSql, p =>
                {
                    p.Add("@newId", SqlDbType.NVarChar, 100).Value = newId;
                    p.Add("@code", SqlDbType.NVarChar, 64).Value = request.JobCode;
                    p.Add("@lane", SqlDbType.VarChar, JobLanes.MaxLength).Value = request.Lane;
                    p.Add("@payload", SqlDbType.NVarChar, -1).Value = request.PayloadJson;
                    p.Add("@target", SqlDbType.NVarChar, JobProgress.MaxTargetKeyLength).Value = Db(request.TargetKey);
                    p.Add("@user", SqlDbType.Int).Value = Db(request.CreatedByUserId);
                    p.Add("@correlation", SqlDbType.NVarChar, JobProgress.MaxCorrelationIdLength).Value =
                        Db(request.CorrelationId);
                    p.Add("@document", SqlDbType.BigInt).Value = Db(request.DocumentId);
                    p.Add("@delayMs", SqlDbType.BigInt).Value = delayMs;
                    p.Add("@supersede", SqlDbType.Bit).Value = request.SupersedeRunning;
                    BindMerge(p, request.JobCode);
                    AddShown(p);
                }, async r =>
                {
                    await r.ReadAsync(ct).ConfigureAwait(false);
                    return new JobEnqueueResult(
                        r.GetString(0),
                        r.GetInt32(1) == 1 ? JobEnqueueOutcome.CoalescedIntoQueued : JobEnqueueOutcome.Created);
                }, ct).ConfigureAwait(false);
            }
            catch (SqlException ex) when (attempt < 3
                && (IsDuplicateKey(ex) || (SqlStallClassifier.IsDeadlock(ex) && db.Database.CurrentTransaction is null)))
            {
                // A deadlock has rolled back this statement and nothing else: there is no transaction of a caller to be told about it.
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ integ-calc-trigger-batch: <see cref="EnqueueBatchSql"/> — звернення на <see cref="EnqueueBatchSize"/> рядків замість
    /// звернення на постановку; кожен рядок — той самий текст, що <see cref="EnqueueAsync"/>. Рядок із дублем ключа — поштучно.
    /// </remarks>
    public async Task<IReadOnlyList<JobEnqueueResult>> EnqueueManyAsync(
        IReadOnlyList<JobEnqueueRequest> requests, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requests);

        // The usual save has one job. Its target is the only one to lock, and EnqueueSql takes it first, so the order is the same; the tables
        // of the batch would cost such a save about 11 ms of processor time.
        if (requests.Count == 1)
        {
            return [await EnqueueAsync(requests[0], ct).ConfigureAwait(false)];
        }

        var rows = requests.Select((request, ord) => new
        {
            o = ord, i = $"{ShortCode(request.JobCode)}-{Guid.NewGuid():N}", c = request.JobCode, l = request.Lane,
            p = request.PayloadJson, t = request.TargetKey, u = request.CreatedByUserId, r = request.CorrelationId,
            d = request.DocumentId, w = Validated(request), s = request.SupersedeRunning,
            m = JobPayloadMerge.ArrayPathOf(request.JobCode) is not null,
        }).ToList();

        // Without a transaction of the caller every row has one of its own and holds one target at a time. The order is that of the text,
        // the same for every process.
        var targets = db.Database.CurrentTransaction is null
            ? null
            : JsonSerializer.Serialize(requests.Select(r => r.TargetKey?.ToUpperInvariant()).OfType<string>()
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

        var results = new JobEnqueueResult?[requests.Count];
        var start = 0;
        while (start < rows.Count)
        {
            var chunk = rows.Skip(start).Take(EnqueueBatchSize).ToList();
            var duplicateAt = -1;
            await RunAsync(EnqueueBatchSql, p =>
            {
                p.Add("@batch", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(chunk);
                p.Add("@targets", SqlDbType.NVarChar, -1).Value = Db(start == 0 ? targets : null);
                p.Add("@maxPayload", SqlDbType.Int).Value = JobQueueLimits.MaxPayloadLength;
                AddShown(p);
            }, async r =>
            {
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (r.GetInt32(2) >= 0)
                    {
                        results[r.GetInt32(0)] = new JobEnqueueResult(
                            r.GetString(1), r.GetInt32(2) == 1 ? JobEnqueueOutcome.CoalescedIntoQueued : JobEnqueueOutcome.Created);
                    }
                    else
                    {
                        duplicateAt = r.GetInt32(0);
                    }
                }

                return 0;
            }, ct).ConfigureAwait(false);

            if (duplicateAt < 0)
            {
                start += chunk.Count;
                continue;
            }

            // Дубль ключа на рядку duplicateAt: він — поштучно (з повтором), решта — наступним пакетом, у вихідному порядку.
            results[duplicateAt] = await EnqueueAsync(requests[duplicateAt], ct).ConfigureAwait(false);
            start = duplicateAt + 1;
        }

        return [.. results.Select(r => r!)];
    }

    /// <inheritdoc />
    public Task<ClaimedJob?> ClaimAsync(
        IReadOnlyCollection<string> lanes, string owner, TimeSpan lease, CancellationToken ct)
        => ClaimCoreAsync(lanes, owner, lease, exceptFanOut: false, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ L1b / D2: у лейні перерахунку — <see cref="FanOutCapFilter"/> з <c>@fanOutRoom = 0</c> (той самий текст, що й межа,
    /// з <c>@fanOutCap = 0</c>; діє й без межі в збірці), а переклейм простроченої <c>Running</c> не бере дитину розкладу.
    /// Прохід «спершу ручні» — як завжди.
    /// </remarks>
    public Task<ClaimedJob?> ClaimExceptFanOutAsync(
        IReadOnlyCollection<string> lanes, string owner, TimeSpan lease, CancellationToken ct)
        => ClaimCoreAsync(lanes, owner, lease, exceptFanOut: true, ct);

    private async Task<ClaimedJob?> ClaimCoreAsync(
        IReadOnlyCollection<string> lanes, string owner, TimeSpan lease, bool exceptFanOut, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lanes);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(owner.Length, JobProgress.MaxInstanceIdLength, nameof(owner));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero, nameof(lease));

        if (lanes.Count == 0 || lanes.Any(l => !JobLanes.IsKnown(l)))
        {
            throw new ArgumentException("Claim lanes must come from JobLanes.All, at least one.", nameof(lanes));
        }

        await EnsureRcsiAsync(ct).ConfigureAwait(false);

        // Значення лейна в SQL — константа з JobLanes.All, а не рядок викликача.
        // ⛔ J1-04: ПОРЯДОК — викликача. Жорсткий порядок JobLanes.All (interactive першим) під
        // сталим потоком перерахунку формул морив лейн default голодом: спільні місця воркера
        // ніколи не доходили до матеріалізації, синку подій і знімків звітів. Чергування лейнів
        // вирішує воркер (`JobWorker.Rotate`), черга лише виконує його порядок.
        var ordered = lanes
            .Select(l => JobLanes.All.First(k => string.Equals(k, l, StringComparison.Ordinal)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var token = Guid.NewGuid();

        // PSS-02: межа дітей розкладу — лише лейн перерахунку й лише коли її задано (DI; ручна збірка — без межі).
        var fanOutCap = limits?.RecalcFanOutMaxConcurrency ?? 0;

        // ✎ PERF-05: глобальна стеля важких перерахунків — ручному проходу вся, решті — без останнього місця (якщо стеля ≥ 2).
        var heavyCap = limits?.RecalcMaxConcurrent ?? 0;

        // ✎ CALC-ENGINE-PERF (крок 4): резерв N ≥ 1 місць інтерактиву — масовій роботі «стеля − N» і окремий прохід автоперерахунку
        // після правки; 0 — як було («стеля − 1», автоперерахунок у загальному FIFO).
        var interactiveReserved = heavyCap > 0 ? limits?.InteractiveReserved ?? 0 : 0;
        var heavySystem = heavyCap >= 2 ? Math.Max(1, heavyCap - Math.Max(1, interactiveReserved)) : heavyCap;

        void Bind(SqlParameterCollection p, string lane)
        {
            p.Add("@lane", SqlDbType.VarChar, JobLanes.MaxLength).Value = lane;
            p.Add("@token", SqlDbType.UniqueIdentifier).Value = token;
            p.Add("@owner", SqlDbType.NVarChar, JobProgress.MaxInstanceIdLength).Value = owner;
            p.Add("@leaseMs", SqlDbType.Int).Value = checked((int)lease.TotalMilliseconds);
            p.Add("@maxReclaims", SqlDbType.Int).Value = JobQueueLimits.MaxReclaims;
            p.Add("@docLaneA", SqlDbType.VarChar, JobLanes.MaxLength).Value = JobLanes.Recalc;
            p.Add("@docLaneB", SqlDbType.VarChar, JobLanes.MaxLength).Value = JobLanes.Interactive;
            p.Add("@fanOutCap", SqlDbType.Int).Value = exceptFanOut ? 0 : fanOutCap;
            p.Add("@cascadeLike", SqlDbType.NVarChar, JobProgress.MaxTargetKeyLength).Value = CascadeTargetLike;
            AddShown(p);
        }

        string QueuedSqlOf(string lane, bool priority, bool manualOnly = false, bool preferred = false, bool afterEditOnly = false)
        {
            var recalc = string.Equals(lane, JobLanes.Recalc, StringComparison.Ordinal);
            return ClaimQueuedSqlFor(
                documentExclusive: IsDocumentExclusiveLane(lane),
                fanOutCap: (fanOutCap > 0 || exceptFanOut) && recalc && !manualOnly && !afterEditOnly,
                priority,
                recalcLane: recalc,
                manualOnly: manualOnly,
                heavyCap: heavyCap > 0 && recalc,
                preferred: preferred,
                afterEditOnly: afterEditOnly);
        }

        async Task<ClaimedJob?> Read(SqlDataReader r, bool reclaimed)
            => await r.ReadAsync(ct).ConfigureAwait(false)
                ? new ClaimedJob(
                    new JobClaimToken(r.GetString(0), token), r.GetString(1), r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                    r.GetInt32(5), r.GetInt32(6), reclaimed, DateTime.SpecifyKind(r.GetDateTime(7), DateTimeKind.Utc),
                    r.IsDBNull(8) ? null : r.GetInt32(8), r.IsDBNull(9) ? null : r.GetString(9),
                    r.IsDBNull(10) ? null : r.GetInt64(10),
                    // ФВ-12.2: затримка старту — лише для Queued; Math.Max — CAST у claim округлює
                    // «зараз» угору до 0,5 мс, тож різниця може вийти на мілісекунду від'ємною.
                    reclaimed || r.IsDBNull(11) ? null : Math.Max(0L, r.GetInt64(11)))
                : null;

        // ✎ CALC-ENGINE-PERF (черга в БД, крок 3): одне з'єднання й один пакет опцій сесії на ВЕСЬ claim, а не на кожен його
        // крок (переклейм по лейнах, «черга людей», ручні, FIFO). Доти кожен крок відкривав з'єднання з пулу (скидання сесії) і
        // слав окремий пакет SET — два звернення на крок; замір (24 виконавці, стеля 8) — у DbJobQueueClaimStressTests.
        await PinSessionAsync(ct).ConfigureAwait(false);
        try
        {
            // Прострочені Running першими — по всіх лейнах, далі Queued.
            // ✎ integ-calc-trigger-batch (AC-5): переклейм — ОДНИМ запитом на всі лейни (порядок лейнів — викликача), Queued — по лейнах.
            foreach (var (sql, reclaimed) in new[] { (ReclaimSqlFor(ordered.Length, exceptFanOut), true), (ClaimQueuedSql, false) })
            {
                foreach (var lane in reclaimed ? ordered.Take(1) : ordered)
                {
                    // ⛔ AN-123 (L1-04): у лейні з пріоритетом спершу його задачі (імпорт Excel
                    // перед експортами), далі — звичайний FIFO.
                    if (!reclaimed && JobLaneMap.PriorityJobCodeOf(lane) is { } priority)
                    {
                        var first = await RunAsync(
                                QueuedSqlOf(lane, priority: true),
                                p =>
                                {
                                    Bind(p, lane);
                                    p.Add("@priorityCode", SqlDbType.NVarChar, 64).Value = priority;
                                },
                                r => Read(r, false),
                                ct)
                            .ConfigureAwait(false);

                        if (first is not null)
                        {
                            return first;
                        }
                    }

                    // ✎ Огляд H2 (§6 п. 2, ФВ-12.2 < 5 с ручний): у лейні перерахунку спершу задача, яку поставила людина, —
                    // вона не стоїть у FIFO за дітьми річного розкладу й кроками ланцюжків.
                    if (!reclaimed && string.Equals(lane, JobLanes.Recalc, StringComparison.Ordinal))
                    {
                        // ✎ PERF-10 / огляд M2: «черга людей» — вибір окремим запитом без блокувань, claim — названого рядка;
                        // не вийшло (узяли, документ зайнятий) — звичайний прохід ручних FIFO.
                        var picks = await RunAsync(
                                FairPickSql,
                                p => p.Add("@lane", SqlDbType.VarChar, JobLanes.MaxLength).Value = lane,
                                async r =>
                                {
                                    var ids = new List<string>();
                                    while (await r.ReadAsync(ct).ConfigureAwait(false))
                                    {
                                        ids.Add(r.GetString(0));
                                    }

                                    return ids;
                                },
                                ct)
                            .ConfigureAwait(false);
                        ClaimedJob? manual = null;

                        // Кандидати за рангом (null — останнім: звичайний FIFO ручних).
                        // ✎ CALC-ENGINE-PERF (крок 3): вибір порожній — доступних ручних задач у лейні немає (кожна людина з такою
                        // задачею дає вибору щонайменше один рядок), і прохід ручних FIFO нічого б не взяв: його не шлемо — один
                        // запит з applock стелі менше на кожен claim системної задачі. Гонка з постановкою в цю мить — наступний claim.
                        foreach (var preferred in picks.Count == 0 ? Enumerable.Empty<string?>() : picks.Cast<string?>().Append(null))
                        {
                            manual = await RunAsync(
                                    QueuedSqlOf(lane, priority: false, manualOnly: true, preferred: preferred is not null),
                                    p =>
                                    {
                                        Bind(p, lane);
                                        p.Add("@heavyLimit", SqlDbType.Int).Value = heavyCap;
                                        if (preferred is not null)
                                        {
                                            p.Add("@preferred", SqlDbType.NVarChar, 100).Value = preferred;
                                        }
                                    },
                                    r => Read(r, false),
                                    ct)
                                .ConfigureAwait(false);
                            if (manual is not null)
                            {
                                break;
                            }
                        }

                        if (manual is not null)
                        {
                            return manual;
                        }

                        // ✎ CALC-ENGINE-PERF (крок 4): з резервом інтерактиву — автоперерахунок після правки перед масовою чергою,
                        // у межах усієї стелі (масова робота — «стеля − N»).
                        if (interactiveReserved > 0)
                        {
                            var afterEdit = await RunAsync(
                                    QueuedSqlOf(lane, priority: false, afterEditOnly: true),
                                    p =>
                                    {
                                        Bind(p, lane);
                                        p.Add("@heavyLimit", SqlDbType.Int).Value = heavyCap;
                                    },
                                    r => Read(r, false),
                                    ct)
                                .ConfigureAwait(false);
                            if (afterEdit is not null)
                            {
                                return afterEdit;
                            }
                        }
                    }

                    var job = await RunAsync(
                            reclaimed ? sql : QueuedSqlOf(lane, priority: false),
                            p =>
                            {
                                Bind(p, lane);
                                p.Add("@heavyLimit", SqlDbType.Int).Value = heavySystem;
                                for (var i = 0; reclaimed && i < ordered.Length; i++)
                                {
                                    p.Add($"@lane{i}", SqlDbType.VarChar, JobLanes.MaxLength).Value = ordered[i];
                                }
                            },
                            r => Read(r, reclaimed),
                            ct)
                        .ConfigureAwait(false);

                    if (job is not null)
                    {
                        return job;
                    }
                }
            }

            return null;
        }
        catch (SqlException ex) when (IsDuplicateKey(ex))
        {
            // Правка А: гонку, яку NOT EXISTS не побачив, відбив UX_JobProgress_Target_Running —
            // це «нічого не взяв», а не помилка.
            return null;
        }
        finally
        {
            await UnpinSessionAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<LeaseState> RenewAsync(JobClaimToken claim, TimeSpan lease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero, nameof(lease));

        return RunAsync(
            $"""
            UPDATE itg.JobProgress
            SET LeaseUntil = DATEADD(millisecond, @leaseMs, SYSUTCDATETIME()), HeartbeatAt = @shown
            OUTPUT CASE WHEN inserted.CancelRequestedAt IS NULL THEN 0 ELSE 1 END
            {OwnedBy};
            """,
            p =>
            {
                BindClaim(p, claim);
                p.Add("@leaseMs", SqlDbType.Int).Value = checked((int)lease.TotalMilliseconds);
                AddShown(p);
            },
            async r => !await r.ReadAsync(ct).ConfigureAwait(false) ? LeaseState.Lost
                : r.GetInt32(0) == 1 ? LeaseState.CancelRequested : LeaseState.Held,
            ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ UPDATE «сам у себе» — не для змін, а заради X-локу на рядок задачі до
    /// коміту викликача: переклейм, що прийде в цю мить, чекає на нього, тож
    /// «видиме» і «оренда жива» комітяться разом або ніяк.
    /// </remarks>
    public Task<bool> FenceAsync(JobClaimToken claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);

        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("FenceAsync only makes sense in an open EcrDbContext transaction.");
        }

        return OwnedActionAsync("UPDATE itg.JobProgress SET ClaimToken = ClaimToken", claim, null, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ Огляд M1: запарковані цією задачею, яких вона не закрила явно (<see cref="SettleParkedAsync"/> за порахованим
    /// періодом), тим самим пакетом повертаються в чергу — свого періоду вона не рахувала, хай кажуть свій результат самі.
    /// </remarks>
    public Task<bool> CompleteAsync(JobClaimToken claim, CancellationToken ct)
        => OwnedActionAsync(
            "UPDATE itg.JobProgress SET [State] = 'Succeeded', [Percent] = 100, LeaseUntil = NULL, UpdatedAt = @shown",
            claim, null, ct, ParkedOutcome.Restore, recordRun: true);

    /// <inheritdoc />
    public Task<bool> FailAsync(JobClaimToken claim, string reason, string? errorCode, CancellationToken ct, string? details = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(errorCode?.Length ?? 0, JobProgress.MaxErrorCodeLength, nameof(errorCode));

        return OwnedActionAsync(
            """
            UPDATE itg.JobProgress
            SET [State] = 'Failed', Error = @error, ErrorDetails = @details, ErrorCode = @errorCode, LeaseUntil = NULL, UpdatedAt = @shown
            """,
            claim,
            p =>
            {
                p.Add("@error", SqlDbType.NVarChar, IJobProgressStore.MaxErrorLength).Value =
                    JobProgressMessageCodec.Shorten(reason, IJobProgressStore.MaxErrorLength);
                p.Add("@details", SqlDbType.NVarChar, -1).Value = Db(JobProgress.WithinDetails(details));
                p.Add("@errorCode", SqlDbType.VarChar, JobProgress.MaxErrorCodeLength).Value = Db(errorCode);
            },
            ct,
            ParkedOutcome.Restore,
            recordRun: true);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Queued позаду на ту саму ціль уже несе актуальний payload цілі — наш
    /// рядок закривається <c>Cancelled</c> з конвертом <c>jobs.absorbedBy</c>, а
    /// та, що позаду, стає доступною не пізніше, ніж став би наш ретрай.
    /// </remarks>
    public Task<bool> RequeueAsync(JobClaimToken claim, TimeSpan delay, CancellationToken ct)
        => RequeueCoreAsync(claim, delay, restoreAttempt: false, DeferralSince.Clear, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Той самий пакет, що <see cref="RequeueAsync"/> (поглинання й злиття масиву
    /// задачею позаду — так само), з однією різницею: <c>Attempt − 1</c>, тобто
    /// значення до захоплення, яке додало <c>+1</c>.
    /// </remarks>
    public Task<bool> DeferAsync(JobClaimToken claim, TimeSpan delay, CancellationToken ct)
        => RequeueCoreAsync(claim, delay, restoreAttempt: true, DeferralSince.Set, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ L2-08 (D-208): зупинка хоста — подія життєвого циклу, не провал. Спроба
    /// відновлюється, як у <see cref="DeferAsync"/>, а відлік стелі відкладень
    /// (<c>ecrDeferredSince</c>) лишається як був — його не ставить і не знімає.
    /// </remarks>
    public Task<bool> ReleaseAsync(JobClaimToken claim, CancellationToken ct)
        => RequeueCoreAsync(claim, TimeSpan.Zero, restoreAttempt: true, DeferralSince.Keep, ct);

    /// <summary>Що робити з моментом першого відкладення в payload.</summary>
    private enum DeferralSince
    {
        /// <summary>Ретрай після провалу — відлік знімається.</summary>
        Clear = 0,

        /// <summary>Відкладення — відлік ставиться, якщо його ще немає.</summary>
        Set = 1,

        /// <summary>Повернення при зупинці — відлік не чіпається.</summary>
        Keep = 2,
    }

    private Task<bool> RequeueCoreAsync(
        JobClaimToken claim, TimeSpan delay, bool restoreAttempt, DeferralSince since, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var delayMs = DelayMsOf(delay, nameof(delay));

        var absorbed = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            "jobs.absorbedBy", new Dictionary<string, string>(StringComparer.Ordinal) { ["jobId"] = AbsorbedMarker }));

        return RunAsync(
            $"""
            BEGIN TRANSACTION;
            DECLARE @target nvarchar(200), @behind nvarchar(100), @ok int = 0, @code nvarchar(64), @absorb int = 0;
            DECLARE @available datetime2(3) = {DelayedFromNow};
            DECLARE @existing nvarchar(max) = NULL, @rewrite bit = 0, @payload nvarchar(max) = NULL;
            {MergeDeclarations}
            {LockWaitingBehindOwnerSql}
            SELECT @target = TargetKey, @ok = 1, @code = JobCode, @addPayload = Payload
            FROM itg.JobProgress WITH (UPDLOCK) {OwnedBy};
            -- Стеля відкладень (борг O1): момент ПЕРШОГО відкладення — у payload-об'єкті;
            -- відкладення ставить його, якщо немає, ретрай після провалу знімає.
            DECLARE @oldSince nvarchar(40) = NULL, @since nvarchar(40) = NULL, @ownPayload nvarchar(max) = NULL;
            IF ISJSON(@addPayload) = 1 AND LEFT(LTRIM(@addPayload), 1) = NCHAR(123)
            BEGIN
                SET @oldSince = JSON_VALUE(@addPayload, '{SincePath}');
                IF @sinceMode = 1
                    SET @since = ISNULL(@oldSince, @now);
                IF @sinceMode = 1 AND @oldSince IS NULL
                    SET @ownPayload = JSON_MODIFY(@addPayload, '{SincePath}', @since);
                IF @sinceMode = 0 AND @oldSince IS NOT NULL
                    SET @ownPayload = JSON_MODIFY(@addPayload, '{SincePath}', NULL);
            END
            IF @ok = 1 AND @target IS NOT NULL
                SELECT @behind = JobId, @basePayload = Payload
                FROM itg.JobProgress WITH (UPDLOCK, HOLDLOCK, INDEX(UX_JobProgress_Target_Queued))
                WHERE TargetKey = @target AND TargetKey IS NOT NULL AND [State] = 'Queued';
            IF @ok = 1 AND @behind IS NOT NULL
            BEGIN
                SET @absorb = 1;
                -- O1: масив злиття повернутої — у задачу позаду; не зливається — не поглинаємо.
                IF @mergeArray = 1 AND @code = @mergeCode
                BEGIN
            {MergeArraysSql}
                    IF @merged IS NOT NULL
                        UPDATE itg.JobProgress SET Payload = @merged WHERE JobId = @behind;
                    ELSE
                        SET @absorb = 0;
                END
            END
            IF @absorb = 1
            BEGIN
                UPDATE itg.JobProgress
                SET [State] = 'Cancelled', LeaseUntil = NULL, UpdatedAt = @shown,
                    [Message] = REPLACE(@absorbed, N'{AbsorbedMarker}', STRING_ESCAPE(@behind, 'json'))
                {OwnedBy};
                -- ⛔ Д-1 (O1): свій відлік стелі в задачу позаду НЕ переноситься — у ній
                -- свіжа правка, і чужий відлік валив би її раніше, ніж та чекала б сама.
                -- ✎ PERF-02: ланцюжок (крок не дороблено) продовжує задача позаду — без свого відліку стелі.
                DECLARE @chainOwn nvarchar(max) = CASE WHEN ISJSON(@addPayload) = 1 AND LEFT(LTRIM(@addPayload), 1) = NCHAR(123)
                                                       THEN JSON_MODIFY(@addPayload, '{SincePath}', NULL) END;
                {AbsorbChainSql("@chainOwn")}
                {PassRequestsOnSql("@id", "@behind")}
                UPDATE itg.JobProgress
                SET AvailableAt = {RevivedAvailableAt("@available")},
                    [Message] = CASE WHEN AvailableAt = {ParkedAt} THEN NULL ELSE [Message] END,
                    Payload = CASE WHEN @rewrite = 1 THEN @existing ELSE Payload END
                WHERE JobId = @behind;
            END
            ELSE IF @ok = 1
                -- ⛔ L2-01: запит скасування людини, що прийшов, поки задача була Running, не
                -- губиться на відкладенні чи ретраї — наступний claim стер би CancelRequestedAt.
                UPDATE itg.JobProgress
                SET [State] = CASE WHEN CancelRequestedAt IS NULL THEN 'Queued' ELSE 'Cancelled' END,
                    AvailableAt = @available, ClaimToken = NULL, LeaseUntil = NULL,
                    UpdatedAt = @shown, HeartbeatAt = @shown, Payload = ISNULL(@ownPayload, Payload),
                    -- ⛔ L2-01: воркер пише «retry scheduled» ДО повернення в чергу; рядок, що закривається
                    -- Cancelled, не має обіцяти повтор — повідомлення знімається в тому самому UPDATE.
                    [Message] = CASE WHEN CancelRequestedAt IS NULL THEN [Message] ELSE NULL END,
                    Attempt = CASE WHEN @restoreAttempt = 1 AND ISNULL(Attempt, 0) > 0 THEN Attempt - 1 ELSE Attempt END,
                    -- Позаду на ціль уже стоїть інша Queued: дві Queued на ціль не пускає UX_JobProgress_Target_Queued.
                    TargetKey = CASE WHEN @behind IS NULL THEN TargetKey ELSE NULL END
                {OwnedBy};
            -- PSS-06: ця задача роботу не завершила — запарковані нею знову в черзі.
            IF @ok = 1
            BEGIN
                {RestoreParkedSql}
            END
            COMMIT TRANSACTION;
            SELECT @ok;
            """,
            p =>
            {
                BindClaim(p, claim);
                BindMerge(p, JobPayloadMerge.MergeableJobCode);
                p.Add("@mergeCode", SqlDbType.NVarChar, 64).Value = JobPayloadMerge.MergeableJobCode;
                p.Add("@restoreAttempt", SqlDbType.Bit).Value = restoreAttempt;
                p.Add("@sinceMode", SqlDbType.TinyInt).Value = (byte)since;
                p.Add("@delayMs", SqlDbType.BigInt).Value = delayMs;
                p.Add("@absorbed", SqlDbType.NVarChar, JobProgressMessageCodec.MaxEncodedLength).Value = absorbed;
                BindDeferral(p);
                BindPark(p);
                AddShown(p);
            },
            async r => await r.ReadAsync(ct).ConfigureAwait(false) && r.GetInt32(0) == 1,
            ct);
    }

    /// <inheritdoc />
    public Task<bool> AcknowledgeCancelAsync(JobClaimToken claim, CancellationToken ct)
        => OwnedActionAsync(
            "UPDATE itg.JobProgress SET [State] = 'Cancelled', LeaseUntil = NULL, UpdatedAt = @shown",
            claim, null, ct, ParkedOutcome.Restore, recordRun: true);

    /// <inheritdoc />
    public bool SupportsContinuation => true;

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Той самий пакет, що <see cref="RequeueAsync"/>, з трьома відмінностями: payload — НОВИЙ (наступний крок),
    /// спроба й переклейми не рахуються (кожен крок — свіжа серія), а запарковані задачею на вже зроблені періоди
    /// (<paramref name="stepPeriod"/>), яких крок не закрив явно (<see cref="SettleParkedAsync"/>), — знову в черзі. <c>AvailableAt</c> — зараз (+ <paramref name="delay"/>):
    /// крок стає в кінець FIFO лейна, тож задачі того самого документа, що чекали, ідуть між місяцями.
    /// <para>
    /// ⚠ Позаду на ту саму ціль уже чекає інша задача — вона новіша й порахує ВСІ періоди своєї цілі: наш рядок
    /// поглинається (<c>jobs.absorbedBy</c>), як при ретраї, а запарковані на пізніші періоди повертаються в чергу.
    /// </para>
    /// </remarks>
    public Task<bool> ContinueAsync(
        JobClaimToken claim, string payloadJson, TimeSpan delay, int stepPeriod, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadJson);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(payloadJson.Length, JobQueueLimits.MaxPayloadLength, nameof(payloadJson));
        var delayMs = DelayMsOf(delay, nameof(delay));

        var absorbed = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            "jobs.absorbedBy", new Dictionary<string, string>(StringComparer.Ordinal) { ["jobId"] = AbsorbedMarker }));

        return RunAsync(
            $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @target nvarchar(200), @behind nvarchar(100), @ok int = 0;
            DECLARE @existing nvarchar(max) = NULL, @rewrite bit = 0, @payload nvarchar(max) = NULL;
            {LockWaitingBehindOwnerSql}
            SELECT @target = TargetKey, @ok = 1 FROM itg.JobProgress WITH (UPDLOCK) {OwnedBy};
            IF @ok = 1 AND @target IS NOT NULL
                SELECT @behind = JobId
                FROM itg.JobProgress WITH (UPDLOCK, HOLDLOCK, INDEX(UX_JobProgress_Target_Queued))
                WHERE TargetKey = @target AND TargetKey IS NOT NULL AND [State] = 'Queued';
            -- ✎ Огляд M1: запарковані на зроблені періоди, яких крок не закрив явно (період не порахували — закрили між
            -- кроками тощо), — знову в черзі; на пізніші — чекають своїх кроків.
            IF @ok = 1
            BEGIN
                {RestoreParkedThroughSql}
            END
            IF @ok = 1 AND @behind IS NOT NULL
            BEGIN
                UPDATE itg.JobProgress
                SET [State] = 'Cancelled', LeaseUntil = NULL, UpdatedAt = @shown,
                    [Message] = REPLACE(@absorbed, N'{AbsorbedMarker}', STRING_ESCAPE(@behind, 'json'))
                {OwnedBy};
                {AbsorbChainSql("@nextPayload")}
                {PassRequestsOnSql("@id", "@behind")}
                UPDATE itg.JobProgress
                SET AvailableAt = {RevivedAvailableAt("SYSUTCDATETIME()")},
                    [Message] = CASE WHEN AvailableAt = {ParkedAt} THEN NULL ELSE [Message] END,
                    Payload = CASE WHEN @rewrite = 1 THEN @existing ELSE Payload END
                WHERE JobId = @behind;
            END
            ELSE IF @ok = 1
                -- ⛔ L2-01: запит скасування, що прийшов під час кроку, не губиться — рядок закривається Cancelled.
                UPDATE itg.JobProgress
                SET [State] = CASE WHEN CancelRequestedAt IS NULL THEN 'Queued' ELSE 'Cancelled' END,
                    -- ✎ Огляд H2: крок зберігає місце ланцюжка в FIFO (його AvailableAt) — рік документа йде вглиб, а не
                    -- «перший місяць кожного документа, потім другий». Відкладення — лише явне.
                    AvailableAt = CASE WHEN @delayMs > 0 THEN {DelayedFromNow} ELSE AvailableAt END,
                    Payload = @nextPayload, ClaimToken = NULL, LeaseUntil = NULL, UpdatedAt = @shown, HeartbeatAt = @shown,
                    Attempt = CASE WHEN ISNULL(Attempt, 0) > 0 THEN Attempt - 1 ELSE Attempt END,
                    ReclaimCount = 0
                {OwnedBy};
            -- Ланцюжок далі не йде (поглинуто, скасовано) — запарковані ним на пізніші періоди знову в черзі.
            IF @ok = 1 AND NOT EXISTS (SELECT 1 FROM itg.JobProgress WHERE JobId = @id AND [State] = 'Queued')
            BEGIN
                {RestoreParkedSql}
            END
            COMMIT TRANSACTION;
            SELECT @ok;
            """,
            p =>
            {
                BindClaim(p, claim);
                BindPark(p);
                p.Add("@restoreThrough", SqlDbType.Int).Value = stepPeriod;
                p.Add("@nextPayload", SqlDbType.NVarChar, -1).Value = payloadJson;
                p.Add("@delayMs", SqlDbType.BigInt).Value = delayMs;
                p.Add("@absorbed", SqlDbType.NVarChar, JobProgressMessageCodec.MaxEncodedLength).Value = absorbed;
                AddShown(p);
            },
            async r => await r.ReadAsync(ct).ConfigureAwait(false) && r.GetInt32(0) == 1,
            ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// One batch under the row's UPDLOCK, the same checks <see cref="ContinueAsync"/> acts on: a cancel request, a queued
    /// job on the target (absorption), parked jobs on done periods (they would be restored) and a waiting cell edit of the
    /// document (<see cref="EditFirstExclusion"/>) — any of them means "yield". Review #1366 MED: so does a job of another
    /// target available in the lane for as long as <paramref name="rule"/> says (integ-recalc-queue: a person's work at once, a
    /// system job later - the batch's own cascades must not stop every chain each month) — it waits for a slot (free slots
    /// claim a job at once, so an aged one means the pool, or its reserve, is busy). Re-review LOW: only a waiter the yield
    /// can help counts — not a fan-out child (its cap counts children, which this job is not) and not a job of another
    /// document that runs elsewhere (<see cref="DocumentExclusion"/>); one under the heavy ceiling does count, the yield
    /// frees exactly that slot. Such a yield also gives up the chain's FIFO place (<c>AvailableAt</c> = now), so the waiter
    /// is claimed before the continuation. Otherwise only the payload changes; the claim, lease and FIFO place stay.
    /// </remarks>
    public Task<InPlaceDecision> TryContinueInPlaceAsync(
        JobClaimToken claim, string payloadJson, int stepPeriod, QueueYieldRule rule, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentException.ThrowIfNullOrWhiteSpace(payloadJson);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(payloadJson.Length, JobQueueLimits.MaxPayloadLength, nameof(payloadJson));

        return RunAsync(
            $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @target nvarchar(200), @doc bigint, @cancel datetime2(3), @lane varchar({JobLanes.MaxLength}), @ok int = 0,
                    @press bit = 0, @reason varchar(16) = NULL, @waiter nvarchar(100) = NULL, @waitedMs bigint = NULL,
                    @now datetime2(3) = SYSUTCDATETIME();
            SELECT @target = TargetKey, @doc = DocumentId, @cancel = CancelRequestedAt, @lane = Lane, @ok = 1,
                   @press = CASE WHEN CreatedByUserId IS NOT NULL AND FanOutParentJobId IS NULL
                                      AND ISNULL(CASE WHEN ISJSON(Payload) = 1 THEN JSON_VALUE(Payload, '$.foreignOwnerPass') END, N'false') <> N'true'
                                 THEN 1 ELSE 0 END
            FROM itg.JobProgress WITH (UPDLOCK) {OwnedBy};
            IF @ok = 1
                SET @reason = CASE
                    WHEN @cancel IS NOT NULL THEN 'cancel'
                    WHEN @target IS NOT NULL AND EXISTS (
                        SELECT 1 FROM itg.JobProgress WITH (INDEX(UX_JobProgress_Target_Queued))
                        WHERE TargetKey = @target AND TargetKey IS NOT NULL AND [State] = 'Queued') THEN 'target'
                    WHEN @doc > 0 AND EXISTS (
                        SELECT 1 FROM itg.JobProgress AS e WITH (INDEX(IX_JobProgress_Document_Active))
                        WHERE e.DocumentId = @doc AND e.DocumentId IS NOT NULL AND e.[State] = 'Queued'
                          AND e.Lane = @editLane AND e.AvailableAt <= @now) THEN 'edit'
                    WHEN EXISTS (
                        SELECT 1 FROM itg.JobProgress AS p WITH (INDEX(IX_JobProgress_Claim))
                        WHERE {ParkedBy} AND TRY_CAST(JSON_VALUE(p.[Message], '$.p.period') AS int) <= @restoreThrough) THEN 'parked'
                    END;
            IF @ok = 1 AND @reason IS NULL AND (@personWaitMs > 0 OR @systemWaitMs > 0 OR @startedWaitMs > 0)
            BEGIN
                SELECT TOP (1) @reason = CASE WHEN {PersonWaiter} THEN 'person' ELSE 'system' END,
                       @waiter = f.JobId, @waitedMs = DATEDIFF_BIG(millisecond, f.AvailableAt, @now)
                FROM itg.JobProgress AS f WITH (INDEX(IX_JobProgress_Claim))
                WHERE f.Lane = @lane AND f.Lane IS NOT NULL AND f.[State] = 'Queued' AND f.AvailableAt <= @now
                  AND ISNULL(f.TargetKey, N'') <> ISNULL(@target, N'')
                  AND f.FanOutParentJobId IS NULL
                  -- A press goes first in the claim, so it would get its slot straight back from anybody but another press.
                  AND (@press = 0 OR (f.CreatedByUserId IS NOT NULL
                       AND ISNULL(CASE WHEN ISJSON(f.Payload) = 1 THEN JSON_VALUE(f.Payload, '$.foreignOwnerPass') END, N'false') <> N'true'))
                  AND ((@systemWaitMs > 0 AND f.AvailableAt <= DATEADD(millisecond, -@systemWaitMs, @now)
                        AND CASE WHEN ISJSON(f.Payload) = 1 THEN JSON_VALUE(f.Payload, '$.chainAfter') END IS NULL)
                       -- A system chain between its steps has a longer patience, or the chains would stop each other every month.
                       OR (@startedWaitMs > 0 AND f.AvailableAt <= DATEADD(millisecond, -@startedWaitMs, @now)
                           AND CASE WHEN ISJSON(f.Payload) = 1 THEN JSON_VALUE(f.Payload, '$.chainAfter') END IS NOT NULL)
                       OR (@personWaitMs > 0 AND f.AvailableAt <= DATEADD(millisecond, -@personWaitMs, @now) AND {PersonWaiter}))
                  AND (f.DocumentId IS NULL OR f.DocumentId <= 0 OR f.DocumentId = @doc OR NOT EXISTS (
                      SELECT 1 FROM itg.JobProgress AS r WITH (INDEX(IX_JobProgress_Document_Active))
                      WHERE r.DocumentId = f.DocumentId AND r.DocumentId IS NOT NULL AND r.[State] = 'Running'
                        AND r.Lane IN (@lane, @editLane)))
                ORDER BY f.AvailableAt;

                -- The chain keeps its FIFO place on a continuation (review H2); a fairness yield gives it up, or the claim
                -- would take this press again ahead of the waiter it yields to.
                IF @reason IS NOT NULL
                    UPDATE itg.JobProgress SET AvailableAt = @now {OwnedBy};
            END
            IF @ok = 1 AND @reason IS NULL AND @budgetSpent = 1
                SET @reason = 'budget';
            IF @reason IS NOT NULL
                SET @ok = 0;
            IF @ok = 1
                UPDATE itg.JobProgress SET Payload = @nextPayload, UpdatedAt = @shown, HeartbeatAt = @shown {OwnedBy};
            COMMIT TRANSACTION;
            SELECT @ok, @reason, @waiter, @waitedMs;
            """,
            p =>
            {
                BindClaim(p, claim);
                BindPark(p);
                p.Add("@restoreThrough", SqlDbType.Int).Value = stepPeriod;
                p.Add("@nextPayload", SqlDbType.NVarChar, -1).Value = payloadJson;
                p.Add("@editLane", SqlDbType.VarChar, JobLanes.MaxLength).Value = JobLanes.Interactive;
                p.Add("@personWaitMs", SqlDbType.Int).Value = WaitMs(rule.PersonAfter);
                p.Add("@systemWaitMs", SqlDbType.Int).Value = WaitMs(rule.SystemAfter);
                p.Add("@startedWaitMs", SqlDbType.Int).Value = WaitMs(rule.StartedSystemAfter);
                p.Add("@budgetSpent", SqlDbType.Bit).Value = rule.BudgetSpent;
                AddShown(p);
            },
            async r => await r.ReadAsync(ct).ConfigureAwait(false)
                ? new InPlaceDecision(
                    r.GetInt32(0) == 1, r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetInt64(3))
                : default,
            ct);

        static int WaitMs(TimeSpan wait) => (int)Math.Clamp(wait.TotalMilliseconds, 0, int.MaxValue);
    }

    /// <inheritdoc />
    public Task<int> SettleParkedAsync(JobClaimToken coverer, int periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(coverer);

        return RunAsync(
            SettleParkedSql + "\nSELECT COUNT(*) FROM @settled WHERE [State] = 'Succeeded';",
            p =>
            {
                BindClaim(p, coverer);
                BindPark(p);
                p.Add("@settlePeriod", SqlDbType.Int).Value = periodKey;
                AddShown(p);
            },
            async r => await r.ReadAsync(ct).ConfigureAwait(false) ? r.GetInt32(0) : 0,
            ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Читання без локу (RCSI): рішення «що покрито» ухвалює викликач, а безпеку дає <see cref="ParkCoveredAsync"/> —
    /// вона паркує лише рядки, що ДОСІ звичайні <c>Queued</c>. Запаркованих тут немає.
    /// </remarks>
    public Task<IReadOnlyList<QueuedDocumentJob>> ListQueuedForDocumentAsync(long documentId, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(documentId);

        return RunAsync(
            $"""
            SELECT TOP (@max) q.JobId, q.JobCode, q.Lane, q.TargetKey,
                   -- ✎ Огляд L4: тіло — лише задач перерахунку (рішення «що покрито»); задачі формул несуть комірки правки.
                   CASE WHEN q.Lane = @docLaneA THEN q.Payload END,
                   DATEDIFF_BIG(millisecond, SYSUTCDATETIME(), q.AvailableAt)
            FROM itg.JobProgress AS q WITH (INDEX(IX_JobProgress_Document_Active))
            WHERE q.DocumentId = @doc AND q.DocumentId IS NOT NULL AND q.[State] = 'Queued'
              AND q.Lane IN (@docLaneA, @docLaneB) AND q.AvailableAt <> {ParkedAt}
            ORDER BY q.AvailableAt, q.EnqueueSeq, q.JobId;
            """,
            p =>
            {
                p.Add("@doc", SqlDbType.BigInt).Value = documentId;
                p.Add("@docLaneA", SqlDbType.VarChar, JobLanes.MaxLength).Value = JobLanes.Recalc;
                p.Add("@docLaneB", SqlDbType.VarChar, JobLanes.MaxLength).Value = JobLanes.Interactive;
                p.Add("@max", SqlDbType.Int).Value = MaxQueuedPerDocument;
            },
            async r =>
            {
                var rows = new List<QueuedDocumentJob>();
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    rows.Add(new QueuedDocumentJob(
                        r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                        r.IsDBNull(4) ? null : r.GetString(4), TimeSpan.FromMilliseconds(Math.Max(0L, r.GetInt64(5)))));
                }

                return (IReadOnlyList<QueuedDocumentJob>)rows;
            },
            ct);
    }

    /// <summary>Стеля переліку <see cref="ListQueuedForDocumentAsync"/>: на один документ живих задач — одиниці.</summary>
    private const int MaxQueuedPerDocument = 500;

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Безпечно лише ДО першого читання входів покривної: рядок, видимий тут, закомічений — отже закомічена й зміна,
    /// що його поставила (постановка — у транзакції зміни), і покривна її прочитає. Постановка, що зіллється в рядок
    /// ПІСЛЯ паркування, «розпарковує» його (<c>EnqueueSql</c>) — вона новіша за читання покривної. Злиття, що триває
    /// (рядок під X-локом незакоміченої транзакції), UPDATE тут чекає — і паркує вже після його коміту.
    /// <para>
    /// ⚠ Паркує лише покривна з ЖИВОЮ орендою: інакше кінця, що вирішить долю запаркованих, не буде.
    /// </para>
    /// </remarks>
    public Task<IReadOnlyList<string>> ParkCoveredAsync(
        JobClaimToken coverer, IReadOnlyCollection<CoveredJob> covered, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(coverer);
        ArgumentNullException.ThrowIfNull(covered);
        if (covered.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        var rows = System.Text.Json.JsonSerializer.Serialize(covered.Select(c => new
        {
            id = c.JobId,
            payload = c.PayloadJson,
            m = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                IJobQueue.ParkedMessageKey, ParkedParams(coverer.JobId, c))),
        }));

        return RunAsync(
            $"""
            UPDATE q SET AvailableAt = {ParkedAt}, UpdatedAt = @shown,
                -- ✎ Огляд L8: колишнє місце в FIFO — у конверті, повернення його відновлює.
                [Message] = JSON_MODIFY(j.m, '$.p.at', CONVERT(nvarchar(30), q.AvailableAt, 126))
            OUTPUT inserted.JobId
            FROM OPENJSON(@rows) WITH (id nvarchar(100) '$.id', m nvarchar(400) '$.m', payload nvarchar(max) '$.payload') AS j
            -- ✎ Огляд L5: лише пошук за ключем рядка — без скану таблиці з U-локами.
            INNER LOOP JOIN itg.JobProgress AS q WITH (FORCESEEK) ON q.JobId = j.id
            WHERE q.Lane = @parkLane AND q.Lane IS NOT NULL AND q.[State] = 'Queued' AND q.AvailableAt <> {ParkedAt}
              AND q.JobId <> @id
              -- Review H1: the decision was made on this body; a change merged since then (or committed while this statement
              -- waited for the row) may have added a month the covering job has already passed.
              AND (j.payload IS NULL OR q.Payload COLLATE Latin1_General_100_BIN2 = j.payload COLLATE Latin1_General_100_BIN2)
              AND EXISTS (SELECT 1 FROM itg.JobProgress AS c WHERE c.JobId = @id AND c.ClaimToken = @token AND c.[State] = 'Running');
            """,
            p =>
            {
                BindClaim(p, coverer);
                BindPark(p);
                p.Add("@rows", SqlDbType.NVarChar, -1).Value = rows;
                AddShown(p);
            },
            async r =>
            {
                var parked = new List<string>();
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    parked.Add(r.GetString(0));
                }

                return (IReadOnlyList<string>)parked;
            },
            ct);
    }

    /// <summary>Parameters of the parked envelope; the months of a job of several months - <c>,202603,202605,</c> (<see cref="SettleParkedSql"/>).</summary>
    private static Dictionary<string, string> ParkedParams(string covererJobId, CoveredJob covered)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["jobId"] = covererJobId,
            ["period"] = covered.PeriodKey.ToString(CultureInfo.InvariantCulture),
        };
        if (covered.Months is { Count: > 0 } months)
        {
            values["months"] = $",{string.Join(',', months.Distinct().Order().Select(m => m.ToString(CultureInfo.InvariantCulture)))},";
        }

        return values;
    }

    /// <inheritdoc />
    public Task<int> UnparkAsync(JobClaimToken coverer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(coverer);

        return RunAsync(
            RestoreParkedSql + "\nSELECT @@ROWCOUNT;",
            p =>
            {
                p.Add("@id", SqlDbType.NVarChar, 100).Value = coverer.JobId;
                BindPark(p);
                AddShown(p);
            },
            async r => await r.ReadAsync(ct).ConfigureAwait(false) ? r.GetInt32(0) : 0,
            ct);
    }

    /// <inheritdoc />
    public Task<CancelOutcome> RequestCancelAsync(string jobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        // Один UPDATE: Queued → Cancelled одразу, Running → позначка; гонки
        // «Queued стала Running між двома запитами» немає.
        return RunAsync(
            $"""
            DECLARE @before TABLE ([State] nvarchar(32));
            UPDATE itg.JobProgress
            SET [State] = CASE WHEN [State] = 'Queued' THEN 'Cancelled' ELSE [State] END,
                CancelRequestedAt = CASE WHEN [State] = 'Running'
                    THEN ISNULL(CancelRequestedAt, SYSUTCDATETIME()) ELSE CancelRequestedAt END,
                UpdatedAt = @shown
            OUTPUT deleted.[State] INTO @before
            WHERE JobId = @id AND Lane IS NOT NULL AND [State] IN ('Queued', 'Running');
            -- PSS-04/06: ланцюжок, скасований між кроками, — запарковані ним на пізніші періоди знову в черзі одразу.
            IF EXISTS (SELECT 1 FROM @before WHERE [State] = 'Queued')
            BEGIN
                {RestoreParkedSql}
            END
            SELECT CASE
                WHEN EXISTS (SELECT 1 FROM @before WHERE [State] = 'Queued') THEN 1
                WHEN EXISTS (SELECT 1 FROM @before) THEN 2
                WHEN EXISTS (SELECT 1 FROM itg.JobProgress WHERE JobId = @id AND Lane IS NOT NULL) THEN 3
                ELSE 0 END;
            """,
            p =>
            {
                p.Add("@id", SqlDbType.NVarChar, 100).Value = jobId;
                BindPark(p);
                AddShown(p);
            },
            async r =>
            {
                await r.ReadAsync(ct).ConfigureAwait(false);
                return r.GetInt32(0) switch
                {
                    1 => CancelOutcome.Cancelled,
                    2 => CancelOutcome.CancelRequested,
                    3 => CancelOutcome.AlreadyFinished,
                    _ => CancelOutcome.NotFound,
                };
            },
            ct);
    }

    /// <inheritdoc />
    public Task<string?> FindQueuedByTargetAsync(string targetKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetKey);

        // Підказка індексу й `TargetKey IS NOT NULL` — як у EnqueueSql: діапазон лише ключа цілі.
        return RunAsync<string?>(
            """
            SELECT q.JobId
            FROM itg.JobProgress AS q WITH (INDEX(UX_JobProgress_Target_Queued))
            WHERE q.TargetKey = @target AND q.TargetKey IS NOT NULL AND q.[State] = 'Queued' AND q.Lane IS NOT NULL;
            """,
            p => p.Add("@target", SqlDbType.NVarChar, JobProgress.MaxTargetKeyLength).Value = targetKey,
            async r => await r.ReadAsync(ct).ConfigureAwait(false) ? r.GetString(0) : null,
            ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ integ-pi-sync-b71 (AC-3; огляд L MED): два ОКРЕМІ запити за фільтрованими індексами цілі — спершу <c>Queued</c>, потім
    /// <c>Running</c>. Задача стає виконуваною лише з черги, тож перехід Queued → Running між запитами не губить її: перший запит
    /// бачить її в черзі, або другий — уже виконуваною (один запит з UNION ALL двох індексів такої гарантії не дає).
    /// </remarks>
    public async Task<string?> FindActiveByTargetAsync(string targetKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetKey);

        return await FindQueuedByTargetAsync(targetKey, ct).ConfigureAwait(false)
            ?? await RunAsync<string?>(
                """
                SELECT r.JobId
                FROM itg.JobProgress AS r WITH (INDEX(UX_JobProgress_Target_Running))
                WHERE r.TargetKey = @target AND r.TargetKey IS NOT NULL AND r.[State] = 'Running' AND r.Lane IS NOT NULL;
                """,
                p => p.Add("@target", SqlDbType.NVarChar, JobProgress.MaxTargetKeyLength).Value = targetKey,
                async r => await r.ReadAsync(ct).ConfigureAwait(false) ? r.GetString(0) : null,
                ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ PERF-06b (<c>D-572</c>): той самий відбір, що <see cref="FindQueuedByTargetAsync"/>, на перелік цілей (JSON-параметр,
    /// як <c>OPENJSON</c> в інших місцях черги) — одне звернення замість звернення на ціль.
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, string>> FindQueuedByTargetsAsync(
        IReadOnlyCollection<string> targetKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targetKeys);
        if (targetKeys.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var json = System.Text.Json.JsonSerializer.Serialize(targetKeys.Distinct(StringComparer.Ordinal));
        return await RunAsync<IReadOnlyDictionary<string, string>>(
            """
            SELECT q.TargetKey, q.JobId
            FROM itg.JobProgress AS q WITH (INDEX(UX_JobProgress_Target_Queued))
            WHERE q.TargetKey IN (SELECT CAST(t.[value] AS nvarchar(200)) FROM OPENJSON(@targets) AS t)
              AND q.TargetKey IS NOT NULL AND q.[State] = 'Queued' AND q.Lane IS NOT NULL;
            """,
            p => p.Add("@targets", SqlDbType.NVarChar, -1).Value = json,
            async r =>
            {
                var found = new Dictionary<string, string>(StringComparer.Ordinal);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    found[r.GetString(0)] = r.GetString(1);
                }

                return found;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Скасована несе конверт <see cref="IJobQueue.CoveredByMessageKey"/> з <c>JobId</c> покривної — як поглинута
    /// ретраєм несе <c>jobs.absorbedBy</c>: у переліку задач видно ЧОМУ «скасовано», а не голий стан, схожий на дію людини.
    /// </remarks>
    public Task<bool> CancelQueuedByTargetAsync(string targetKey, string? coveredByJobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetKey);

        var covered = coveredByJobId is { Length: > 0 } id
            ? JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                IJobQueue.CoveredByMessageKey, new Dictionary<string, string>(StringComparer.Ordinal) { ["jobId"] = id }))
            : null;

        // Один UPDATE лише по Queued: гонки «стала Running між двома запитами» немає, виконувана не чіпається.
        // The target and the row come first, in the order of the enqueue; the update alone would take the entry in the index before the row.
        return RunAsync(
            "BEGIN TRANSACTION;\n" + LockWaitingOfTargetSql + "\n" + """
            UPDATE q SET [State] = 'Cancelled', LeaseUntil = NULL, UpdatedAt = @shown, [Message] = ISNULL(@covered, q.[Message])
            OUTPUT 1
            FROM itg.JobProgress AS q WITH (INDEX(UX_JobProgress_Target_Queued))
            WHERE q.TargetKey = @target AND q.TargetKey IS NOT NULL AND q.[State] = 'Queued' AND q.Lane IS NOT NULL;
            COMMIT TRANSACTION;
            """,
            p =>
            {
                p.Add("@target", SqlDbType.NVarChar, JobProgress.MaxTargetKeyLength).Value = targetKey;
                p.Add("@covered", SqlDbType.NVarChar, JobProgressMessageCodec.MaxEncodedLength).Value = Db(covered);
                AddShown(p);
            },
            r => r.ReadAsync(ct),
            ct);
    }

    /// <inheritdoc />
    public Task<bool> IsCancelRequestedAsync(string jobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        return RunAsync(
            """
            SELECT CASE WHEN CancelRequestedAt IS NOT NULL OR [State] = 'Cancelled' THEN 1 ELSE 0 END
            FROM itg.JobProgress WHERE JobId = @id AND Lane IS NOT NULL;
            """,
            p => p.Add("@id", SqlDbType.NVarChar, 100).Value = jobId,
            async r => await r.ReadAsync(ct).ConfigureAwait(false) && r.GetInt32(0) == 1,
            ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ На ціль уже стоїть інша <c>Queued</c> — перезапуск зайвий: вона візьме
    /// актуальний стан цілі. <c>UX_JobProgress_Target_Queued</c> відбиває
    /// перехід (2601), і метод повертає <see cref="JobRestartOutcome.CoveredBy"/> з
    /// ідентифікатором тієї, що чекає (L2-11), — а не «не рядок черги». Якщо вона вже стартувала —
    /// називає виконувану; якщо завершилась — повторює перезапуск.
    /// </remarks>
    public async Task<JobRestartOutcome> RestartAsync(string jobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await RestartRowAsync(jobId, ct).ConfigureAwait(false)
                    ? JobRestartOutcome.Restarted
                    : JobRestartOutcome.NotQueueRow;
            }
            catch (SqlException ex) when (IsDuplicateKey(ex) && attempt < 3)
            {
                if (await FindCoveringJobIdAsync(jobId, ct).ConfigureAwait(false) is { } covering)
                {
                    return JobRestartOutcome.CoveredBy(covering);
                }

                // ⛔ L2-11: та, що чекала, встигла завершитися між відмовою і читанням — слот цілі
                // вільний, перезапуск знову доречний. Порожній ідентифікатор у 409 не віддаємо.
            }
        }
    }

    /// <inheritdoc />
    public Task<string?> FindPayloadAsync(string jobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        return RunAsync(
            "SELECT Payload FROM itg.JobProgress WHERE JobId = @id AND Lane IS NOT NULL;",
            p => p.Add("@id", SqlDbType.NVarChar, 100).Value = jobId,
            async r => await r.ReadAsync(ct).ConfigureAwait(false) && !r.IsDBNull(0) ? r.GetString(0) : null,
            ct);
    }

    /// <summary>
    /// Задача, що вже виконує роботу цілі <paramref name="jobId"/> (L2-11): <c>Queued</c> спершу,
    /// інакше <c>Running</c> — та, що чекала, могла встигнути стартувати між відмовою перезапуску й читанням.
    /// </summary>
    /// <returns><c>null</c> — ні <c>Queued</c>, ні <c>Running</c> на ціль немає.</returns>
    internal Task<string?> FindCoveringJobIdAsync(string jobId, CancellationToken ct)
        => RunAsync(
            """
            SELECT TOP (1) q.JobId
            FROM itg.JobProgress f
            JOIN itg.JobProgress q ON q.TargetKey = f.TargetKey AND q.[State] IN ('Queued', 'Running') AND q.JobId <> f.JobId
            WHERE f.JobId = @id AND f.TargetKey IS NOT NULL
            ORDER BY CASE WHEN q.[State] = 'Queued' THEN 0 ELSE 1 END, q.UpdatedAt DESC;
            """,
            p => p.Add("@id", SqlDbType.NVarChar, 100).Value = jobId,
            async r => await r.ReadAsync(ct).ConfigureAwait(false) ? r.GetString(0) : null,
            ct);

    private Task<bool> RestartRowAsync(string jobId, CancellationToken ct)
    {
        return RunAsync(
            """
            UPDATE itg.JobProgress
            SET [State] = 'Queued', Attempt = 0, ReclaimCount = 0, AvailableAt = SYSUTCDATETIME(),
                ClaimToken = NULL, LeaseUntil = NULL, CancelRequestedAt = NULL, [Percent] = 0,
                [Message] = NULL, Error = NULL, ErrorDetails = NULL, ErrorCode = NULL, UpdatedAt = @shown, HeartbeatAt = @shown,
                -- Нова серія — і новий відлік стелі відкладень (борг O1).
                -- ✎ Огляд L1: і поля ланцюжка (PSS-04) — перезапуск рахує всі періоди заново.
                Payload = CASE WHEN ISJSON(Payload) = 1 AND LEFT(LTRIM(Payload), 1) = NCHAR(123)
                               THEN <<RESETPAYLOAD>> ELSE Payload END
            OUTPUT 1
            WHERE JobId = @id AND Lane IS NOT NULL AND [State] IN ('Failed', 'Cancelled');
            """.Replace(
                "<<RESETPAYLOAD>>",
                ChainReset($"JSON_MODIFY(Payload, '{SincePath}', NULL)"),
                StringComparison.Ordinal),
            p =>
            {
                p.Add("@id", SqlDbType.NVarChar, 100).Value = jobId;
                AddShown(p);
            },
            r => r.ReadAsync(ct),
            ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Просту прострочену оренду сам переклеймить <see cref="ClaimAsync"/>;
    /// тут лише ті, кого claim не бере: отруйна (<c>ReclaimCount</c> ≥ межі) →
    /// <c>Failed</c> з конвертом <c>jobs.leaseLostTooOften</c>, і та, яку просили
    /// скасувати, → <c>Cancelled</c>.
    /// </remarks>
    public async Task<int> ExpireAsync(int maxReclaims, CancellationToken ct)
        => (await ExpireEndedAsync(maxReclaims, ct).ConfigureAwait(false)).Count;

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ExpireEndedAsync(int maxReclaims, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxReclaims);

        var poisoned = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            "jobs.leaseLostTooOften",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["reclaims"] = maxReclaims.ToString(CultureInfo.InvariantCulture),
            }));

        return RunAsync(
            $"""
            DECLARE @ended TABLE (JobId nvarchar(100) NOT NULL);
            UPDATE itg.JobProgress WITH (ROWLOCK, READPAST)
            SET [State] = 'Failed', [Message] = @poisoned, LeaseUntil = NULL, UpdatedAt = @shown
            OUTPUT inserted.JobId INTO @ended
            WHERE Lane IS NOT NULL AND [State] = 'Running' AND LeaseUntil < CAST(SYSUTCDATETIME() AS datetime2(3))
              AND CancelRequestedAt IS NULL AND ISNULL(ReclaimCount, 0) >= @max;
            UPDATE itg.JobProgress WITH (ROWLOCK, READPAST)
            SET [State] = 'Cancelled', LeaseUntil = NULL, UpdatedAt = @shown
            OUTPUT inserted.JobId INTO @ended
            WHERE Lane IS NOT NULL AND [State] = 'Running' AND LeaseUntil < CAST(SYSUTCDATETIME() AS datetime2(3))
              AND CancelRequestedAt IS NOT NULL;
            -- PSS-06: запарковані задачею, якої більше немає серед живих (щойно закрита вище, збій між її кінцем і
            -- долею запаркованих, ручна правка) — знову в черзі. Живу не чіпаємо: Running вирішить сам, Queued — ланцюжок
            -- між кроками (PSS-04), запарковані ним на пізніші періоди чекають його.
            UPDATE p
            SET AvailableAt = ISNULL({ParkedOriginalAt}, SYSUTCDATETIME()), [Message] = NULL, UpdatedAt = @shown
            FROM itg.JobProgress AS p WITH (ROWLOCK, READPAST, INDEX(IX_JobProgress_Claim))
            WHERE p.Lane = @parkLane AND p.Lane IS NOT NULL AND p.[State] = 'Queued' AND p.AvailableAt = {ParkedAt}
              AND JSON_VALUE(p.[Message], '$.k') = @parkKey
              AND NOT EXISTS (
                  SELECT 1 FROM itg.JobProgress AS c
                  WHERE c.JobId = JSON_VALUE(p.[Message], '$.p.jobId') AND c.[State] IN ('Running', 'Queued'));
            SELECT JobId FROM @ended;
            """,
            p =>
            {
                p.Add("@max", SqlDbType.Int).Value = maxReclaims;
                p.Add("@poisoned", SqlDbType.NVarChar, JobProgressMessageCodec.MaxEncodedLength).Value = poisoned;
                BindPark(p);
                AddShown(p);
            },
            async r =>
            {
                var ended = new List<string>();
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    ended.Add(r.GetString(0));
                }

                return (IReadOnlyList<string>)ended;
            },
            ct);
    }

    /// <summary>Що зробити з рядками, запаркованими задачею, коли вона переходить у кінцевий стан (PSS-06).</summary>
    private enum ParkedOutcome
    {
        /// <summary>Не чіпати (fencing).</summary>
        None = 0,

        /// <summary>Роботу зроблено — <c>Succeeded</c>.</summary>
        Settle = 1,

        /// <summary>Роботу не зроблено — знову в черзі.</summary>
        Restore = 2,
    }

    /// <summary>
    /// ✎ Статистика продуктивності: завершений запуск (щойно закритий цим пакетом рядок) — в історію
    /// <c>itg.JobRunHistory</c>, тією самою транзакцією, що й перехід стану. Той самий набір полів, що пише
    /// <c>JobProgressStore.FinishAsync</c> для дзеркал Quartz.
    /// </summary>
    private const string RecordRunSql =
        """
        INSERT INTO itg.JobRunHistory
            (JobId, JobCode, [State], StartedAt, FinishedAt, CreatedAt, Attempt, CreatedByUserId, DocumentId, TargetKey)
        SELECT JobId, JobCode, [State], StartedAt, UpdatedAt, CreatedAt, Attempt, CreatedByUserId, DocumentId, TargetKey
        FROM itg.JobProgress WHERE JobId = @id;
        """;

    private Task<bool> OwnedActionAsync(
        string update, JobClaimToken claim, Action<SqlParameterCollection>? bind, CancellationToken ct,
        ParkedOutcome parked = ParkedOutcome.None, bool recordRun = false)
    {
        ArgumentNullException.ThrowIfNull(claim);

        if (recordRun && parked == ParkedOutcome.None)
        {
            throw new InvalidOperationException("Run history is written only in a transactional batch (parked != None).");
        }

        if (parked == ParkedOutcome.None)
        {
            return RunAsync(
                $"{update}\nOUTPUT 1\n{OwnedBy};",
                p =>
                {
                    BindClaim(p, claim);
                    AddShown(p);
                    bind?.Invoke(p);
                },
                r => r.ReadAsync(ct),
                ct);
        }

        // ⛔ PSS-06: перехід власника і доля запаркованих — ОДНІЄЮ транзакцією: збій між ними лишив би запарковані
        // назавжди (claim їх не бере) або закрив би їх, хоча роботу не зроблено. І лише якщо оренда ще наша.
        return RunAsync(
            $"""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @owned TABLE (x int NOT NULL);
            {update}
            OUTPUT 1 INTO @owned
            {OwnedBy};
            IF EXISTS (SELECT 1 FROM @owned)
            BEGIN
                {RestoreParkedSql}
                {(recordRun ? RecordRunSql : string.Empty)}
            END
            COMMIT TRANSACTION;
            SELECT COUNT(*) FROM @owned;
            """,
            p =>
            {
                BindClaim(p, claim);
                AddShown(p);
                BindPark(p);
                bind?.Invoke(p);
            },
            async r => await r.ReadAsync(ct).ConfigureAwait(false) && r.GetInt32(0) > 0,
            ct);
    }

    /// <summary>Параметри відбору запаркованих (<see cref="ParkedBy"/>).</summary>
    private static void BindPark(SqlParameterCollection p)
    {
        p.Add("@parkLane", SqlDbType.VarChar, JobLanes.MaxLength).Value = JobLanes.Recalc;
        p.Add("@parkKey", SqlDbType.NVarChar, 100).Value = IJobQueue.ParkedMessageKey;
    }

    /// <summary>✎ CALC-ENGINE-PERF (крок 3): скільки claim тримають з'єднання відкритим з уже виставленими опціями сесії.</summary>
    private int sessionPins;

    /// <summary>
    /// ✎ CALC-ENGINE-PERF (крок 3): відкриває з'єднання контексту на кілька запитів поспіль і раз шле опції сесії. EF рахує
    /// відкриття, тож <see cref="RunAsync{T}"/> усередині не закриває з'єднання; опції живуть, доки воно відкрите.
    /// </summary>
    private async Task PinSessionAsync(CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            if (sessionPins == 0)
            {
                await SetSessionOptionsAsync(
                        (SqlConnection)db.Database.GetDbConnection(),
                        (SqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction(),
                        ct)
                    .ConfigureAwait(false);
            }

            sessionPins++;
        }
        catch
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task UnpinSessionAsync()
    {
        sessionPins--;
        await db.Database.CloseConnectionAsync().ConfigureAwait(false);
    }

    private static async Task SetSessionOptionsAsync(SqlConnection connection, SqlTransaction? transaction, CancellationToken ct)
    {
        await using var options = connection.CreateCommand();
        options.Transaction = transaction;
        options.CommandText = SessionOptions;
        await options.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Виконує пакет на з'єднанні контексту в його поточній транзакції.</summary>
    private async Task<T> RunAsync<T>(
        string sql, Action<SqlParameterCollection> bind, Func<SqlDataReader, Task<T>> read, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);

        try
        {
            var connection = (SqlConnection)db.Database.GetDbConnection();
            var transaction = (SqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();

            // ⚠ Окремим пакетом БЕЗ параметрів, а не префіксом запиту: запит з
            // параметрами йде через sp_executesql, і SET ANSI_NULLS усередині
            // нього не діє на вже скомпільований DML (перевірено: 1934 на UPDATE).
            // Пакет без параметрів ставить опції сесії до кінця з'єднання.
            // ✎ CALC-ENGINE-PERF (крок 3): у claim з'єднання тримається відкритим, і пакет уже пішов (PinSessionAsync).
            if (sessionPins == 0)
            {
                await SetSessionOptionsAsync(connection, transaction, ct).ConfigureAwait(false);
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            bind(command.Parameters);

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var result = await read(reader).ConfigureAwait(false);

            // Дочитати решту: помилка пізнішого оператора пакета інакше загубилася б.
            while (await reader.NextResultAsync(ct).ConfigureAwait(false))
            {
            }

            return result;
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Захоплення вимагає RCSI бази: перевіряється до першого claim, раз на
    /// процес для кожної бази (сервер + ім'я).
    /// </summary>
    /// <remarks>
    /// ⛔ <c>NOT EXISTS</c> на <c>Running</c> тієї ж цілі в <see cref="ClaimQueuedSql"/>
    /// іде БЕЗ <c>READPAST</c> (правка А) і розраховує, що рядок під чужим
    /// локом читається останньою закоміченою версією. Без RCSI той самий запит
    /// чекає на лок — хости стають у чергу один за одним, і черга, що «працює»,
    /// насправді серіалізована. Тому OFF — відмова з поясненням, а не мовчазна
    /// деградація; постановку (<see cref="EnqueueAsync"/>) це не блокує.
    ///
    /// ⚠ <see cref="Startup.SqlCapabilitiesProbe"/> читає те саме, але заповнюється
    /// лише стартом Api і лише для бази з конфігурації — черзі він недоступний
    /// (конструктор без <c>ISqlCapabilities</c>, воркер і тести без старту).
    /// Кешується лише ON: після <c>06-rcsi.sql</c> перезапуск процесу не потрібен.
    /// </remarks>
    private async Task EnsureRcsiAsync(CancellationToken ct)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        var key = $"{connection.DataSource}|{connection.Database}";
        if (RcsiConfirmed.ContainsKey(key))
        {
            return;
        }

        var (database, on) = await RunAsync(
            "SELECT DB_NAME(), CAST(is_read_committed_snapshot_on AS int) FROM sys.databases WHERE name = DB_NAME();",
            _ => { },
            async r => await r.ReadAsync(ct).ConfigureAwait(false)
                ? (r.GetString(0), !r.IsDBNull(1) && r.GetInt32(1) == 1)
                : (connection.Database, false),
            ct).ConfigureAwait(false);

        if (!on)
        {
            throw new InvalidOperationException(
                $"The job queue does not claim jobs: READ_COMMITTED_SNAPSHOT (RCSI) is off in database '{database}'. " +
                "Claim reads Running rows of the same target without READPAST and without RCSI blocks on foreign leases - " +
                "hosts would run jobs one by one. Enable RCSI with the script " +
                "src/Ecr.Infrastructure/Persistence/Sql/06-rcsi.sql (in a maintenance window: it drops sessions).");
        }

        RcsiConfirmed.TryAdd(key, 0);
    }

    private void AddShown(SqlParameterCollection p)
        => p.Add("@shown", SqlDbType.DateTime2).Value = clock.UtcNow;

    /// <summary>«Зараз» стелі відкладень за <see cref="IClock"/> — той самий годинник, яким <c>JobWorker</c> міряє стелю.</summary>
    private void BindDeferral(SqlParameterCollection p)
        => p.Add("@now", SqlDbType.NVarChar, 40).Value = clock.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>Параметри <see cref="MergeArraysSql"/>: чи задачі цього коду зливають масив.</summary>
    private static void BindMerge(SqlParameterCollection p, string jobCode)
    {
        p.Add("@mergeArray", SqlDbType.Bit).Value = JobPayloadMerge.ArrayPathOf(jobCode) is not null;
        p.Add("@maxPayload", SqlDbType.Int).Value = JobQueueLimits.MaxPayloadLength;
    }

    private static void BindClaim(SqlParameterCollection p, JobClaimToken claim)
    {
        p.Add("@id", SqlDbType.NVarChar, 100).Value = claim.JobId;
        p.Add("@token", SqlDbType.UniqueIdentifier).Value = claim.Token;
    }

    private static bool IsDuplicateKey(SqlException ex) => ex.Number is 2601 or 2627;

    private static object Db<T>(T? value) => value is null ? DBNull.Value : value;

    /// <summary>Коротке ім'я типу для читабельного JobId: лише літери й цифри, ≤ 60.</summary>
    private static string ShortCode(string jobCode)
    {
        var name = jobCode[(jobCode.LastIndexOf('.') + 1)..];
        var clean = new string(name.Where(char.IsAsciiLetterOrDigit).Take(60).ToArray());
        return clean.Length == 0 ? "job" : clean;
    }
}

/// <summary>
/// Задачі, чиє злиття на ціль ОБ'ЄДНУЄ масив payload, а не відкидає нову постановку
/// (O1, I2 ФВ-9.8) — спільне правило черги в базі (<see cref="DbJobQueue"/>) і Quartz
/// (<see cref="QuartzJobScheduler"/>).
/// </summary>
/// <remarks>
/// ⛔ Інкрементна задача формул несе НАСІННЯ каскаду — змінені комірки. Звичайне
/// злиття (payload визначається ціллю, нова постановка поглинається) загубило б
/// комірки другої правки, і формули від них не перерахувалися б. Повний прогін
/// документо-періоду на кожне злиття — теж ні: він пише всі обчислені комірки
/// (I2: 66 % ЦП SQL на такому записі), а на гарячому документі злиття —
/// постійний стан. Тому масив <c>cells</c> об'єднується; дублікати нешкідливі —
/// задача складає їх у множину (<c>DirtySet</c>).
/// </remarks>
internal static class JobPayloadMerge
{
    /// <summary>Код задачі з масивом злиття (поки що одна).</summary>
    public static readonly string MergeableJobCode =
        typeof(IFormulaRecalculationJob).FullName ?? nameof(IFormulaRecalculationJob);

    /// <summary>
    /// JSON-шлях масиву злиття для коду задачі; <c>null</c> — звичайне злиття. Черга в базі має цей шлях літералом у тексті
    /// (<c>DbJobQueue.MergeArraysSql</c>): другий шлях потребує там другої гілки.
    /// </summary>
    public static string? ArrayPathOf(string? jobCode)
        => string.Equals(jobCode, MergeableJobCode, StringComparison.Ordinal)
            ? FormulaRecalculationTarget.MergedArrayPath
            : null;

    /// <summary>
    /// Те саме злиття, що <c>DbJobQueue.MergeArraysSql</c>, у пам'яті (Quartz):
    /// масив <paramref name="path"/> (<c>$.властивість</c> кореня) доповнюється елементами
    /// з <paramref name="addJson"/>.
    /// </summary>
    /// <returns><c>null</c> — не зливається (немає масиву, чужа форма, понад межу payload).</returns>
    public static string? Merge(string baseJson, string addJson, string path) => Merge(baseJson, addJson, path, out _);

    /// <inheritdoc cref="Merge(string, string, string)"/>
    /// <param name="baseJson">Тіло задачі, що чекає.</param>
    /// <param name="addJson">Тіло нової постановки.</param>
    /// <param name="path">Шлях масиву злиття.</param>
    /// <param name="fresh">
    /// Злиття додало елементи, яких у масиві не було (Д-1 огляду O1) — тоді з тіла зняті
    /// <see cref="JobDeferral.PayloadProperty"/> і <see cref="JobDeferral.RequeuedProperty"/>,
    /// як у <c>DbJobQueue.EnqueueSql</c>.
    /// </param>
    public static string? Merge(string baseJson, string addJson, string path, out bool fresh)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        fresh = false;

        var property = path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : path;

        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(baseJson) is not System.Text.Json.Nodes.JsonObject target
                || target[property] is not System.Text.Json.Nodes.JsonArray into
                || System.Text.Json.Nodes.JsonNode.Parse(addJson) is not System.Text.Json.Nodes.JsonObject source
                || source[property] is not System.Text.Json.Nodes.JsonArray from)
            {
                return null;
            }

            var known = new HashSet<string>(
                into.Select(e => e?.ToJsonString() ?? "null"), StringComparer.Ordinal);

            foreach (var item in from.ToList())
            {
                fresh |= known.Add(item?.ToJsonString() ?? "null");
                from.Remove(item);
                into.Add(item);
            }

            if (fresh)
            {
                target.Remove(JobDeferral.PayloadProperty);
                target.Remove(JobDeferral.RequeuedProperty);
            }

            var merged = target.ToJsonString();

            return merged.Length > JobQueueLimits.MaxPayloadLength ? null : merged;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
