// src/Ecr.Application/Ports/IJobProgressStore.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Background job progress store (<c>itg.JobProgress</c>).
/// </summary>
/// <remarks>
/// ⚠ Progress lives in the DATABASE, not in the scheduler's memory. There are several
/// application instances, and a client polling the job state does not necessarily hit the one
/// that runs it: state in memory would answer "no such job" — and the progress
/// screen would show an error on a perfectly successful job.
/// </remarks>
public interface IJobProgressStore
{
    /// <summary>
    /// After how much silence a job is considered abandoned.
    /// </summary>
    /// <remarks>
    /// ⚠ A judgement, not a fact from a document. Five minutes is ten missed
    /// beats in a row (<see cref="HeartbeatInterval"/> = 30 s): a one-off delay
    /// under load or a GC pause is covered with a large margin, while the operator
    /// still learns about a truly abandoned job within minutes, not
    /// months, as it was before the predicate existed at all.
    ///
    /// ⛔ The bound must be MUCH larger than the beat interval. Bringing them closer would
    /// return the same defect in a softer form: live jobs would fail not
    /// at every restart, but from time to time, and the cause would be hunted for years.
    /// </remarks>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

    /// <summary>Як часто процес-власник підтверджує, що задача жива.</summary>
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Limit of the <c>itg.JobProgress.Error</c> column — <c>nvarchar(2000)</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ На відміну від <c>Message</c>, текст лягає сюди БЕЗ кодування, тож
    /// межу видно напряму. Але джерело те саме — <c>ex.Message</c> довільної
    /// довжини, — і пастка та сама: аварія, чиє повідомлення перелічує сотню
    /// сутностей, зробила б із запису провалу другий виняток.
    /// </remarks>
    public const int MaxErrorLength = 2000;

    /// <summary>
    /// Limit of the whole reason of a failure, kept beside <c>Error</c> when that one had to leave entries of a list out. A refusal
    /// longer than this says how many entries are missing, as <c>Error</c> does. Two hundred sheets in three languages, as many as the
    /// preview of a move lists, take about 65,000 characters.
    /// </summary>
    public const int MaxErrorDetailsLength = Ecr.Domain.Entities.Integration.JobProgress.MaxErrorDetailsLength;

    /// <summary>Registers the start of a job.</summary>
    /// <summary>
    /// Records the QUEUING of a job.
    /// </summary>
    /// <param name="jobId">Ідентифікатор задачі.</param>
    /// <param name="jobCode">Код задачі.</param>
    /// <param name="utcNow">Момент постановки в UTC.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⚠ A separate step from <see cref="StartAsync"/>, and not out of pedantry. Between
    /// the <c>202</c> response with <c>jobId</c> and the job start, time passes; without
    /// this record a client that polls the state immediately gets <c>404</c> for
    /// a job that has just been accepted — and thinks it was lost.
    /// </remarks>
    /// <param name="createdByUserId">Хто поставив задачу; <c>null</c> — системна (Q-156).</param>
    /// <param name="correlationId">Кореляція запиту-постановника (BE-08).</param>
    /// <param name="documentId">Документ задачі; <c>null</c> — не документна (BE-08).</param>
    /// <param name="fanOutParentJobId">
    /// ✎ UAT recalc-progress (08.11): батько розкладу дочірньої задачі Quartz. Черга в базі пише його з payload
    /// сама; рядок-дзеркало Quartz payload не мав, і перерахунок проєкту за 1 с після розкладу читався
    /// «завершено» (<c>GetFanOutAsync</c> не бачив жодної дитини). <c>null</c> — не дитина.
    /// </param>
    public Task QueueAsync(
        string jobId, string jobCode, DateTime utcNow, CancellationToken ct, int? createdByUserId = null,
        string? correlationId = null, long? documentId = null, string? fanOutParentJobId = null);

    /// <summary>Реєструє старт прогону.</summary>
    /// <param name="jobId">Ідентифікатор задачі.</param>
    /// <param name="jobCode">Код задачі.</param>
    /// <param name="utcNow">Момент старту в UTC.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="attempt">Номер спроби від 1 (BE-08).</param>
    /// <param name="correlationId">Кореляція прогону (BE-08); <c>null</c> — лишити наявну.</param>
    public Task StartAsync(
        string jobId, string jobCode, DateTime utcNow, CancellationToken ct, int attempt = 1,
        string? correlationId = null);

