// src/Ecr.Application/Ports/IBackgroundJobScheduler.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Background job scheduler. The port exists so that replacing the implementation
/// (Quartz ↔ Hangfire) costs a day, not a refactoring (D-09): whether the
/// LGPL license is acceptable is an open question for information security.
/// </summary>
public interface IBackgroundJobScheduler
{
    /// <summary>
    /// Whether enqueueing joins the caller's CURRENT transaction (MI-02 (c)).
    /// </summary>
    /// <remarks>
    /// ⛔ <c>true</c> — черга в базі: постановка всередині транзакції запису
    /// відкочується разом із нею і стає видимою воркеру лише з її комітом, тож
    /// ставити треба ВСЕРЕДИНІ, останнім оператором. <c>false</c> — черга поза
    /// базою (Quartz у пам'яті): задача стартує раніше за коміт і прочитала б
    /// старі дані або дані, яких після відкату не буде, тож ставити треба ПІСЛЯ
    /// коміту. Типово <c>false</c> — поведінка, що була до MI-02.
    /// </remarks>
    public bool EnlistsInCallerTransaction => false;

    /// <summary>
    /// ✎ PERF-06 (<c>D-566</c>): whether merging recalculation enqueues for the same target COMBINES the cascade periods (payload
    /// <c>cascadePeriods</c>) and appends them to the chain that is already running (<c>cascadeAppend</c>).
    /// </summary>
    /// <remarks>
    /// <c>true</c> — a database queue (<c>DbJobQueue</c>): one cascade job per consumer document and year. <c>false</c> (default;
    /// in-memory Quartz) — the merge keeps the payload of the FIRST enqueue, and the months of later edits would be lost: the cascade goes
    /// by per-period targets, as before D-566.
    /// </remarks>
    public bool MergesCascadePeriods => false;

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): чи злиття постановок перерахунку на ту саму ціль ОБ'ЄДНУЄ місяці правки джерела (payload
    /// <c>sourceMonths</c>: обидві з місяцями — об'єднання, хоч одна без — увесь рік), тож місяці можна нести в payload.
    /// </summary>
    /// <remarks>
    /// Черга в базі — так (<c>DbJobQueue.MergePressFieldsSql</c>, разом із періодами каскаду); Quartz — так з PERF-06b live
    /// (<c>QuartzSourceMonths</c>). Типово — як <see cref="MergesCascadePeriods"/> (фейки тестів: ні).
    /// </remarks>
    public bool MergesSourceMonths => MergesCascadePeriods;

    /// <summary>
    /// ✎ integ-calc-trigger-batch: whether <see cref="EnqueueCoalescedManyAsync{TJob}"/> enqueues a batch with ONE call to the queue.
    /// </summary>
    /// <remarks>
    /// <c>true</c> — a database queue (<c>DbJobQueue.EnqueueBatchSql</c>: the same enqueue with the same merge for every row).
    /// <c>false</c> (default; in-memory Quartz, test fakes) — callers enqueue one by one, as before.
    /// </remarks>
    public bool EnqueuesInBatch => false;

    /// <summary>Enqueues a job immediately.</summary>
    /// <param name="payload">Job payload.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="createdByUserId">
    /// Хто поставив задачу; <c>null</c> — системна задача без автора
    /// (за розкладом, витіснена іншою задачею). Потрібен, щоб автор міг
    /// прочитати стан ВЛАСНОЇ задачі без права <c>System.ViewHealth</c>
    /// (Q-156) — <see cref="GetStatusAsync"/> порівнює це значення з
    /// поточним користувачем.
    /// </param>
    public Task<string> EnqueueAsync<TJob>(object? payload, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob;

    /// <summary>
    /// Ставить задачу в чергу, ВИТІСНЯЮЧИ незавершену задачу того самого типу
    /// й тієї самої цілі.
    /// </summary>
    /// <typeparam name="TJob">Job marker.</typeparam>
    /// <param name="targetKey">
    /// Target: what the job works on (document and period, project). Two jobs
    /// with the same target are the same work, not two different ones.
    /// </param>
    /// <param name="payload">Завдання.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор нової задачі.</returns>
    /// <remarks>
    /// ⛔ <see cref="CancelAsync"/> exists for this method; until then it
    /// had no callers (<c>H-23c</c>): a long job — a yearly
    /// recalculation — could NOT be stopped in any way until it finished
    /// by itself. In the current system such a recalculation takes twenty minutes, and with a
    /// two-year reconciliation ours will be longer; that it cannot be stopped is discovered
    /// once, on the worst day.
    ///
    /// ⛔ Displacement is not an optimization. Two full recalculations of one document
    /// for one period write to <c>calc.CalculationResult</c> at the same time and both
    /// switch the run currency: the numbers stay plausible, and
    /// which of the two runs won nobody can say.
    ///
    /// ⚠ Скасування — саме скасування, а не переривання потоку: задача бачить
    /// <c>CancellationToken</c> і закриває свій прогін станом <c>Cancelled</c>.
    /// Убита посеред пакета, вона лишила б половину результатів записаними без
    /// жодного сліду про це.
    /// </remarks>
    /// <param name="createdByUserId">Хто поставив задачу; <c>null</c> — системна (Q-156).</param>
    public Task<string> EnqueueExclusiveAsync<TJob>(
        string targetKey, object? payload, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob;

    /// <summary>
    /// Ставить задачу «виконати ПІСЛЯ» на ціль БЕЗ витіснення: незавершена
    /// задача того самого типу й цілі не переривається, а постановка
    /// зливається з тією, що вже чекає.
    /// </summary>
    /// <typeparam name="TJob">Job marker.</typeparam>
    /// <param name="targetKey">
    /// Target — the same meaning and the same key as in
    /// <see cref="EnqueueExclusiveAsync{TJob}"/>: both methods see each other's jobs.
    /// </param>
    /// <param name="payload">Завдання.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="createdByUserId">Хто поставив задачу; <c>null</c> — системна (Q-156).</param>
    /// <returns>
    /// Ідентифікатор задачі, яка виконає роботу: наявної (злиття) або нової.
    /// </returns>
    /// <remarks>
    /// ⛔ For automatic enqueues that come in bursts (auto-recalculation after
    /// PI materialization, HSE301 A4): three entities writing to one document
    /// give three enqueues, and with <see cref="EnqueueExclusiveAsync{TJob}"/>
    /// each would interrupt the previous recalculation — on a "hot" document it
    /// would never finish.
    /// <para>
    /// ⚠ Семантика «після» залежить від реалізації: черга в базі ставить
    /// <c>Queued</c> ПОЗАДУ <c>Running</c> (claim не бере її, доки ціль зайнята);
    /// Quartz у пам'яті такого бар'єра не має, тож за наявної задачі на ціль —
    /// у черзі чи виконуваної — нову зараз не ставить і повертає наявну; злиття
    /// з ВИКОНУВАНОЮ позначає її, і після завершення задача ставиться ще раз
    /// (один раз; перерахунок — зі злитим payload цих постановок, як у черзі в базі,
    /// other job types - with the payload of the last one).
    /// </para>
    /// <para>
    /// ⚠ Exception — jobs with a merge array (<see cref="IFormulaRecalculationJob"/>,
    /// <see cref="FormulaRecalculationTarget.MergedArrayPath"/>): the payload is not
    /// discarded, its array is appended to the waiting job; in Quartz a job
    /// that is already running does not accept a merge — a new one is enqueued alongside.
    /// </para>
    /// </remarks>
    public Task<string> EnqueueCoalescedAsync<TJob>(
        string targetKey, object? payload, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob;

    /// <summary>
    /// ✎ integ-calc-trigger-batch: <see cref="EnqueueCoalescedAsync{TJob}"/> for every target of the batch, in batch order.
    /// </summary>
    /// <typeparam name="TJob">Маркер задачі.</typeparam>
    /// <param name="items">Ціль і payload кожної постановки.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="createdByUserId">Автор усіх постановок; <c>null</c> — системні.</param>
    /// <param name="delay">Each job becomes available no earlier than after this time, as in <see cref="EnqueueCoalescedDelayedAsync{TJob}"/>; <c>null</c> - at once.</param>
    /// <returns><c>JobId</c> кожної постановки в порядку <paramref name="items"/>.</returns>
    /// <remarks>Типово — поштучно; черга в базі — одним зверненням (<see cref="EnqueuesInBatch"/>).</remarks>
    public async Task<IReadOnlyList<string>> EnqueueCoalescedManyAsync<TJob>(
        IReadOnlyList<(string TargetKey, object? Payload)> items, CancellationToken ct, int? createdByUserId = null,
        TimeSpan? delay = null)
        where TJob : IBackgroundJob
    {
        ArgumentNullException.ThrowIfNull(items);
        var jobIds = new List<string>(items.Count);
        foreach (var (targetKey, payload) in items)
        {
            jobIds.Add(delay is { } wait
                ? await EnqueueCoalescedDelayedAsync<TJob>(targetKey, payload, wait, ct, createdByUserId).ConfigureAwait(false)
                : await EnqueueCoalescedAsync<TJob>(targetKey, payload, ct, createdByUserId).ConfigureAwait(false));
        }

        return jobIds;
    }

    /// <summary>
    /// ✎ PSS-07 (<c>D-561</c>): the same as <see cref="EnqueueCoalescedAsync{TJob}(string, object?, CancellationToken, int?)"/>,
    /// but the job becomes available no earlier than after <paramref name="delay"/> — enqueues for the same target within this window
    /// are merged into one (cascade: dependents of a change in a source document or registry).
    /// </summary>
    /// <remarks>
    /// ⚠ A merge keeps the EARLIER availability moment (database queue: <c>AvailableAt</c> — MIN), so the window is not extended
    /// by new enqueues: the first cascade enqueue waits at most <paramref name="delay"/>. The default implementation
    /// (in-memory Quartz) has no delay — it enqueues at once.
    /// </remarks>
    /// <typeparam name="TJob">Маркер задачі.</typeparam>
    /// <param name="targetKey">Ціль.</param>
    /// <param name="payload">Завдання.</param>
    /// <param name="delay">Затримка доступності.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="createdByUserId">Хто поставив; <c>null</c> — системна.</param>
    /// <returns>Ідентифікатор задачі, яка виконає роботу.</returns>
    public Task<string> EnqueueCoalescedDelayedAsync<TJob>(
        string targetKey, object? payload, TimeSpan delay, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob
        => EnqueueCoalescedAsync<TJob>(targetKey, payload, ct, createdByUserId);

    /// <summary>
    /// Ідентифікатор задачі, що ЧЕКАЄ (ще не стартувала) на ціль; <c>null</c> — такої немає. Виконувана не рахується.
    /// </summary>
    /// <typeparam name="TJob">Job marker.</typeparam>
    /// <param name="targetKey">Target — the same key as in <see cref="EnqueueCoalescedAsync{TJob}"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Для постановок, що знають: задача ІНШОЇ цілі робить ту саму роботу з надлишком (B80 N5: «залежні з затвердженими»
    /// покриває «залежні без них» для того самого документа й періоду). Черга, що не підтримує пошуку (Quartz у
    /// пам'яті), повертає <c>null</c> — постановка йде як завжди.
    /// <para>
    /// ⛔ The lookup is done WITHOUT a lock (unlike the enqueue merge, which holds UPDLOCK/HOLDLOCK on the waiting row and thus
    /// does not let its claim happen before the caller's commit). In the caller's UNCOMMITTED transaction the found job could start and
    /// read inputs BEFORE the commit of its change — and the change would stay without a recalculation. Therefore the database implementation in an open
    /// transaction (EF or ambient) returns <c>null</c>: there is no coverage, the enqueue goes as usual.
    /// </para>
    /// </remarks>
    public Task<string?> FindQueuedAsync<TJob>(string targetKey, CancellationToken ct) where TJob : IBackgroundJob
        => Task.FromResult<string?>(null);

    /// <summary>
    /// ✎ integ-pi-sync-b71 (AC-3): ідентифікатор задачі на ціль, що ЧЕКАЄ або ВИКОНУЄТЬСЯ; <c>null</c> — такої немає. Для ручних
    /// дій, де друга постановка тієї самої роботи — дубль (повторне «Синхронізувати» посеред синку).
    /// </summary>
    /// <typeparam name="TJob">Job marker.</typeparam>
    /// <param name="targetKey">Target — the same key as in <see cref="EnqueueCoalescedAsync{TJob}"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<string?> FindActiveAsync<TJob>(string targetKey, CancellationToken ct) where TJob : IBackgroundJob
        => FindQueuedAsync<TJob>(targetKey, ct);

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): the same as <see cref="FindQueuedAsync{TJob}"/>, for several targets in one call (enqueue
    /// of a consumer cascade over 12 periods): target → <c>JobId</c> of the waiting job; a target without such a job is absent from the result.
    /// </summary>
    /// <typeparam name="TJob">Job marker.</typeparam>
    /// <param name="targetKeys">Targets (without the type prefix).</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Target → <c>JobId</c>.</returns>
    /// <remarks>Default implementation — one target at a time (<see cref="FindQueuedAsync{TJob}"/>).</remarks>
    public async Task<IReadOnlyDictionary<string, string>> FindQueuedManyAsync<TJob>(
        IReadOnlyCollection<string> targetKeys, CancellationToken ct) where TJob : IBackgroundJob
    {
        ArgumentNullException.ThrowIfNull(targetKeys);
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var target in targetKeys.Distinct(StringComparer.Ordinal))
        {
            if (await FindQueuedAsync<TJob>(target, ct).ConfigureAwait(false) is { Length: > 0 } jobId)
            {
                found[target] = jobId;
            }
        }

        return found;
    }

    /// <summary>
    /// Cancels the job WAITING for the target, without touching a running one.
    /// </summary>
    /// <typeparam name="TJob">Маркер задачі.</typeparam>
    /// <param name="targetKey">Ціль.</param>
    /// <param name="coveredByJobId">Задача, що покриває скасовану (у повідомлення скасованої; <c>null</c> — невідомо).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>true</c> — скасовано; <c>false</c> — чекаючої не було (чи черга не підтримує).</returns>
    public Task<bool> CancelQueuedAsync<TJob>(string targetKey, string? coveredByJobId, CancellationToken ct)
        where TJob : IBackgroundJob
        => Task.FromResult(false);

    /// <summary>Schedules a job by a cron expression.</summary>
    /// <remarks>
    /// Key of a periodic job — type plus payload; cron is NOT part of it, so
    /// a repeated call with a new cron for the same payload REPLACES the schedule and
    /// does not breed a twin. An invalid cron (<see cref="IsValidCron"/>) —
    /// <see cref="ArgumentException"/> before the scheduler is touched.
    /// </remarks>
    public Task ScheduleAsync<TJob>(string cronExpression, object? payload, CancellationToken ct) where TJob : IBackgroundJob;

    /// <summary>
    /// Removes a periodic job set by <see cref="ScheduleAsync{TJob}"/>
    /// with the same type and payload.
    /// </summary>
    /// <returns><c>false</c> — такої задачі в планувальнику не було.</returns>
    /// <remarks>
    /// ⛔ <see cref="CancelAsync"/> does not fit here: it takes a <c>jobId</c>
    /// that a schedule does not have externally. Without this method a schedule disabled in the interface
    /// would keep collecting until the application restarts (FR-14.3).
    /// </remarks>
    public Task<bool> UnscheduleAsync<TJob>(object? payload, CancellationToken ct) where TJob : IBackgroundJob;

    /// <summary>Validates a cron expression without enqueueing anything.</summary>
    /// <param name="expression">Expression.</param>
    /// <param name="error">Why the expression is not accepted; <c>null</c> when it is valid.</param>
    /// <remarks>
    /// Формат — cron Quartz: 6 полів «секунди хвилини години день-місяця місяць
    /// день-тижня» плюс необов'язковий 7-й — рік; рівно одне з полів дня має
    /// бути <c>?</c>. Приклад: <c>0 15 2 * * ?</c> — щодня о 02:15:00.
    /// ⚠ П'ятипольний unix-cron (<c>15 2 * * *</c>) НЕ приймається.
    /// </remarks>
    public bool IsValidCron(string expression, out string? error);

    /// <summary>
    /// SRC-5: найкоротший проміжок між сусідніми спрацюваннями cron-виразу (на вибірці найближчих спрацювань);
    /// <c>null</c> — вираз невалідний або спрацьовує не більше одного разу.
    /// </summary>
    /// <param name="expression">Quartz cron expression.</param>
    /// <remarks>
    /// ⚠ A member with no default implementation on purpose: a new scheduler implementation must answer itself, not silently
    /// "no minimum" — the lower bound of the frequency of schedules that enqueue work from external sources rests on this.
    /// </remarks>
    public TimeSpan? ShortestCronInterval(string expression);

    /// <summary>Cancels a job.</summary>
    public Task CancelAsync(string jobId, CancellationToken ct);

    /// <summary>
    /// Manually restarts a failed job (directive No. 11, T10 #40).
    /// </summary>
    /// <param name="jobId">Identifier of a job that was enqueued earlier.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>
    /// <c>false</c> — the job details are no longer in the scheduler (for example,
    /// after a process restart: the queue is held by IN-MEMORY storage, D-66).
    /// </returns>
    /// <remarks>
    /// ⚠ Задача лишається в черзі Quartz дурабельною (<c>StoreDurably</c>) саме
    /// доти, доки не вичерпає ретраї (<see cref="IBackgroundJob"/>) — інакше
    /// відновлювати після провалу не було б чого: без триґера і без durable
    /// Quartz сам прибирає деталі задачі одразу після останнього прогону.
    /// </remarks>
    public Task<bool> RestartAsync(string jobId, CancellationToken ct);

    /// <summary>Стан виконання для UI прогресу.</summary>
    public Task<JobStatus> GetStatusAsync(string jobId, CancellationToken ct);

    /// <summary>
    /// Хто поставив задачу; <c>null</c> — системна задача, або такої задачі
    /// немає.
    /// </summary>
    /// <remarks>
    /// ⛔ A separate method, not a field in <see cref="JobStatus"/> (Q-156):
    /// <c>JobStatus</c> is the body of the HTTP response <c>GET /jobs/{jobId}</c>, and
    /// nobody needs the author identifier there — only the
    /// <see cref="GetStatusAsync"/> call INSIDE <c>GetJobStatusHandler</c>,
    /// to compare it with the current user BEFORE the body is
    /// built at all.
    /// </remarks>
    public Task<int?> GetCreatedByUserIdAsync(string jobId, CancellationToken ct);

    /// <summary>
    /// Records that a person asked for this job (a button, F9, a menu): "My tasks" shows it to them with its result, whoever queued it first.
    /// </summary>
    /// <param name="jobId">The job the request got: queued by it, joined by it, or already running.</param>
    /// <param name="userId">Who asked; <c>null</c> - nobody signed in, nothing is recorded.</param>
    /// <param name="ct">Cancellation; the caller that has gone does not take the record back.</param>
    /// <remarks>
    /// Called right after the job was queued, in the same transaction where the caller has one. Without one a service that dies in between
    /// leaves a job that its author sees while it waits, runs or has failed, but not once it has succeeded.
    /// Asked again it changes nothing. What the system queues after a save does not call it.
    /// </remarks>
    public Task MarkAskedAsync(string jobId, int? userId, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Whoever asked for the running job has asked for the one it queues to do the work.</summary>
    /// <param name="fromJobId">The running job.</param>
    /// <param name="toJobId">The job it has queued.</param>
    /// <param name="ct">Cancellation.</param>
    public Task PassRequestsOnAsync(string fromJobId, string toJobId, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Whether the person asked for this job (<see cref="MarkAskedAsync"/>).</summary>
    /// <param name="jobId">The job.</param>
    /// <param name="userId">The person.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> WasAskedByAsync(string jobId, int userId, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// ✎ Аудит BL-4: payload задачі (JSON) — те, що виконається після ручного перезапуску; <c>null</c> — невідомо
    /// (задачі немає, деталь не пережила перезапуск сервера, планувальник не вміє).
    /// </summary>
    /// <param name="jobId">Задача.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⛔ A restart repeats the action with the payload on behalf of and with the reason of the FIRST author: the right to the dangerous part of the action
    /// (recalculation of approved, <c>IncludeApproved</c>) is checked for the one who repeats, against this payload. The default
    /// implementation is "unknown", and the restart then decides closed.
    /// </remarks>
    public Task<string?> GetPayloadJsonAsync(string jobId, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// Останні задачі, найновіші перші — для черги в інтерфейсі.
    /// </summary>
    /// <param name="filter">Narrowing of the list; empty — all jobs.</param>
    /// <param name="limit">How many to return.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ Before this method a job could be viewed only by knowing its GUID
    /// (<c>GET /jobs/{jobId}</c>): a recalculation failure was visible somewhere, but was not
    /// FOUND until someone named the exact identifier
    /// (directive No. 09 §6.5, `S-25`; `FR-12.4`).
    /// </remarks>
    public Task<IReadOnlyList<JobSummary>> ListRecentAsync(
        JobListFilter filter, int limit, CancellationToken ct);
}

/// <summary>
/// Звуження переліку задач (BE-08).
/// </summary>
/// <param name="State">
/// Job state (<c>Queued</c>, <c>Running</c>, <c>Succeeded</c>, <c>Failed</c>,
/// <c>Cancelled</c>); <c>null</c> — any.
/// </param>
/// <param name="JobCode">Код (тип) задачі; <c>null</c> — будь-який.</param>
/// <param name="CreatedByUserId">
/// Whose jobs: queued in the name of this person or asked for by them (<see cref="IBackgroundJobScheduler.MarkAskedAsync"/>); <c>null</c> — jobs of all.
/// <para>
/// ⛔ The value is taken EXCLUSIVELY from <c>ICurrentUser</c> in the handler
/// (<c>ListJobsHandler</c>) and NEVER from the request. This is an access boundary, not
/// a convenience: the list of "my" jobs does not require <c>System.ViewHealth</c>, so
/// a parameter that could name SOMEONE ELSE'S identifier would be not a filter but
/// a leak — anyone could read another person's queue by naming another number.
/// </para>
/// </param>
/// <param name="HideRoutine">
/// <c>true</c> — without what nobody asked for. Together with <paramref name="CreatedByUserId"/>: everything the person asked for, and of what the
/// system queued in their name only what waits, runs or has failed. Alone: without SUCCESSFUL cascade formula recalculations
/// (<c>IFormulaRecalculationJob</c>).
/// <para>
/// ⛔ F4-01 (audit-9): кожне автозбереження, що прийшло після старту попереднього прогону, дає новий
/// рядок перерахунку формул. Перелік обрізається стелею ДО будь-якого клієнтського фільтра, тож
/// після ~50 збережень готовий експорт чи імпорт випадав зі шухляди «Мої задачі», хоча
/// <c>ExportButton</c> обіцяє, що посилання там лишається. Тому рутина відсікається в запиті, ДО
/// <c>TOP</c>. Провалений чи незавершений перерахунок лишається: там є що сказати.
/// </para>
/// </param>
/// <param name="ProjectId">
/// ✎ UAT recalc-progress (08.11): only the project's jobs — document jobs of its documents and recalculations
/// of the whole project (target <c>project{id}-…</c>); <c>null</c> — any project.
/// </param>
/// <param name="ParentJobId">Лише дочірні задачі розкладу цієї батьківської (<c>FanOutParentJobId</c>).</param>
/// <param name="HideChildren">
/// <c>true</c> — без дочірніх задач розкладу: «Мої задачі» показують перерахунок проєкту ОДНИМ записом
/// з лічильниками, а не 92 рядками документів.
/// </param>
/// <param name="Kind">Job kind (<see cref="JobListKinds"/>); <c>null</c> — any.</param>
/// <param name="JobCodeSuffix">
/// Only jobs whose code ends with this text: a job has two codes, the marker interface and the class of the schedule. A
/// question "is one running" must ask the queue, not look for it among the newest jobs of every kind.
/// </param>
/// <param name="Before">The next page of the list starts after this place. Counting ignores it.</param>
public sealed record JobListFilter(
    string? State = null,
    string? JobCode = null,
    int? CreatedByUserId = null,
    bool HideRoutine = false,
    int? ProjectId = null,
    string? ParentJobId = null,
    bool HideChildren = false,
    string? Kind = null,
    string? JobCodeSuffix = null,
    JobListCursor? Before = null)
{
    /// <summary>Empty narrowing: all jobs of all authors.</summary>
    public static readonly JobListFilter None = new();
}

/// <summary>Звуження переліку задач із запиту (UAT recalc-progress, 08.11) — без автора, його бере обробник.</summary>
/// <param name="ProjectId">Проєкт; <c>null</c> — будь-який.</param>
/// <param name="ParentJobId">Батько розкладу; <c>null</c> — будь-який.</param>
/// <param name="HideChildren">Без дочірніх задач розкладу.</param>
/// <param name="Kind">Вид із <see cref="JobListKinds.All"/>; <c>null</c> — будь-який.</param>
/// <param name="Before"><see cref="JobSummary.UpdatedAt"/> of the last job of the page before, as the list gave it.</param>
/// <param name="BeforeId">Its <see cref="JobSummary.JobId"/>: comes together with <paramref name="Before"/>.</param>
public sealed record JobListScope(
    int? ProjectId = null, string? ParentJobId = null, bool HideChildren = false, string? Kind = null,
    string? Before = null, string? BeforeId = null)
{
    /// <summary>No narrowing.</summary>
    public static readonly JobListScope None = new();
}

/// <summary>Job kinds for the filter <c>GET /jobs?kind=</c> (UAT recalc-progress, 08.11).</summary>
public static class JobListKinds
{
    /// <summary>Recalculation of the WHOLE project — the fan-out parent (without a document).</summary>
    public const string ProjectRecalculation = "projectRecalculation";

    /// <summary>Перерахунок одного документа (зокрема дочірні задачі розкладу).</summary>
    public const string DocumentRecalculation = "documentRecalculation";

    /// <summary>All known kinds.</summary>
    public static readonly string[] All = [ProjectRecalculation, DocumentRecalculation];

    /// <summary>Повний код маркера перерахунку (<c>JobProgress.JobCode</c>).</summary>
    public static readonly string RecalculationJobCode = typeof(IRecalculationJob).FullName!;

    /// <summary>The same for the formulas of an edit.</summary>
    public static readonly string FormulaRecalculationJobCode = typeof(IFormulaRecalculationJob).FullName!;

    /// <summary>
    /// Префікс цілі перерахунку проєкту: <c>IRecalculationJob~project{id}-</c>. Черга в базі пише його в
    /// <c>TargetKey</c>, Quartz — на початок <c>JobId</c>.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    public static string ProjectTargetPrefix(int projectId)
        => string.Create(
            System.Globalization.CultureInfo.InvariantCulture, $"{nameof(IRecalculationJob)}~project{projectId}-");

    /// <summary>Проєкт із ключа цілі чи ідентифікатора задачі перерахунку проєкту; <c>null</c> — не такий ключ.</summary>
    /// <param name="key"><c>TargetKey</c> або <c>JobId</c>.</param>
    /// <remarks>Also of <see cref="IProjectMonthsRecalculationJob"/> and <see cref="IUnarchiveProjectJob"/>: jobs of a project without a document.</remarks>
    public static int? ProjectIdOfTarget(string? key)
    {
        const string recalculation = nameof(IRecalculationJob) + "~project";
        const string months = nameof(IProjectMonthsRecalculationJob) + "~project";

        if (key is null)
        {
            return null;
        }

        var head = key.StartsWith(recalculation, StringComparison.Ordinal) ? recalculation
            : key.StartsWith(months, StringComparison.Ordinal) ? months
            : key.StartsWith(UnarchiveProjectTarget.KeyHead, StringComparison.Ordinal) ? UnarchiveProjectTarget.KeyHead
            : null;
        if (head is null)
        {
            return null;
        }

        var end = key.IndexOf('-', head.Length);

        return end > head.Length
               && int.TryParse(
                   key.AsSpan(head.Length, end - head.Length),
                   System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture,
                   out var id)
            ? id
            : null;
    }
}

/// <summary>Задача в переліку черги — легша за <see cref="JobStatus"/>.</summary>
/// <param name="JobId">Ідентифікатор.</param>
/// <param name="JobCode">Код задачі (тип).</param>
/// <param name="State">Стан.</param>
/// <param name="Percent">Прогрес у відсотках.</param>
/// <param name="UpdatedAt">Момент останнього оновлення в UTC.</param>
/// <param name="StartedAt">
/// Момент постановки в чергу, а після старту — момент СТАРТУ задачі в UTC
/// (<c>JobProgress.Begin</c> перезаписує його). Момент постановки — <paramref name="CreatedAt"/>.
/// </param>
/// <param name="Attempt">Номер спроби від 1; <c>null</c> — ще не стартувала (BE-08).</param>
/// <param name="CorrelationId">Кореляція з логом і запитом-постановником (BE-08).</param>
/// <param name="CreatedByDisplayName">Ім'я автора; <c>null</c> — системна задача (BE-08).</param>
/// <param name="Message">
/// Повідомлення прогресу мовою читача (BE-08). Каталог рядків вантажиться
/// ОДИН раз на весь перелік (<c>JobProgressMessageResolver.ResolveManyAsync</c>),
/// а не на кожен рядок.
/// </param>
/// <param name="CreatedAt">Перша постановка в чергу, UTC; <c>null</c> — розклад (BE-08).</param>
/// <param name="ErrorCode">Код каталогу помилок провалу (BE-08).</param>
/// <param name="DocumentId">Документ задачі; <c>null</c> — не документна (BE-08).</param>
/// <param name="MaxAttempts">
/// Спроб загалом, як у <see cref="JobStatus.MaxAttempts"/>; рядок переліку завжди
/// з журналу, тож від сховища — завжди число, <c>null</c> лише від інших реалізацій.
/// </param>
/// <param name="ResultUrl">Як <see cref="JobStatus.ResultUrl"/> (UX-09).</param>
/// <param name="CreatedByUserId">
/// Id автора; <c>null</c> — системна задача. Видимість та сама, що й
/// <paramref name="CreatedByDisplayName"/> — клієнт вирішує показ «Повторити».
/// </param>
/// <param name="EffectiveState">
/// Похідний стан для оператора (<c>SucceededWithErrors</c> — дайджест сповіщень без
/// жодної відправки, <c>JobCompletionWarning</c>); <c>null</c> — як <c>State</c>.
/// </param>
/// <param name="ProjectId">
/// Проєкт задачі: документної — проєкт її документа, перерахунку проєкту — з цілі; <c>null</c> — не відомо.
/// </param>
/// <param name="ProjectCode">Код того самого проєкту; <c>null</c> — не відомо.</param>
/// <param name="FanOutParentJobId">Батько розкладу, якщо задача — дочірня (P4); інакше <c>null</c>.</param>
/// <param name="FanOut">
/// Підсумок дочірніх задач перерахунку проєкту (як <see cref="JobStatus.FanOut"/>); <c>null</c> — інша задача.
/// </param>
/// <param name="QueuePosition">✎ PERF-10: місце в черзі перерахунку (як <see cref="JobStatus.QueuePosition"/>).</param>
/// <param name="EstimatedStartAt">✎ PERF-10: орієнтовний старт (як <see cref="JobStatus.EstimatedStartAt"/>).</param>
/// <param name="DocumentKey">
/// ✎ AC-7: бізнес-ключ документа задачі (<c>doc.Document.BusinessKey</c>) — «Мої задачі» називають документ так само,
/// як перелік документів, а не «Document 96»; <c>null</c> — не документна задача або документ видалено.
/// </param>
/// <param name="DocumentNameL10n">✎ AC-7: людська назва того самого документа; <c>null</c> — не задана.</param>
/// <param name="CanRepeat">
/// Whether the reader of the list may repeat this job: only a failed one, of a kind and with the rights that the repeat asks for. <c>null</c> - nobody asked.
/// </param>
public sealed record JobSummary(
    string JobId,
    string JobCode,
    string State,
    int Percent,
    DateTime UpdatedAt,
    DateTime StartedAt,
    int? Attempt = null,
    string? CorrelationId = null,
    string? CreatedByDisplayName = null,
    string? Message = null,
    DateTime? CreatedAt = null,
    string? ErrorCode = null,
    long? DocumentId = null,
    int? MaxAttempts = null,
    string? ResultUrl = null,
    int? CreatedByUserId = null,
    string? EffectiveState = null,
    int? ProjectId = null,
    string? ProjectCode = null,
    string? FanOutParentJobId = null,
    FanOutStatus? FanOut = null,
    int? QueuePosition = null,
    DateTime? EstimatedStartAt = null,
    string? DocumentKey = null,
    Ecr.Domain.ValueObjects.LocalizedText? DocumentNameL10n = null,
    bool? CanRepeat = null);

/// <summary>Лічильники черги фонових задач.</summary>
/// <param name="Running">Скільки задач зараз виконується (усі, без вікна).</param>
/// <param name="Queued">Скільки задач стоїть у черзі (усі, без вікна).</param>
/// <param name="Failed24h">Скільки задач завершилось провалом за останню добу.</param>
/// <param name="Succeeded24h">Скільки задач завершилось успішно за останню добу.</param>
/// <param name="AvgStartLatencyMs">
/// Середня затримка між постановкою і першим стартом (мс) для задач, що стартували
/// з першої спроби за останню добу; <c>null</c> — таких немає. Повтори не враховуються:
/// їхній інтервал містить паузу ретраю, а не очікування черги.
/// </param>
public sealed record JobsSummary(
    int Running, int Queued, int Failed24h, int Succeeded24h, long? AvgStartLatencyMs);

/// <summary>
/// The place a page of the job list goes on from: the last job already given. A place, not a number of rows to skip, so
/// that a deep page does not read and look up everything before it.
/// </summary>
/// <param name="UpdatedAt">When that job was updated (UTC).</param>
/// <param name="JobId">Its identifier: orders jobs of one moment.</param>
public sealed record JobListCursor(DateTime UpdatedAt, string JobId);

/// <summary>How many jobs the list has under its filters, all pages together.</summary>
/// <param name="Total">Number of matching jobs.</param>
public sealed record JobListCount(int Total);

/// <summary>Фонова задача.</summary>
public interface IBackgroundJob
{
    /// <summary>Runs the job. Must be idempotent and resumable.</summary>
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct);
}

/// <summary>Progress channel for long operations (anything longer than ~5 s goes to the background).</summary>
public interface IJobProgress
{
    public Task ReportAsync(int percent, string? message, CancellationToken ct);
}

/// <summary>Стан фонової задачі.</summary>
/// <param name="JobId">Ідентифікатор.</param>
/// <param name="State">Стан.</param>
/// <param name="Percent">Прогрес у відсотках.</param>
/// <param name="Message">Повідомлення прогресу.</param>
/// <param name="Error">Текст провалу.</param>
/// <param name="Attempt">Номер спроби від 1; <c>null</c> — ще не стартувала (BE-08).</param>
/// <param name="CorrelationId">Кореляція з логом і запитом-постановником (BE-08).</param>
/// <param name="MaxAttempts">
/// Скільки спроб задача має загалом: перша + автоматичні ретраї (BE-08);
/// <c>null</c> — стан не з журналу (<c>Unknown</c>/<c>Unavailable</c>).
/// </param>
/// <param name="CreatedAt">Перша постановка в чергу, UTC; <c>null</c> — розклад (BE-08).</param>
/// <param name="ErrorCode">Код каталогу помилок провалу (BE-08).</param>
/// <param name="DocumentId">Документ задачі; <c>null</c> — не документна (BE-08).</param>
/// <param name="ResultUrl">
/// Відносний шлях API до файлу результату (книга експорту) — лише для
/// <c>Succeeded</c> з файлом і читача з <c>Document.Export</c>; інакше <c>null</c> (UX-09).
/// </param>
/// <param name="CreatedByUserId">
/// Id автора; <c>null</c> — системна задача. Заповнює <c>GetJobStatusHandler</c>:
/// тіло бачить лише автор або власник <c>System.ViewHealth</c>.
/// </param>
/// <param name="FanOut">
/// Підсумок дочірніх задач, розкладених цією (P4); <c>null</c> — дочірніх немає.
/// Заповнює <c>GetJobStatusHandler</c>.
/// </param>
/// <param name="EffectiveState">
/// Похідний стан для оператора: <c>FannedOut</c> / <c>Succeeded</c> /
/// <c>SucceededWithErrors</c>; <c>null</c> — як <see cref="State"/>.
/// </param>
/// <param name="WrittenCount">
/// Скільки комірок записав <c>Succeeded</c> перерахунок формул після правки (<c>0</c> — нічого,
/// клієнт не перечитує зрізи); <c>null</c> — інша задача, ще не завершена або число невідоме
/// (AN-108 / P2-02, <c>FormulaRecalcOutcome</c>). Заповнює <c>GetJobStatusHandler</c>.
/// </param>
/// <param name="WrittenPeriods">
/// L3: періоди (<c>yyyyMM</c>, за зростанням), де <c>Succeeded</c> перерахунок формул документа справді записав
/// комірки (задача формул одна на документ, L2). <c>null</c> — невідомо (старий конверт, інша задача, нічого не
/// записано): клієнт перечитує період правки, як раніше. Заповнює <c>GetJobStatusHandler</c>.
/// </param>
/// <param name="EventRemovalBlocked">
/// D-464: <c>Succeeded</c> синк подій НЕ видалив зниклі з PI події, бо їх більше за ліміт «повної звірки» — скільки
/// і яка межа; клієнт показує «Підтвердити видалення». <c>null</c> — інша задача, не завершена чи без блокування
/// (<c>SourceEventSyncOutcome</c>). Заповнює <c>GetJobStatusHandler</c>.
/// </param>
/// <param name="QueuePosition">
/// ✎ PERF-10 (D-564c): <c>Queued</c> задача лейна перерахунку (черга в базі) — скільки задач буде взято раніше, плюс один;
/// <c>null</c> — інший стан, лейн чи режим Quartz. Заповнює <c>GetJobStatusHandler</c> (<see cref="IJobQueuePosition"/>).
/// </param>
/// <param name="EstimatedStartAt">
/// ✎ PERF-10: ОРІЄНТОВНИЙ старт (UTC) — медіана кроку за добу × кроки попереду ÷ місця; <c>null</c> — оцінити нема з чого.
/// </param>
/// <param name="ErrorDetails">
/// The whole reason when <c>error</c> had to leave entries of a list out; <c>null</c> - that one is whole, or
/// <c>errorDetailsWithheld</c>.
/// </param>
/// <param name="ErrorDetailsWithheld">
/// There is a whole reason, but the reader does not see everything in the document of the job, and the reason may name
/// such a sheet; <c>null</c> - nothing is withheld.
/// </param>
/// <param name="WaitsForPerson">
/// The service does not start this failed job again by itself, because its process has ended too often while it ran. It is kept until a person
/// starts it again or cancels it; <c>null</c> - any other job.
/// </param>
public sealed record JobStatus(
    string JobId,
    string State,
    int Percent,
    string? Message,
    string? Error,
    int? Attempt = null,
    string? CorrelationId = null,
    int? MaxAttempts = null,
    DateTime? CreatedAt = null,
    string? ErrorCode = null,
    long? DocumentId = null,
    string? ResultUrl = null,
    int? CreatedByUserId = null,
    FanOutStatus? FanOut = null,
    string? EffectiveState = null,
    int? WrittenCount = null,
    IReadOnlyList<int>? WrittenPeriods = null,
    Integration.SourceEvents.SourceEventRemovalBlock? EventRemovalBlocked = null,
    int? QueuePosition = null,
    DateTime? EstimatedStartAt = null,
    string? ErrorDetails = null,
    bool? ErrorDetailsWithheld = null,
    bool? WaitsForPerson = null);

/// <summary>Ідентифікатор поточної задачі; його несе канал прогресу воркера.</summary>
/// <remarks>Потрібен задачі, що розкладає роботу на дочірні, щоб позначити їх своїм <c>JobId</c>.</remarks>
public interface IJobIdentity
{
    /// <summary>Ідентифікатор задачі, що виконується.</summary>
    public string JobId { get; }
}

/// <summary>
/// Підсумок дочірніх задач розкладу (P4 ФВ-9.8): скільки розкладено і що з ними зараз.
/// </summary>
/// <param name="Total">Скільки дочірніх задач позначено цим батьком.</param>
/// <param name="Queued">У черзі.</param>
/// <param name="Running">Виконуються.</param>
/// <param name="Succeeded">Виконано.</param>
/// <param name="Failed">Провалено або скасовано.</param>
/// <param name="SkippedSheets">
/// ✎ UAT recalc-progress: скільки затверджених аркушів дочірні задачі пропустили (сума <c>skipped</c> їхніх
/// підсумків <c>jobs.recalcSheetLog</c>); числа цих аркушів не змінено.
/// </param>
/// <remarks>
/// ⛔ Батьківська задача завершується, коли лише РОЗКЛАДЕНО дочірні, — це не
/// «пораховано». Похідний стан рахується при читанні (схеми немає): батьківський
/// збережений стан лишається <c>Succeeded</c> і не займає слот пулу.
/// </remarks>
public sealed record FanOutStatus(int Total, int Queued, int Running, int Succeeded, int Failed, int SkippedSheets = 0)
{
    /// <summary>Fanned out, children not finished yet.</summary>
    public const string StateFannedOut = "FannedOut";

    /// <summary>All children succeeded.</summary>
    public const string StateSucceeded = "Succeeded";

    /// <summary>All children finished, but some with errors.</summary>
    public const string StateSucceededWithErrors = "SucceededWithErrors";

    /// <summary>Похідний стан батька за його збереженим станом.</summary>
    /// <param name="parentState">Збережений стан батька.</param>
    public string EffectiveStateOf(string parentState)
    {
        if (!string.Equals(parentState, "Succeeded", StringComparison.Ordinal))
        {
            return parentState;
        }

        if (Queued + Running > 0 || Succeeded + Failed < Total)
        {
            return StateFannedOut;
        }

        return Failed > 0 ? StateSucceededWithErrors : StateSucceeded;
    }
}

/// <summary>
/// Marker of a recalculation job.
/// </summary>
/// <remarks>
/// ⚠ Needed because <see cref="IBackgroundJobScheduler.EnqueueAsync{TJob}"/>
/// is constrained by <c>where TJob : IBackgroundJob</c>, while the concrete jobs live in
/// <c>Ecr.Infrastructure</c>, which <c>Ecr.Application</c> does not see and should not
/// see. The marker lets a use case name the job without knowing its implementation.
/// </remarks>
public interface IRecalculationJob : IBackgroundJob;

/// <summary>
/// Marker of the cascade recalculation job of TEMPLATE FORMULAS.
/// </summary>
/// <remarks>
/// ⛔ A separate marker, not the same as for methodologies. Template formula results
/// live in <c>doc.CellValue</c> with <c>IsCalculated = 1</c>, methodology results
/// — in <c>calc.CalculationResult</c> (<c>D-69</c>). Before this
/// marker a cell edit enqueued a METHODOLOGY job with a body that
/// it does not understand: parsing gave zeros, and the job did nothing (<c>A7-63</c>).
/// <para>
/// ⛔ O1 (I2 ФВ-9.8): ставиться через <see cref="IBackgroundJobScheduler.EnqueueCoalescedAsync{TJob}"/>
/// на ціль <see cref="FormulaRecalculationTarget.Of"/>, і злиття цієї задачі —
/// ОСОБЛИВЕ: масив <c>cells</c> payload нової постановки ДОПИСУЄТЬСЯ в задачу, що
/// чекає (<see cref="FormulaRecalculationTarget.MergedArrayPath"/>), а не
/// відкидається. Змінені комірки — насіння каскаду; загублена комірка означала б
/// непораховану формулу.
/// </para>
/// </remarks>
public interface IFormulaRecalculationJob : IBackgroundJob;

/// <summary>Merge target of incremental formula jobs (O1, I2 FR-9.8).</summary>
public static class FormulaRecalculationTarget
{
    /// <summary>Payload array that the merge combines rather than discards.</summary>
    public const string MergedArrayPath = "$.cells";

    /// <summary>Ціль «документ × період × автор».</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="createdByUserId">Автор постановки; <c>null</c> — системна (імпорт).</param>
    /// <returns>Ключ цілі.</returns>
    /// <remarks>
    /// ⚠ Префікс — той самий, що в <c>RecalculateDocumentHandler.TargetOf</c>
    /// (<c>doc{id}-p{period}</c>), із суфіксом <c>-formula</c>: тип задачі однаково
    /// входить у <c>TargetKey</c>, суфікс лише робить ціль читабельною в журналі.
    /// <para>
    /// ⛔ Автор — у цілі, і це межа доступу, а не косметика. PATCH віддає клієнтові
    /// <c>JobId</c> задачі, яку той опитує; стан ЧУЖОЇ задачі
    /// <c>GetJobStatusHandler</c> без <c>System.ViewHealth</c> не показує (Q-156).
    /// Злиття правок двох людей в одну задачу дало б другому <c>403</c> на його ж
    /// збереженні. Двоє редакторів одного документо-періоду — дві задачі, і лок
    /// документа серіалізує їх так само, як і раніше.
    /// </para>
    /// <para>
    /// ✎ L2 (recalc-latency): the target is now "document × author" (<c>doc{id}-formula[-u{user}]</c>) — ONE formula
    /// job per document, which walks all affected periods under one lock. <paramref name="periodKey"/>
    /// is left in the signature so as not to touch all enqueuers, but it no longer goes into the key: the period is carried by
    /// each cell of the <c>cells</c> array (<c>RecalculationSeed.PeriodKey</c>), and the job body has only a fallback
    /// period for cells without a mark.
    /// </para>
    /// </remarks>
    public static string Of(long documentId, int periodKey, int? createdByUserId)
        => OfDocument(documentId, createdByUserId);

    /// <summary>Ціль «документ × автор»: <c>doc{id}-formula[-u{user}]</c>.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="createdByUserId">Автор постановки; <c>null</c> — системна.</param>
    public static string OfDocument(long documentId, int? createdByUserId)
        => createdByUserId is { } user
            ? string.Create(
                System.Globalization.CultureInfo.InvariantCulture, $"doc{documentId}-formula-u{user}")
            : string.Create(
                System.Globalization.CultureInfo.InvariantCulture, $"doc{documentId}-formula");
}

/// <summary>Маркер задачі експорту документа у <c>.xlsx</c>.</summary>
/// <remarks>
/// The same technique as <see cref="IRecalculationJob"/>: a use case names the
/// job without knowing that its implementation lives in <c>Ecr.Infrastructure</c> and
/// relies on the Excel adapter.
/// </remarks>
public interface IExcelExportJob : IBackgroundJob;

/// <summary>
/// Маркер задачі застосування ВЕЛИКОГО імпорту з <c>.xlsx</c> (директива №11,
/// T10 #45).
/// </summary>
/// <remarks>
/// ⚠ Separate from <see cref="IExcelExportJob"/>, although both are Excel: applying
/// an import reads the diff built EARLIER (<c>previewToken</c>) and writes through the
/// ordinary <c>PatchCellsHandler</c> path, whereas the export only reads and
/// builds a workbook. A shared marker would force the job to parse payloads of two
/// different shapes.
/// </remarks>
public interface IExcelImportJob : IBackgroundJob;

/// <summary>
/// Маркер задачі переносу проєкту на нову версію шаблону у фоні (ФВ-7.5, D-2 RC15B).
/// </summary>
/// <remarks>
/// ⚠ The same technique as <see cref="IExcelImportJob"/>: a use case names the job,
/// without knowing that its implementation lives in <c>Ecr.Infrastructure</c>. Moving a large
/// project (millions of values) takes tens of minutes — a synchronous HTTP request of such
/// duration is cut off by proxies and the browser, and the execution stays opaque.
/// </remarks>
public interface IMigrateDocumentVersionJob : IBackgroundJob;

/// <summary>
/// Маркер задачі перенесення зібраних точок у комірки (<c>D-118</c>).
/// </summary>
/// <remarks>
/// ⚠ Needed for the same reason as the other markers: the scheduler
/// accepts a TYPE, and the application layer does not see implementations from infrastructure.
/// </remarks>
public interface IMaterializeCollectedDataJob : IBackgroundJob
{
    /// <summary>The same work for a caller who has to know whether the values are in.</summary>
    /// <param name="payload">Task of one table instance.</param>
    /// <param name="progress">Progress.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>true</c> - a row of the table instance was changed at every attempt, and its value is not written.</returns>
    public Task<bool> WriteAsync(object payload, IJobProgress progress, CancellationToken ct);
}

/// <summary>Маркер задачі збору із зовнішнього джерела.</summary>
public interface ICollectionJob : IBackgroundJob;

/// <summary>
/// Marker of the nightly consistency check — so that it can be run ON
/// DEMAND (<c>BE-30</c>, "Run check now").
/// </summary>
/// <remarks>
/// ⚠ Needed for the same reason as the other markers: the implementation lives in
/// <c>Ecr.Infrastructure</c>, which the application layer does not see.
/// <para>
/// ⚠ Розклад (<c>RecurringScheduleService</c>) ставить ТУ САМУ задачу за
/// конкретним типом, а не за цим маркером, і <c>JobCode</c> у
/// <c>itg.JobProgress</c> — це повне ім'я типу, яким задачу поставили. Тобто
/// назв у черзі ДВІ, і той, хто шукає перевірку серед незавершених задач, має
/// впізнавати обидві (<c>RunConsistencyCheckHandler.IsConsistencyCheckCode</c>).
/// </para>
/// </remarks>
public interface IConsistencyCheckJob : IBackgroundJob;

/// <summary>
/// Marker of the orphaned-rows scan — so that it can be enqueued ONCE
/// after a manual period reopen (<c>ReopenPeriodHandler</c>).
/// </summary>
/// <remarks>
/// ⚠ The implementation (<c>OrphanScanJob</c>) lives in <c>Ecr.Infrastructure</c>, which the
/// application layer does not see. The nightly schedule and the system Reopen in
/// <c>PeriodStateJob</c> enqueue THE SAME job by the concrete type.
/// </remarks>
public interface IOrphanScanJob : IBackgroundJob;
