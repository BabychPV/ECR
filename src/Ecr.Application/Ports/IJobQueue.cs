// src/Ecr.Application/Ports/IJobQueue.cs
using Ecr.Domain.Entities.Integration;

namespace Ecr.Application.Ports;

/// <summary>
/// Черга фонових задач у базі (<c>MI-02</c>, <c>D14-01</c>, <c>D-206</c>, <c>D-208</c>):
/// джерело істини — рядок <c>itg.JobProgress</c> з <c>Lane IS NOT NULL</c>.
/// </summary>
/// <remarks>
/// ⛔ Рядки з <c>Lane IS NULL</c> — дзеркало Quartz (старий світ), черга їх не
/// бере й не чіпає. Обидва світи живуть в одній таблиці, доки перемикач
/// <c>Jobs:Queue:Mode</c> не переведе всі задачі (F1c).
///
/// ⚠ Усі моменти (<c>AvailableAt</c>, <c>LeaseUntil</c>) — за годинником СУБД
/// (<c>SYSUTCDATETIME()</c>), а не хоста: оренду порівнюють різні машини, і
/// розбіжність їхніх годинників інакше дала б дві «живі» оренди однієї задачі.
///
/// ⚠ Власник оренди — наявний <c>InstanceId</c>, окремої колонки
/// <c>ClaimedBy</c> немає (<c>D-208</c>; умова — після P3).
/// </remarks>
public interface IJobQueue
{
    /// <summary>
    /// Ставить задачу в ПОТОЧНІЙ транзакції <c>EcrDbContext</c>: відкат
    /// бізнес-зміни відкочує й постановку.
    /// </summary>
    /// <remarks>
    /// Наявна <c>Queued</c> на той самий <see cref="JobEnqueueRequest.TargetKey"/>
    /// поглинає постановку (<see cref="JobEnqueueOutcome.CoalescedIntoQueued"/>):
    /// той самий <c>JobId</c>, payload НЕ оновлюється, <c>AvailableAt</c> — MIN.
    /// Інваріант: payload задачі з ціллю визначається самою ціллю.
    /// <para>
    /// ⚠ Виняток (O1): код задачі з масивом злиття (<c>IFormulaRecalculationJob</c>,
    /// <see cref="FormulaRecalculationTarget.MergedArrayPath"/>) — масив нового
    /// payload дописується в наявну; не вміщається в <see cref="JobQueueLimits.MaxPayloadLength"/>
    /// — наявна відчіпляється від цілі (лишається в черзі як є), нова стає на ціль.
    /// Те саме злиття — в <see cref="RequeueAsync"/>, коли повернуту поглинає задача позаду.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentException">Лейн не з <see cref="JobLanes.All"/>.</exception>
    public Task<JobEnqueueResult> EnqueueAsync(JobEnqueueRequest request, CancellationToken ct);

    /// <summary>
    /// ✎ integ-calc-trigger-batch: <see cref="EnqueueAsync"/> для кожного запиту, у порядку <paramref name="requests"/>.
    /// </summary>
    /// <param name="requests">Запити постановки.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Результат кожної постановки в порядку запитів.</returns>
    /// <remarks>Типово — поштучно; <c>DbJobQueue</c> — одним пакетом SQL з тим самим текстом постановки на рядок.</remarks>
    public async Task<IReadOnlyList<JobEnqueueResult>> EnqueueManyAsync(
        IReadOnlyList<JobEnqueueRequest> requests, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requests);
        var results = new List<JobEnqueueResult>(requests.Count);
        foreach (var request in requests)
        {
            results.Add(await EnqueueAsync(request, ct).ConfigureAwait(false));
        }