    /// <summary>Updates progress.</summary>
    public Task ReportAsync(string jobId, int percent, string? message, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Records completion; <paramref name="errorCode"/> — the catalog code on failure (BE-08), <paramref name="errorDetails"/> - the whole reason
    /// when <paramref name="errorMessage"/> had to leave something out.
    /// </summary>
    public Task FinishAsync(
        string jobId, string state, string? errorMessage, DateTime utcNow, CancellationToken ct,
        string? errorCode = null, string? errorDetails = null);

    /// <summary>
    /// Returns a previously failed job to the "queued" state (D-134, No. 11 T10 #40).
    /// </summary>
    /// <param name="jobId">Ідентифікатор задачі.</param>
    /// <param name="utcNow">Момент ручного перезапуску в UTC.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>false</c> — запису прогресу немає (задачі ніколи не існувало).</returns>
    /// <remarks>
    /// ⚠ Без <c>jobCode</c>: запис уже існує (це саме РЕ-старт), і повторний
    /// <see cref="QueueAsync"/> тут означав би тягнути код задачі окремим
    /// запитом заради значення, яке вже лежить у тому самому рядку.
    /// </remarks>
    public Task<bool> RestartAsync(string jobId, DateTime utcNow, CancellationToken ct);

    /// <summary>Job state; <c>null</c> — there is no such job.</summary>
    /// <remarks>Does not read the whole reason of a failure (<see cref="GetErrorDetailsAsync"/>): the state is polled.</remarks>
    public Task<JobStatus?> FindAsync(string jobId, CancellationToken ct);

    /// <summary>
    /// The whole reason of a failed job, up to <see cref="MaxErrorDetailsLength"/> characters, with what the job was put for; <c>null</c> - there
    /// is no such job. For the details of ONE job; who may see it is decided by the caller.
    /// </summary>
    /// <param name="jobId">Job identifier.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<(string? Details, string? TargetKey)?> GetErrorDetailsAsync(string jobId, CancellationToken ct);

    /// <summary>
    /// Підсумок дочірніх задач, розкладених цим батьком; <c>null</c> — дочірніх немає.
    /// </summary>
    /// <param name="parentJobId">Parent job identifier.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<FanOutStatus?> GetFanOutAsync(string parentJobId, CancellationToken ct);

    /// <summary>Хто поставив задачу; <c>null</c> — системна, або такої немає (Q-156).</summary>
    public Task<int?> GetCreatedByUserIdAsync(string jobId, CancellationToken ct);

    /// <summary>Records that the person asked for the job; again, or for a job that is not there, it changes nothing.</summary>
    /// <param name="jobId">Job identifier.</param>
    /// <param name="userId">Who asked.</param>
    /// <param name="ct">Cancellation.</param>
    public Task MarkAskedAsync(string jobId, int userId, CancellationToken ct);

    /// <summary>Whoever asked for one of the first jobs has asked for the second one too: it does their work.</summary>
    /// <param name="fromJobIds">Jobs whose work goes over; a failed or succeeded one hands nothing on.</param>
    /// <param name="toJobId">The job that does it.</param>
    /// <param name="ct">Cancellation.</param>
    public Task PassRequestsOnAsync(IReadOnlyCollection<string> fromJobIds, string toJobId, CancellationToken ct);

    /// <summary>Whether the person asked for the job.</summary>
    /// <param name="jobId">Job identifier.</param>
    /// <param name="userId">The person.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> WasAskedByAsync(string jobId, int userId, CancellationToken ct);

    /// <summary>Latest jobs, newest first.</summary>
    /// <param name="filter">
    /// Narrowing of the list (BE-08). <see cref="JobListFilter.CreatedByUserId"/>
    /// comes only from <c>ICurrentUser</c> — see the note in the type itself.
    /// </param>
    /// <param name="limit">How many to return.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ The filter is applied in the QUERY, not after it. Filtering in memory
    /// would mean "read the 50 latest jobs of the system and keep your own": the owner
    /// of a single job would see an empty list precisely when the system
    /// is busy — that is, when they are looking.
    /// </remarks>
    public Task<IReadOnlyList<JobSummary>> ListRecentAsync(
        JobListFilter filter, int limit, CancellationToken ct);

    /// <summary>How many jobs match the filter of <see cref="ListRecentAsync"/>, all pages together.</summary>
    /// <param name="filter">The same narrowing as of the list; <see cref="JobListFilter.Before"/> is ignored.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<int> CountAsync(JobListFilter filter, CancellationToken ct);

    /// <summary>
    /// Лічильники черги для смуги показників екрана «Jobs»: активні й підсумок за добу.
    /// </summary>
    /// <param name="createdByUserId">
    /// Author; <c>null</c> — jobs of all authors. Taken only from <c>ICurrentUser</c>
    /// in the handler (see <see cref="JobListFilter.CreatedByUserId"/>).
    /// </param>
    /// <param name="utcNow">Момент відліку «за добу» в UTC.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⚠ One aggregate in the query, without reading rows: the "latest 50" list does not
    /// honestly give these numbers.
    /// </remarks>
    public Task<JobsSummary> SummarizeAsync(int? createdByUserId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Підтверджує, що задача досі виконується цим процесом.
    /// </summary>
    /// <param name="jobId">Ідентифікатор задачі.</param>
    /// <param name="utcNow">Момент биття в UTC.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⚠ Beaten by the OWNER process (<c>QuartzJobAdapter</c>) while the job runs.
    /// Without this, a long import that does not report percentages for an hour would look
    /// abandoned to <see cref="FailStaleAsync"/> — and fixing the cleanup defect
    /// would simply replace one false failure with another.
    ///
    /// ⚠ A beat is NOT progress: <c>Percent</c>, <c>Message</c> and
    /// <c>UpdatedAt</c> stay untouched.
    ///
    /// ⚠ Returns <c>false</c> when the row is no longer active (not
    /// <c>Running</c>/<c>Queued</c>): it was closed from outside — by a cancellation from
    /// another instance (<see cref="CancelActiveAsync"/>) or by cleanup. The owner
    /// uses this answer to check whether it was asked to stop.
    /// </remarks>
    public Task<bool> HeartbeatAsync(string jobId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Биття за задачі, які цей процес ТРИМАЄ в черзі, але ще не виконує.
    /// </summary>
    /// <param name="jobIds">Ідентифікатори задач із локального планувальника.</param>
    /// <param name="utcNow">Момент биття в UTC.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки активних рядків підтверджено.</returns>
    /// <remarks>
    /// ⛔ Без цього періодичне прибирання (<see cref="FailStaleAsync"/>) валило б
    /// ЖИВІ задачі, що просто довго стоять у черзі (пул Quartz зайнятий
    /// збором) або чекають ретраю: у черзі биття не б'є ніхто, крім постановки.
    /// Черга in-memory, тож рядок, який не підтверджує жоден процес, справді
    /// покинутий — його черга згоріла разом із процесом.
    /// </remarks>
    public Task<int> KeepAliveAsync(IReadOnlyCollection<string> jobIds, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Marks a job <c>Cancelled</c> if it is still active (U3).
    /// </summary>
    /// <param name="jobId">Job identifier.</param>
    /// <param name="utcNow">Moment of cancellation in UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>true</c> — the row was <c>Running</c>/<c>Queued</c> and became <c>Cancelled</c>.</returns>
    /// <remarks>
    /// ⚠ Умовний запис: завершена задача (<c>Succeeded</c>/<c>Failed</c>) своїм
    /// станом лишається — скасування запізнилось, і правда за результатом.
    /// Цей самий запис — сигнал іншому інстансу: його биття
    /// (<see cref="HeartbeatAsync"/>) бачить неактивний рядок і скасовує
    /// задачу у себе, а постановка в черзі не стартує взагалі.
    /// </remarks>
    public Task<bool> CancelActiveAsync(string jobId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// How many active jobs have had no beat for longer than <see cref="StaleAfter"/> (U16).
    /// </summary>
    /// <param name="utcNow">Поточний момент у UTC.</param>
    /// <param name="ct">Скасування.</param>
    public Task<StaleJobsSummary> SummarizeStaleAsync(DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Скільки задач закрито <c>Failed</c> з конвертом <paramref name="messageKey"/> від
    /// <paramref name="sinceUtc"/> (Д-2 огляду O1: вичерпана стеля відкладень).
    /// </summary>
    /// <param name="messageKey">Ключ каталогу в конверті <c>Message</c>.</param>
    /// <param name="sinceUtc">Нижня межа <c>UpdatedAt</c> (UTC).</param>
    /// <param name="ct">Скасування.</param>
    public Task<int> CountFailedWithMessageKeyAsync(string messageKey, DateTime sinceUtc, CancellationToken ct);

    /// <summary>
    /// Скільки задач закрито <c>Succeeded</c> з конвертом <paramref name="messageKey"/> від
    /// <paramref name="sinceUtc"/> (ПРД-13: перерахунок вийшов за бюджет, але завершився).
    /// </summary>
    /// <param name="messageKey">Ключ каталогу в конверті <c>Message</c>.</param>
    /// <param name="sinceUtc">Нижня межа <c>UpdatedAt</c> (UTC).</param>
    /// <param name="ct">Скасування.</param>
    public Task<int> CountSucceededWithMessageKeyAsync(string messageKey, DateTime sinceUtc, CancellationToken ct);

    /// <summary>
    /// <c>Message</c> envelope of the LATEST job closed <c>Succeeded</c> with the
    /// <paramref name="messageKey"/> envelope since <paramref name="sinceUtc"/>; <c>null</c> — there is none
    /// (CL-5: whether the latest <c>NotificationJob</c> summary reached anyone at all).
    /// </summary>
    /// <param name="messageKey">Ключ каталогу в конверті <c>Message</c>.</param>
    /// <param name="sinceUtc">Нижня межа <c>UpdatedAt</c> (UTC).</param>
    /// <param name="ct">Скасування.</param>
    public Task<string?> LatestSucceededMessageWithKeyAsync(string messageKey, DateTime sinceUtc, CancellationToken ct);

    /// <summary>
    /// Deletes COMPLETED records older than <paramref name="olderThan"/> (audit P2).
    /// </summary>
    /// <param name="olderThan">Bound: those completed before this moment are deleted.</param>
    /// <param name="batch">How many rows per call.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many were deleted.</returns>
    public Task<int> PurgeFinishedAsync(DateTime olderThan, int batch, CancellationToken ct);

    /// <summary>
    /// Deletes ROUTINE successful jobs (formula recalculation after a cell edit) older than <paramref name="olderThan"/>.
    /// </summary>
    /// <param name="olderThan">Bound: routine closed <c>Succeeded</c> before this moment is deleted.</param>
    /// <param name="batch">How many rows per call.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many were deleted.</returns>
    /// <remarks>
    /// ✎ PERF-15 (audit 21.11): the "My tasks" feed hides routine BEFORE <c>Take(limit)</c>, so every poll walks along
    /// the author index through all its rows that lie between the fresh ones (the editor accumulates thousands of them over the 30-day retention).
    /// Successful routine is needed by nobody after a day; failures and cancellations stay for the general
    /// <see cref="RetainFinishedFor"/>.
    /// </remarks>
    public Task<int> PurgeRoutineSucceededAsync(DateTime olderThan, int batch, CancellationToken ct);

    /// <summary>How long to keep successful routine jobs (PERF-15): a day — nobody looks at them longer.</summary>
    public static readonly TimeSpan RetainRoutineSucceededFor = TimeSpan.FromHours(24);

    /// <summary>
    /// How long to keep completed progress records (audit P2).
    /// </summary>
    /// <remarks>
    /// ⚠ A judgement, not a requirement: 30 days cover the reporting month and the analysis of
    /// an incident within it. The <c>/jobs</c> feed is polled every 3–30 s, and every
    /// cell edit queues a recalculation job — without a bound the table grows
    /// by the number of edits per day forever.
    /// </remarks>
    public static readonly TimeSpan RetainFinishedFor = TimeSpan.FromDays(30);

    /// <summary>
    /// Marks ABANDONED <c>Running</c>/<c>Queued</c> jobs as <c>Failed</c>.
    /// </summary>
    /// <param name="reason">Reason that goes into <c>Error</c>.</param>
    /// <param name="utcNow">Moment of marking in UTC.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many records were marked.</returns>
    /// <remarks>
    /// ⛔ Викликається при СТАРТІ застосунку і ПЕРІОДИЧНО (U4, прибирання в
    /// <c>RecurringScheduleService</c>). Задача, яку процес
    /// виконував у момент падіння, лишається `Running` у базі назавжди — сам
    /// процес, який мав позначити її `Failed`, уже не існує. Без цього методу
    /// такий запис показує оператору задачу, що «виконується» місяцями.
    /// Лише на старті — мало: перезапуск коротший за <see cref="StaleAfter"/>
    /// лишав покинуті рядки живими до НАСТУПНОГО довгого перезапуску.
    ///
    /// ⛔ Попередня версія не мала ЖОДНОГО предиката застарілості: вона
    /// валила кожен рядок `Running`/`Queued`, який бачила. Інстансів у
    /// розгортанні кілька (ціль — 100 одночасних користувачів), тож
    /// перезапуск інстанса B убивав перерахунки, експорти й імпорти, які в
    /// цю мить виконував інстанс A, і користувач бачив провал задачі, що
    /// насправді доробила успішно. Тепер покинутою вважається лише задача,
    /// чиє биття (<see cref="HeartbeatAsync"/>) застигло довше за
    /// <see cref="StaleAfter"/>.
    ///
    /// ⛔ Database queue rows (<c>Lane IS NOT NULL</c>) are outside this method (P3,
    /// queue contract §1): they are closed only by an expired lease.
    /// </remarks>
    public Task<int> FailStaleAsync(string reason, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Marks <c>Failed</c> the active jobs of PREVIOUS processes of this machine and of
    /// THIS SAME ROLE — regardless of beat freshness.
    /// </summary>
    /// <param name="machineName">
    /// ПОВНЕ ім'я цієї машини: з нього реалізація будує і скорочене ім'я префікса
    /// <c>InstanceId</c>, і ім'я рядків старого формату.
    /// </param>
    /// <param name="role">
    /// Роль процесу (<c>api</c>, <c>wrk</c>; P3). Рядки іншої ролі тієї ж машини
    /// не чіпаються: Api й воркер на одному хості не закривають задачі один
    /// одного. Роль <c>api</c> закриває ще й рядки старого формату
    /// <c>{машина}/{GUID}</c> — їх писав лише Api.
    /// </param>
    /// <param name="currentInstanceId">Ідентифікатор поточного процесу — його рядки не чіпаються.</param>
    /// <param name="reason">Причина, що йде в <c>Error</c>.</param>
    /// <param name="utcNow">Момент позначення в UTC.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки записів позначено.</returns>
    /// <remarks>
    /// ⛔ Only at START. A restart shorter than <see cref="StaleAfter"/>
    /// would otherwise leave the previous process's rows "alive" for another ~6 minutes. Rows of other
    /// machines and rows without <c>InstanceId</c> are outside this method
    /// (<see cref="FailStaleAsync"/>). Database queue rows (<c>Lane IS NOT NULL</c>)
    /// are outside it too: they are closed only by an expired lease.
    /// </remarks>
    public Task<int> FailPreviousInstanceAsync(
        string machineName, string role, string currentInstanceId, string reason, DateTime utcNow,
        CancellationToken ct);
}

/// <summary>Активні задачі без биття довше за <see cref="IJobProgressStore.StaleAfter"/>.</summary>
/// <param name="Count">Скільки їх.</param>
/// <param name="OldestHeartbeatAt">Найстаріше биття; <c>null</c> — таких немає або биття не було ніколи.</param>
public sealed record StaleJobsSummary(int Count, DateTime? OldestHeartbeatAt);