        return results;
    }

    /// <summary>
    /// Бере одну задачу з лейнів: спершу прострочені <c>Running</c>
    /// (переклейм), далі <c>Queued</c>, лише якщо на ціль немає <c>Running</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Лейни перебираються в порядку <paramref name="lanes"/> (J1-04): пріоритет між лейнами —
    /// рішення викликача, а не черги.
    /// </remarks>
    /// <returns><c>null</c> — брати нічого (включно з 2601/2627 при переході в <c>Running</c>).</returns>
    public Task<ClaimedJob?> ClaimAsync(
        IReadOnlyCollection<string> lanes, string owner, TimeSpan lease, CancellationToken ct);

    /// <summary>
    /// ✎ L1b / D2 (<c>D-561</c>): той самий claim, але БЕЗ задач під межею дітей розкладу перерахунку (діти розкладу
    /// проєкту й системні залежні, поки розклад діє) — для ОСТАННЬОГО вільного місця виконавця.
    /// </summary>
    /// <remarks>
    /// Виконавець з кількома місцями не віддає дітям усі: ручний перерахунок, автоперерахунок і задачі інших лейнів
    /// (вплив довідника) обганяють дітей за рішенням D-561, а обігнати можна лише маючи вільне місце. Типова реалізація —
    /// звичайний claim (черги без межі дітей).
    /// </remarks>
    /// <returns><c>null</c> — брати нічого.</returns>
    public Task<ClaimedJob?> ClaimExceptFanOutAsync(
        IReadOnlyCollection<string> lanes, string owner, TimeSpan lease, CancellationToken ct)
        => ClaimAsync(lanes, owner, lease, ct);

    /// <summary><c>JobId</c> задачі, що ЧЕКАЄ (<c>Queued</c>) на ціль; <c>null</c> — такої немає (виконувана не рахується).</summary>
    /// <param name="targetKey">Ціль <c>{ТипМаркера}~{ціль}</c>.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>Типова реалізація — «немає» (черги без підтримки не зливають цілі між собою).</remarks>
    public Task<string?> FindQueuedByTargetAsync(string targetKey, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// ✎ integ-pi-sync-b71 (AC-3): <c>JobId</c> задачі на ціль, що чекає (<c>Queued</c>) або виконується (<c>Running</c>);
    /// та, що чекає, — першою. <c>null</c> — такої немає.
    /// </summary>
    /// <param name="targetKey">Ціль <c>{ТипМаркера}~{ціль}</c>.</param>
    /// <param name="ct">Скасування.</param>
    public Task<string?> FindActiveByTargetAsync(string targetKey, CancellationToken ct) => FindQueuedByTargetAsync(targetKey, ct);

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): те саме, що <see cref="FindQueuedByTargetAsync"/>, для кількох цілей одним зверненням: ціль → <c>JobId</c>
    /// задачі, що чекає (цілі без такої задачі в результаті немає).
    /// </summary>
    /// <param name="targetKeys">Цілі <c>{ТипМаркера}~{ціль}</c>.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>Типова реалізація — по одній ціллю (<see cref="FindQueuedByTargetAsync"/>).</remarks>
    public async Task<IReadOnlyDictionary<string, string>> FindQueuedByTargetsAsync(
        IReadOnlyCollection<string> targetKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targetKeys);
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var target in targetKeys.Distinct(StringComparer.Ordinal))
        {
            if (await FindQueuedByTargetAsync(target, ct).ConfigureAwait(false) is { } jobId)
            {
                found[target] = jobId;
            }
        }

        return found;
    }

    /// <summary>
    /// Скасовує задачу, що ЧЕКАЄ (<c>Queued</c>) на ціль, і НЕ чіпає виконувану (на відміну від
    /// <see cref="RequestCancelAsync"/>, який виконуваній ставить запит скасування).
    /// </summary>
    /// <param name="targetKey">Ціль <c>{ТипМаркера}~{ціль}</c>.</param>
    /// <param name="coveredByJobId">
    /// Задача, що виконає цю роботу з надлишком: її <c>JobId</c> іде в повідомлення скасованої
    /// (<see cref="CoveredByMessageKey"/>), щоб у переліку задач було видно ЧОМУ «скасовано», а не голий стан.
    /// </param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>true</c> — задачу скасовано.</returns>
    public Task<bool> CancelQueuedByTargetAsync(string targetKey, string? coveredByJobId, CancellationToken ct)
        => Task.FromResult(false);

    /// <summary>
    /// Ключ каталогу повідомлення задачі, скасованої <see cref="CancelQueuedByTargetAsync"/>: «покрито перерахунком
    /// разом із затвердженими (задача {jobId})».
    /// </summary>
    public const string CoveredByMessageKey = "jobs.coveredByApprovedRecalculation";

    /// <summary>
    /// ✎ PSS-06 (<c>D-561</c>): ключ каталогу повідомлення ЗАПАРКОВАНОЇ задачі (<see cref="ParkCoveredAsync"/>) — «її роботу
    /// виконує задача {jobId} (період {period})»; з ним вона й закривається <c>Succeeded</c>.
    /// </summary>
    public const string ParkedMessageKey = "jobs.coveredByRecalculation";

    /// <summary>
    /// ✎ PSS-04 (<c>D-561</c>): чи черга вміє продовжити задачу наступним кроком (<see cref="ContinueAsync"/>) і паркувати
    /// покриту роботу (<see cref="ParkCoveredAsync"/>). Типова реалізація — ні (Quartz у пам'яті).
    /// </summary>
    public bool SupportsContinuation => false;

    /// <summary>
    /// ✎ PSS-04 (<c>D-561</c>): крок задачі зроблено, вона продовжується НАСТУПНИМ кроком — той самий рядок
    /// (<c>JobId</c>) знову <c>Queued</c> з новим payload і на тому самому місці FIFO (огляд H2: рік документа — вглиб);
    /// лок документа й місце виконавця звільнено, межа тривалості діє на крок. Запарковані задачею на періоди до
    /// <paramref name="stepPeriod"/> включно, яких вона не закрила явно (<see cref="SettleParkedAsync"/>), — знову в черзі.
    /// </summary>
    /// <param name="claim">Оренда кроку.</param>
    /// <param name="payloadJson">Тіло наступного кроку.</param>
    /// <param name="delay">Відкласти наступний крок (нуль — лишити місце в FIFO).</param>
    /// <param name="stepPeriod">Період, який рахував цей крок (ключ періоду).</param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>false</c> — оренду втрачено (чи черга не вміє).</returns>
    public Task<bool> ContinueAsync(
        JobClaimToken claim, string payloadJson, TimeSpan delay, int stepPeriod, CancellationToken ct)
        => Task.FromResult(false);

    /// <summary>
    /// ✎ integ-recalc-whole-doc-onejob (PR5): the step is done and the SAME execution may run the next step without a queue
    /// transition (one claim, one job cache). Only if nothing is waiting for the job: no cancel request, no queued job on the
    /// same target (it would absorb the chain), no waiting cell edit of the document and no job parked by this one on a done
    /// period. Then the row keeps the claim and gets <paramref name="payloadJson"/> (a crash resumes from the next step).
    /// </summary>
    /// <param name="claim">The step's lease.</param>
    /// <param name="payloadJson">Body of the next step.</param>
    /// <param name="stepPeriod">The period this step computed.</param>
    /// <param name="rule">For whom of the other targets waiting in the lane the job gives up its slot.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Not <see cref="InPlaceDecision.Continues"/> — yield: continue through <see cref="ContinueAsync"/> as before.</returns>
    public Task<InPlaceDecision> TryContinueInPlaceAsync(
        JobClaimToken claim, string payloadJson, int stepPeriod, QueueYieldRule rule, CancellationToken ct)
        => Task.FromResult(default(InPlaceDecision));

    /// <summary>
    /// ✎ Огляд M1: покривна СПРАВДІ порахувала період <paramref name="periodKey"/> (і він уже актуальний) — запарковані
    /// нею на нього закриваються <c>Succeeded</c>. Решту запаркованих її кінець поверне в чергу.
    /// </summary>
    /// <param name="coverer">Оренда покривної (жива).</param>
    /// <param name="periodKey">Порахований період.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки закрито.</returns>
    public Task<int> SettleParkedAsync(JobClaimToken coverer, int periodKey, CancellationToken ct) => Task.FromResult(0);

    /// <summary>
    /// ✎ PSS-06: задачі документа, що ЧЕКАЮТЬ у лейнах із локом документа (<c>recalc</c>, <c>interactive</c>); запарковані
    /// не входять. Порядок — черги (FIFO).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<QueuedDocumentJob>> ListQueuedForDocumentAsync(long documentId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<QueuedDocumentJob>>([]);

    /// <summary>
    /// ✎ PSS-06 (<c>D-561</c>): «паркує» задачі, роботу яких виконає <paramref name="coverer"/> (той самий документ і
    /// період, обсяг не ширший): claim їх не бере; кінець покривної вирішує їхню долю — зроблено (<c>Succeeded</c>) чи
    /// ні (знову в черзі). Нова постановка на ціль запаркованої повертає її в чергу (вона новіша за читання покривної).
    /// </summary>
    /// <param name="coverer">Оренда покривної задачі (має бути живою).</param>
    /// <param name="covered">Кандидати; паркуються лише ті, що досі звичайні <c>Queued</c>.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Запарковані.</returns>
    /// <remarks>⛔ Кликати лише ДО першого читання входів покривної.</remarks>
    public Task<IReadOnlyList<string>> ParkCoveredAsync(
        JobClaimToken coverer, IReadOnlyCollection<CoveredJob> covered, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>✎ PSS-06: повертає в чергу всі задачі, запарковані <paramref name="coverer"/> (план кроку змінився).</summary>
    /// <param name="coverer">Оренда покривної.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки повернуто.</returns>
    public Task<int> UnparkAsync(JobClaimToken coverer, CancellationToken ct) => Task.FromResult(0);

    /// <summary>Подовжує оренду; заразом повідомляє про запит скасування.</summary>
    public Task<LeaseState> RenewAsync(JobClaimToken claim, TimeSpan lease, CancellationToken ct);

    /// <summary>
    /// Fencing видимості: у ВІДКРИТІЙ транзакції бере X-лок на рядок задачі за
    /// токеном і тримає його до коміту.
    /// </summary>
    /// <returns><c>false</c> — оренду втрачено; викликач відкочує транзакцію.</returns>
    public Task<bool> FenceAsync(JobClaimToken claim, CancellationToken ct);

    /// <summary>Завершує задачу успіхом; <c>false</c> — оренду втрачено.</summary>
    public Task<bool> CompleteAsync(JobClaimToken claim, CancellationToken ct);

    /// <summary>
    /// Завершує задачу провалом; <c>false</c> — оренду втрачено. <paramref name="details"/> - the whole reason when <paramref name="reason"/>
    /// had to leave something out (<see cref="IJobProgressStore.GetErrorDetailsAsync"/>).
    /// </summary>
    public Task<bool> FailAsync(JobClaimToken claim, string reason, string? errorCode, CancellationToken ct, string? details = null);

    /// <summary>
    /// Повертає задачу в чергу із затримкою (ретрай виконавця). Наявна
    /// <c>Queued</c> позаду на ту саму ціль поглинає її.
    /// </summary>
    public Task<bool> RequeueAsync(JobClaimToken claim, TimeSpan delay, CancellationToken ct);

    /// <summary>
    /// Відкладає задачу (O1): те саме, що <see cref="RequeueAsync"/>, але спроба НЕ
    /// рахується — <c>Attempt</c> повертається до значення до захоплення,
    /// <c>ReclaimCount</c> не змінюється.
    /// </summary>
    /// <remarks>
    /// ⚠ Для задачі, яка не почала роботу, бо ресурс зайнятий (лок документа
    /// перерахунку): вона звільняє слот виконавця замість чекати, і хоч скільки
    /// разів відкладеться — ретраїв не вичерпує.
    /// </remarks>
    /// <returns><c>false</c> — оренду втрачено.</returns>
    public Task<bool> DeferAsync(JobClaimToken claim, TimeSpan delay, CancellationToken ct);

    /// <summary>
    /// Повертає задачу в чергу без затримки при зупинці хоста: як
    /// <see cref="DeferAsync"/>, спроба НЕ рахується; відлік стелі відкладень не змінюється.
    /// </summary>
    /// <returns><c>false</c> — оренду втрачено.</returns>
    public Task<bool> ReleaseAsync(JobClaimToken claim, CancellationToken ct);

    /// <summary>Закриває задачу станом <c>Cancelled</c> після запиту скасування.</summary>
    public Task<bool> AcknowledgeCancelAsync(JobClaimToken claim, CancellationToken ct);

    /// <summary>Скасування: <c>Queued</c> — одразу, <c>Running</c> — позначкою для виконавця.</summary>
    public Task<CancelOutcome> RequestCancelAsync(string jobId, CancellationToken ct);

    /// <summary>Чи просили скасувати задачу.</summary>
    public Task<bool> IsCancelRequestedAsync(string jobId, CancellationToken ct);

    /// <summary>Ручний перезапуск завершеної задачі: нова серія спроб і переклеймів.</summary>
    /// <returns>
    /// Перезапущено; не рядок черги (задача Quartz); або відмова — на ту саму ціль уже
    /// стоїть інша <c>Queued</c>, яка й виконає роботу (L2-11).
    /// </returns>
    public Task<JobRestartOutcome> RestartAsync(string jobId, CancellationToken ct);

    /// <summary>✎ Аудит BL-4: payload рядка черги (JSON); <c>null</c> — не рядок черги (задача Quartz) або payload немає.</summary>
    /// <param name="jobId">Задача.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>Типова реалізація — «невідомо»: викликач (перезапуск) тоді вирішує закрито.</remarks>
    public Task<string?> FindPayloadAsync(string jobId, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// Закриває прострочені <c>Running</c>, яких <see cref="ClaimAsync"/> уже не
    /// переклеймить: вичерпала <paramref name="maxReclaims"/> — <c>Failed</c> з
    /// ключем причини (отруйна задача, правка Б «Аудиту»); просили скасувати —
    /// <c>Cancelled</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Просту прострочену оренду в <c>Queued</c> не повертає: її переклеймлює
    /// сам <see cref="ClaimAsync"/> (той самий <c>JobId</c>, <c>ReclaimCount</c> + 1).
    /// </remarks>
    /// <returns>Скільки рядків змінено.</returns>
    public Task<int> ExpireAsync(int maxReclaims, CancellationToken ct);

    /// <summary>
    /// Те саме, що <see cref="ExpireAsync"/>, але повертає <c>JobId</c> закритих рядків — щоб виконавець міг
    /// відреагувати на системне завершення задачі (B80 N5: провалена/скасована «залежні з затвердженими» повертає
    /// звичайний перерахунок залежних, який вона покривала).
    /// </summary>
    /// <param name="maxReclaims">Як у <see cref="ExpireAsync"/>.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Закриті задачі; типова реалізація — порожньо (черга без підтримки).</returns>
    public async Task<IReadOnlyList<string>> ExpireEndedAsync(int maxReclaims, CancellationToken ct)
    {
        await ExpireAsync(maxReclaims, ct).ConfigureAwait(false);
        return [];
    }
}

/// <summary>
/// Лейни черги — ФІКСОВАНІ константи. Рядковий літерал лейна поза цим класом
/// забороняє сторож <c>JobLaneTests</c>.
/// </summary>
public static class JobLanes
{
    /// <summary>Усе, що не має власного пулу виконавців.</summary>
    public const string Default = "default";

    /// <summary>Перерахунок (<c>IRecalculationJob</c>): окремий пул воркерів (<c>D-206</c>).</summary>
    public const string Recalc = "recalc";

    /// <summary>
    /// Задачі, на які чекає людина (перерахунок формул після правки комірок, P1-06): воркер Api бере цей
    /// лейн першим і тримає для нього власні місця понад спільні, тож довгі фонові задачі <see cref="Default"/>
    /// його не витісняють.
    /// </summary>
    public const string Interactive = "interactive";

    /// <summary>
    /// Експорт і імпорт Excel (<c>IExcelExportJob</c>, <c>IExcelImportJob</c>; AN-116): довгі задачі з власною
    /// межею одночасності (<c>Jobs:Excel:MaxConcurrency</c>). Воркер Api бере цей лейн ЛИШЕ окремим циклом, тож
    /// книги не займають ні спільних місць <see cref="Default"/>, ні резерву <see cref="Interactive"/>.
    /// </summary>
    public const string Excel = "excel";

    /// <summary>Межа стовпця <c>itg.JobProgress.Lane</c> (<c>varchar(32)</c>).</summary>
    public const int MaxLength = JobProgress.MaxLaneLength;

    /// <summary>Усі відомі лейни.</summary>
    /// <remarks>⚠ Порядок — пріоритет claim (<c>DbJobQueue.ClaimAsync</c>): <see cref="Interactive"/> першим.</remarks>
    public static IReadOnlyList<string> All { get; } = [Interactive, Default, Excel, Recalc];

    /// <summary>Чи лейн відомий (порівняння точне, з урахуванням регістру).</summary>
    public static bool IsKnown(string? lane) => lane is not null && All.Contains(lane, StringComparer.Ordinal);
}

/// <summary>Межі черги.</summary>
public static class JobQueueLimits
{
    /// <summary>
    /// Скільки разів задачу можна переклеймити після втраченої оренди, перш ніж
    /// <see cref="IJobQueue.ExpireAsync"/> закриє її <c>Failed</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Лічильник — окрема колонка <c>ReclaimCount</c>, а НЕ <c>Attempt</c>
    /// (<c>D-208</c>). <c>Attempt</c> — серія ретраїв ВИКОНАВЦЯ після винятку
    /// (4 спроби, 30/60/120 с, <c>IsWorthRetrying</c>), її бачить користувач як
    /// «спробу N» (BE-08). Переклейм — смерть процесу чи втрачена оренда: винятку
    /// немає, класифікувати нічого. Спільний лічильник валив би задачу, яка двічі
    /// впала на мережі й один раз пережила розгортання, а отруйна задача, що
    /// вбиває процес, забирала б хост чотири рази замість <see cref="MaxReclaims"/>.
    /// </remarks>
    public const int MaxReclaims = 3;

    /// <summary>Типова оренда (<c>D-208</c>).</summary>
    public static readonly TimeSpan DefaultLease = TimeSpan.FromMinutes(2);

    /// <summary>Типовий інтервал подовження оренди.</summary>
    public static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Найдовша затримка постановки (fx-delayed-job-overflow): 10 років — з запасом над будь-яким строком утримання (кошик джерел
    /// 30 діб, місяці, рік), і далеко від позначки «запарковано» (<c>9999-12-31</c>). Довша — явна помилка аргументу.
    /// </summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromDays(3650);

    /// <summary>Межа payload у символах (≈ 1 МБ у UTF-16).</summary>
    public const int MaxPayloadLength = 512 * 1024;
}

/// <summary>Запит на постановку задачі.</summary>
/// <param name="JobCode">Код задачі (тип маркера).</param>
/// <param name="Lane">Лейн з <see cref="JobLanes"/>.</param>
/// <param name="PayloadJson">Аргументи задачі, JSON.</param>
/// <param name="TargetKey">
/// Ціль <c>{ТипМаркера}~{ціль}</c>; <c>null</c> — задача без коалесценції
/// (дельти перерахунку до <c>CAL-01</c>).
/// </param>
/// <param name="CreatedByUserId">Автор; <c>null</c> — системна (Q-156).</param>
/// <param name="CorrelationId">Кореляція запиту-постановника.</param>
/// <param name="DocumentId">Документ задачі.</param>
/// <param name="Delay">Відкласти доступність; <c>null</c> — одразу.</param>
/// <param name="SupersedeRunning">
/// <c>true</c> — позначити <c>Running</c> на ту саму ціль до скасування
/// (<c>EnqueueExclusive</c>, H-23c); PATCH — <c>false</c>.
/// </param>
public sealed record JobEnqueueRequest(
    string JobCode,
    string Lane,
    string PayloadJson,
    string? TargetKey = null,
    int? CreatedByUserId = null,
    string? CorrelationId = null,
    long? DocumentId = null,
    TimeSpan? Delay = null,
    bool SupersedeRunning = false);

/// <summary>Що зробила постановка.</summary>
public enum JobEnqueueOutcome
{
    /// <summary>Новий рядок.</summary>
    Created,

    /// <summary>Злито з наявною <c>Queued</c> на ту саму ціль.</summary>
    CoalescedIntoQueued,
}

/// <summary>Результат постановки.</summary>
/// <param name="JobId">Задача, яку опитує клієнт (при коалесценції — наявна).</param>
/// <param name="Outcome">Що сталося.</param>
public sealed record JobEnqueueResult(string JobId, JobEnqueueOutcome Outcome);

/// <summary>Оренда задачі: пара «задача + токен захоплення».</summary>
/// <param name="JobId">Задача.</param>
/// <param name="Token">Токен, виданий <see cref="IJobQueue.ClaimAsync"/>; кожен переклейм — новий.</param>
public sealed record JobClaimToken(string JobId, Guid Token);

/// <summary>Задача документа, що чекає (<see cref="IJobQueue.ListQueuedForDocumentAsync"/>, PSS-06).</summary>
/// <param name="JobId">Задача.</param>
/// <param name="JobCode">Код задачі.</param>
/// <param name="Lane">Лейн.</param>
/// <param name="TargetKey">Ціль; <c>null</c> — без цілі.</param>
/// <param name="PayloadJson">Тіло.</param>
/// <param name="AvailableIn">Скільки ще до доступності (нуль — уже доступна).</param>
public sealed record QueuedDocumentJob(
    string JobId, string JobCode, string Lane, string? TargetKey, string? PayloadJson, TimeSpan AvailableIn);

/// <summary>Задача, яку покриває інша, і період, за який її робота буде зроблена (<see cref="IJobQueue.ParkCoveredAsync"/>).</summary>
/// <param name="JobId">Покрита задача.</param>
/// <param name="PeriodKey">Період покритої роботи; for a job of several months - the last of them.</param>
/// <param name="Months">
/// integ-recalc-queue: every month of a job that covers several (a source cascade). It is closed only after the covering job has
/// computed ALL of them; <c>null</c> - only <paramref name="PeriodKey"/>.
/// </param>
/// <param name="PayloadJson">
/// The body the decision "covered" was made on: the row is parked only while it still has it (review H1 - a change merged in
/// between could add a month the chain has already passed). <c>null</c> - not compared.
/// </param>
public sealed record CoveredJob(
    string JobId, int PeriodKey, IReadOnlyList<int>? Months = null, string? PayloadJson = null);

/// <summary>
/// integ-recalc-queue: when a running chain gives up its slot between two months to a job of ANOTHER target waiting in its lane -
/// how much patience each kind of waiter has. Who is claimed next is not decided here: a press, then the line, oldest first.
/// </summary>
/// <param name="PersonAfter">
/// A person's job, a recalculation after an edit or a cascade that a person's edit caused has waited this long; zero - never.
/// </param>
/// <param name="SystemAfter">
/// Any other job that has not started yet has waited this long; zero - never.
/// </param>
/// <param name="StartedSystemAfter">
/// A system chain between its steps has waited this long; zero - never. Longer than <paramref name="SystemAfter"/>, or the chains
/// would stop each other every month.
/// </param>
/// <param name="BudgetSpent">The execution used up its time: it ends anyway, the rule only decides whether the place in the queue is kept.</param>
public readonly record struct QueueYieldRule(
    TimeSpan PersonAfter, TimeSpan SystemAfter, TimeSpan StartedSystemAfter, bool BudgetSpent = false);

/// <summary>Whether a job runs its next step in place (<see cref="IJobQueue.TryContinueInPlaceAsync"/>).</summary>
/// <param name="Continues">The claim is kept and the row has the next payload.</param>
/// <param name="Reason">
/// Why not: <c>cancel</c>, <c>target</c> (a newer job of the same target), <c>edit</c>, <c>parked</c>, <c>person</c>, <c>system</c>,
/// <c>budget</c>; <c>null</c> - the lease is lost.
/// </param>
/// <param name="WaiterJobId">The waiting job the slot is given to (<c>person</c>, <c>system</c>).</param>
/// <param name="WaitedMs">How long it has been waiting, ms.</param>
public readonly record struct InPlaceDecision(
    bool Continues, string? Reason = null, string? WaiterJobId = null, long? WaitedMs = null);

/// <summary>Захоплена задача.</summary>
/// <param name="Claim">Оренда.</param>
/// <param name="JobCode">Код задачі.</param>
/// <param name="Lane">Лейн.</param>
/// <param name="PayloadJson">Аргументи.</param>
/// <param name="TargetKey">Ціль або <c>null</c>.</param>
/// <param name="Attempt">Спроба виконавця, від 1 (BE-08).</param>
/// <param name="ReclaimCount">Скільки разів задачу переклеймили після втраченої оренди.</param>
/// <param name="Reclaimed">Узято прострочену <c>Running</c>, а не <c>Queued</c>.</param>
/// <param name="LeaseUntil">Кінець оренди за годинником СУБД.</param>
/// <param name="CreatedByUserId">Автор.</param>
/// <param name="CorrelationId">Кореляція постановки.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="QueueWaitMs">
/// Скільки мілісекунд задача була ГОТОВА (від <c>AvailableAt</c>) і чекала, поки її візьмуть, —
/// за годинником СУБД (<c>ФВ-12.2</c>); <c>null</c> для переклейму простроченої <c>Running</c>
/// (тоді «чекання» — це збій оренди, а не черга) і там, де черга значення не дає.
/// </param>
public sealed record ClaimedJob(
    JobClaimToken Claim,
    string JobCode,
    string Lane,
    string? PayloadJson,
    string? TargetKey,
    int Attempt,
    int ReclaimCount,
    bool Reclaimed,
    DateTime LeaseUntil,
    int? CreatedByUserId,
    string? CorrelationId,
    long? DocumentId,
    long? QueueWaitMs = null);

/// <summary>Результат <see cref="IJobQueue.RestartAsync"/> (L2-11).</summary>
public sealed record JobRestartOutcome
{
    private JobRestartOutcome(bool restarted, string? coveringJobId)
    {
        IsRestarted = restarted;
        CoveringJobId = coveringJobId;
    }

    /// <summary>Рядок черги повернуто в <c>Queued</c>.</summary>
    public static JobRestartOutcome Restarted { get; } = new(true, null);

    /// <summary>Такого провального рядка черги немає — задача іншого виконавця (Quartz).</summary>
    public static JobRestartOutcome NotQueueRow { get; } = new(false, null);

    /// <summary>Чи перезапущено.</summary>
    public bool IsRestarted { get; }

    /// <summary>Задача, що вже чекає на ту саму ціль; <c>null</c> — немає.</summary>
    public string? CoveringJobId { get; }

    /// <summary>Перезапуск зайвий: на ціль уже чекає задача <paramref name="jobId"/>.</summary>
    public static JobRestartOutcome CoveredBy(string jobId) => new(false, jobId);
}

/// <summary>Стан оренди після <see cref="IJobQueue.RenewAsync"/>.</summary>
public enum LeaseState
{
    /// <summary>Оренду подовжено.</summary>
    Held,

    /// <summary>Подовжено, але задачу просили скасувати.</summary>
    CancelRequested,

    /// <summary>Оренду втрачено (токен чужий або задача вже не <c>Running</c>).</summary>
    Lost,
}

/// <summary>Результат <see cref="IJobQueue.RequestCancelAsync"/>.</summary>
public enum CancelOutcome
{
    /// <summary>Задачі немає.</summary>
    NotFound,

    /// <summary><c>Queued</c> → <c>Cancelled</c> одразу.</summary>
    Cancelled,

    /// <summary><c>Running</c>: позначено <c>CancelRequestedAt</c>, закриє виконавець.</summary>
    CancelRequested,

    /// <summary>Задача вже завершена.</summary>
    AlreadyFinished,
}

/// <summary>
/// Оренда задачі, яку виконує поточний scope (ambient). Ім'я не
/// <c>IJobExecutionContext</c> — воно зайняте Quartz.
/// </summary>
public interface IJobLeaseContext
{
    /// <summary>Оренда поточної задачі; <c>null</c> — scope виконується не з черги.</summary>
    public JobClaimToken? Current { get; }

    /// <summary>
    /// ✎ L1b / D5: доручає виконавцю роботу ПІСЛЯ фіксації рядка задачі (Complete/Continue/Fail…) — у тому самому scope,
    /// коли документ уже вільний і для черги (виключення документа на claim, PSS-04), і для лока перерахунку.
    /// </summary>
    /// <param name="work">Робота; токен — зупинка процесу. Збій лише в журнал виконавця.</param>
    /// <returns><c>false</c> — виконавця, що це вміє, немає (Quartz, HTTP, тести): робота лишається викликачу.</returns>
    public bool TryRunAfterSettle(Func<CancellationToken, Task> work) => false;
}
