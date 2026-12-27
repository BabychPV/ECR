// src/Ecr.Application/Ports/ICalculationTrigger.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Automatic recalculation of a document's methodologies for a period after
/// new data landed in its cells without human involvement (HSE301 §4.5, V-5 → <c>D-174</c>).
/// </summary>
/// <remarks>
/// ⛔ The port exists so that enqueueing an auto-recalculation lives in ONE place. Callers are
/// <c>MaterializeCollectedDataJob</c> (A4), then <c>RowWindowFetchJob</c> (A1) and
/// event synchronization (A5b).
/// <para>
/// ⚠ Власної дедуплікації тригер НЕ має: задача ставиться маркером
/// (<see cref="IRecalculationJob"/>) зі сталою ціллю на «документ × період»
/// (✎ B83: своєю, <c>CalculationTrigger.AutoTargetOf</c>, а не ціллю кнопки — щоб злиття
/// не губило позначку поданих), а дублікати зливає сама черга без витіснення
/// (<see cref="IBackgroundJobScheduler.EnqueueCoalescedAsync{TJob}"/>): виконувана
/// задача не переривається, нова стає ПІСЛЯ неї.
/// </para>
/// <para>
/// ⛔ Call ONCE per run of the caller job, not per entity, field or
/// cell: even with merging, a call in a loop is extra database round-trips, and
/// <see cref="IBackgroundJobScheduler.EnqueueExclusiveAsync{TJob}"/> is forbidden here altogether —
/// it displaces a running recalculation of a hot document.
/// </para>
/// </remarks>
public interface ICalculationTrigger
{
    /// <summary>
    /// Whether enqueueing goes into the CURRENT transaction of the caller's context (a database queue,
    /// <see cref="IBackgroundJobScheduler.EnlistsInCallerTransaction"/>, MI-02 (c)).
    /// </summary>
    /// <remarks>
    /// ⛔ F2-04 (audit R11): <c>true</c> — enqueueing is done INSIDE the transaction that changed the data (deletion of
    /// event rows), as the last statement: a failure rolls back the data too, and what is committed always has a job. <c>false</c>
    /// (in-memory Quartz) — the job starts before the commit and would read old data, so enqueue AFTER the
    /// commit. Default <c>false</c> — the behavior that existed before F2-04.
    /// </remarks>
    public bool EnlistsInCallerTransaction => false;

    /// <summary>
    /// Enqueues a document recalculation for a period after a PI collection or event sync, if the period is writable.
    /// ✎ B83: like dependents (B63) — only approved sheets are skipped, submitted ones are recalculated with a mark.
    /// </summary>
    /// <param name="documentId">Document whose cells received new data.</param>
    /// <param name="periodKey">Period of the write.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Ідентифікатор поставленої задачі; <c>null</c> — задачу не поставлено: період
    /// не знайдено, він ще <c>Scheduled</c>, закритий, проєкт архівований (B97) або затверджено всі аркуші.
    /// </returns>
    public Task<string?> RequestAsync(long documentId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ integ-calc-trigger-batch (D-118, batch): <see cref="RequestAsync(long, PeriodKey, CancellationToken)"/> for many
    /// "document × period" pairs in one call — a PI sync batch, opening a project period. Which pairs are enqueued and with what —
    /// the same as one by one (B79/B83: only approved ones are not recalculated); only HOW the decision data is read differs:
    /// a constant number of round-trips per batch, not per document.
    /// </summary>
    /// <param name="targets">Pairs; duplicates are merged (the queue would merge them into one job anyway).</param>
    /// <param name="origins">What caused the recalculation; required, so that a changed setting cannot be forgotten.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Enqueued jobs by pair; pairs without a job are absent.</returns>
    /// <remarks>The default implementation is one by one (test fakes); the real one is <c>CalculationTrigger</c>.</remarks>
    public async Task<IReadOnlyDictionary<CalculationTarget, string>> RequestManyAsync(
        IReadOnlyCollection<CalculationTarget> targets, CascadeOrigins origins, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var queued = new Dictionary<CalculationTarget, string>();
        foreach (var target in targets.Distinct())
        {
            if (await RequestAsync(target.DocumentId, target.PeriodKey, ct).ConfigureAwait(false) is { } jobId)
            {
                queued[target] = jobId;
            }
        }

        return queued;
    }

    /// <summary>
    /// F104: the same, by a writer that says which months of the pages it has changed. Without them the readers of a source document are asked for
    /// the whole year.
    /// </summary>
    /// <param name="targets">Pairs; duplicates are merged.</param>
    /// <param name="sourceMonths">Months 1-12 a number was taken from; 0 - the months a page holds, enough for a writer that takes nothing away.</param>
    /// <param name="origins">What caused the recalculation.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Enqueued jobs by pair; pairs without a job are absent.</returns>
    /// <remarks>The default implementation (test fakes) drops the months: the whole year.</remarks>
    public Task<IReadOnlyDictionary<CalculationTarget, string>> RequestManyAsync(
        IReadOnlyCollection<CalculationTarget> targets, IReadOnlyCollection<int> sourceMonths, CascadeOrigins origins, CancellationToken ct)
        => RequestManyAsync(targets, origins, ct);

    /// <summary>
    /// The pairs <see cref="RequestManyAsync(IReadOnlyCollection{CalculationTarget}, CascadeOrigins, CancellationToken)"/> would enqueue, without enqueueing: the period is open (or closed inside the project
    /// window), the project is not archived and not every sheet of the document is approved. Same batched reads.
    /// </summary>
    /// <param name="targets">Pairs; duplicates are merged.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>No default implementation: a trigger that silently kept every pair would mark closed and approved months.</remarks>
    public Task<IReadOnlyList<CalculationTarget>> FilterRecalculableAsync(
        IReadOnlyCollection<CalculationTarget> targets, CancellationToken ct);

    /// <summary>
    /// ✎ D-577 (Q2, рішення людини 26.11: «автоперерахунок методологій після правок — так, тихо»): те саме, що
    /// <see cref="RequestAsync(long, PeriodKey, CancellationToken)"/>, після ПРАВКИ людини, з відкладенням (вікно злиття
    /// сплеску правок). Ціль — та сама <c>-auto</c>: одна задача в черзі на документ і період, хоч би скільки правок.
    /// </summary>
    /// <param name="documentId">Документ правки.</param>
    /// <param name="periodKey">Період правки.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор задачі; <c>null</c> — у період писати не можна (закритий, не відкритий, архів, затверджено все).</returns>
    /// <remarks>Типова реалізація (тестові заглушки) — нічого не ставить.</remarks>
    public Task<string?> RequestAfterEditAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
        => Task.FromResult<string?>(null);

    /// <summary>
    /// ✎ M5 (D-442, human decision 26.11): the same with the sheets edited by the approver of the current step — auto-recalculation does not
    /// put "recalculated after submission" marks on them.
    /// </summary>
    /// <param name="documentId">Документ правки.</param>
    /// <param name="periodKey">Період правки.</param>
    /// <param name="approverSheetDefIds">Аркуші правки погоджувача; <c>null</c> — звичайна правка.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор задачі; <c>null</c> — не поставлено.</returns>
    public Task<string?> RequestAfterEditAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int>? approverSheetDefIds, CancellationToken ct)
        => RequestAfterEditAsync(documentId, periodKey, ct);

    /// <summary>
    /// ✎ P-1201-LIMITS (human decision 01.12): the same for an ADMINISTRATOR edit in a closed period — only this document and period are calculated without
    /// reopening; archive and "all approved" refuse, as always.
    /// </summary>
    /// <param name="documentId">Документ правки.</param>
    /// <param name="periodKey">Закритий період правки.</param>
    /// <param name="approverSheetDefIds">Аркуші правки погоджувача; <c>null</c> — звичайна правка.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор задачі; <c>null</c> — не поставлено.</returns>
    /// <remarks>Типова реалізація (тестові заглушки) — нічого не ставить.</remarks>
    public Task<string?> RequestAfterClosedEditAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int>? approverSheetDefIds, CancellationToken ct)
        => Task.FromResult<string?>(null);

    /// <summary>
    /// ✎ P-1204-ISSUES-ONE-SOURCE (AC-3, інваріант): автоперерахунок після правки в період, у який людина справді ЗАПИСАЛА.
    /// Правка закомічена ⇒ її дозволено ⇒ перерахунок аркушів правки за цей період дозволено
    /// (<c>RecalculationWritePolicy.Check</c>; ✎ recalc-window: місяць у вікні проєкту, зокрема закритий для вводу, — увесь
    /// документ за період): відкритий — як <see cref="RequestAfterEditAsync(long, PeriodKey, IReadOnlyCollection{int}?, CancellationToken)"/>;
    /// закритий поза вікном — лише аркуші <paramref name="editedSheetDefIds"/> (по задачі на аркуш), інші закриті місяці не чіпаються.
    /// </summary>
    /// <param name="documentId">Документ правки.</param>
    /// <param name="periodKey">Період правки (насіння).</param>
    /// <param name="editedSheetDefIds">Аркуші правки; <c>null</c> — невідомо (закритий — увесь документ за період).</param>
    /// <param name="approverSheetDefIds">Аркуші правки погоджувача; <c>null</c> — звичайна правка.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор (останньої) задачі; <c>null</c> — не поставлено.</returns>
    /// <remarks>Типова реалізація (тестові заглушки) — як звичайна правка.</remarks>
    public Task<string?> RequestAfterEditInPeriodAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int>? editedSheetDefIds,
        IReadOnlyCollection<int>? approverSheetDefIds, CancellationToken ct)
        => RequestAfterEditAsync(documentId, periodKey, approverSheetDefIds, ct);

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): те саме, що <see cref="RequestAsync(long, PeriodKey, CancellationToken)"/>, для власного
    /// перерахунку РІЧНОГО/КВАРТАЛЬНОГО документа-джерела після правки — з місяцями правки, які прогін донесе до каскаду
    /// споживачів (злиття постановок — об'єднанням; постановка без місяців — увесь рік).
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sourceMonths">Місяці правки (1–12) у межах періоду.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Як у <see cref="RequestAsync(long, PeriodKey, CancellationToken)"/>.</returns>
    /// <remarks>Реалізація без підтримки місяців (тестові заглушки) — без них: увесь рік, як доти.</remarks>
    public Task<string?> RequestAsync(long documentId, PeriodKey periodKey, IReadOnlyCollection<int> sourceMonths, CancellationToken ct)
        => RequestAsync(documentId, periodKey, ct);

    /// <summary>
    /// integ-recalc-queue: the source document's own recalculation after a PERSON's edit. The job carries that origin to the
    /// cascade of its consumers, which the queue then treats like a person's work (<see cref="QueueYieldRule"/>).
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="sourceMonths">Months of the edit, as in the overload above; <c>null</c> - the whole period.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>As <see cref="RequestAsync(long, PeriodKey, CancellationToken)"/>.</returns>
    /// <remarks>Default (test fakes) - without the origin.</remarks>
    public Task<string?> RequestAfterPersonEditAsync(
        long documentId, PeriodKey periodKey, IReadOnlyCollection<int>? sourceMonths, CancellationToken ct)
        => sourceMonths is null
            ? RequestAsync(documentId, periodKey, ct)
            : RequestAsync(documentId, periodKey, sourceMonths, ct);

    /// <summary>
    /// B63: enqueues a recalculation of a document DEPENDENT on a changed registry or source document (RT-25, HSE400 3b,
    /// FLERT F6) — only approved sheets are skipped, submitted ones are recalculated with a mark for the approver.
    /// </summary>
    /// <param name="documentId">Залежний документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Ідентифікатор задачі; <c>null</c> — період не знайдено, <c>Scheduled</c>, закритий, проєкт архівований (B97)
    /// або затверджено всі аркуші.
    /// </returns>
    /// <remarks>The default implementation — as <see cref="RequestAsync(long, PeriodKey, CancellationToken)"/> (for test fakes); the real one is <c>CalculationTrigger</c>.</remarks>
    public Task<string?> RequestDependentsAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
        => RequestAsync(documentId, periodKey, ct);

    /// <summary>
    /// B179 L2: the same as <see cref="RequestDependentsAsync(long, PeriodKey, CancellationToken)"/>, but with a link
    /// of the source chain: the recalculation of a consumer that is itself a source will carry it further (the ceiling
    /// <see cref="RegistryImpactRecalculationRequest.MaxHops"/>).
    /// </summary>
    /// <param name="documentId">Залежний документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sourceHop">Ланка (≥ 1 для залежного від зміненого джерела).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Як у <see cref="RequestDependentsAsync(long, PeriodKey, CancellationToken)"/>.</returns>
    /// <remarks>Типова реалізація ланку відкидає (фейки тестів); справжня — <c>CalculationTrigger</c>.</remarks>
    public Task<string?> RequestDependentsAsync(long documentId, PeriodKey periodKey, int sourceHop, CancellationToken ct)
        => RequestDependentsAsync(documentId, periodKey, ct);

    /// <summary>
    /// B80 N5 (D-554, human decision 19.11): the same as
    /// <see cref="RequestDependentsAsync(long, PeriodKey, int, CancellationToken)"/>, but with an EXPLICIT override
    /// by an administrator: APPROVED sheets are recalculated too. The right to override is checked by the endpoint that enabled it.
    /// </summary>
    /// <param name="documentId">Залежний документ.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="sourceHop">Ланка ланцюжка джерел.</param>
    /// <param name="approvedOverride">Перекриття: хто й чому (журнал записів аркушів); <c>null</c> — як без нього.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Як у <see cref="RequestDependentsAsync(long, PeriodKey, CancellationToken)"/>.</returns>
    /// <remarks>Типова реалізація перекриття відкидає (фейки тестів); справжня — <c>CalculationTrigger</c>.</remarks>
    public Task<string?> RequestDependentsAsync(
        long documentId, PeriodKey periodKey, int sourceHop, ApprovedRecalculationOverride? approvedOverride, CancellationToken ct)
        => RequestDependentsAsync(documentId, periodKey, sourceHop, ct);

    /// <summary>
    /// ✎ PERF-06 (<c>D-566</c>): whether the trigger enqueues the cascade from an edit of a source document as ONE job per consumer document and
    /// year with the periods merged (<see cref="RequestSourceCascadeAsync"/>); <c>false</c> — period by period
    /// (<see cref="RequestDependentsAsync(long, PeriodKey, int, CancellationToken)"/>), as before D-566.
    /// </summary>
    /// <remarks>Default <c>false</c> (test fakes); the real trigger — depends on the queue (<see cref="IBackgroundJobScheduler.MergesCascadePeriods"/>).</remarks>
    public bool CoalescesCascadePeriods => false;

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): whether the own recalculation of a yearly/quarterly source carries the edit months (merging — by union).
    /// </summary>
    /// <remarks>Default <c>false</c> (test fakes); the real trigger — depends on the queue (<see cref="IBackgroundJobScheduler.MergesSourceMonths"/>).</remarks>
    public bool CarriesSourceMonths => false;

    /// <summary>
    /// ✎ PERF-06 (<c>D-566</c>, human decision 22.11): the B179 cascade from an edit of a source document — ONE job per consumer document
    /// and year, which calculates only <paramref name="periodKeys"/> (the periods that read the changed source months) and later months that
    /// read their calculated numbers. Enqueues within the cascade window (<c>CalculationTrigger.CascadeDebounce</c>) are merged with a
    /// UNION of periods; a chain that is already running appends new periods without going back to the first month.
    /// </summary>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="year">Календарний рік періодів.</param>
    /// <param name="periodKeys">Періоди споживача (ключі <c>yyyyMM</c> року <paramref name="year"/>).</param>
    /// <param name="sourceHop">Ланка ланцюжка джерел (≥ 1).</param>
    /// <param name="origins">What caused the cascade; required, so that a changed setting cannot be forgotten (review N3).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Задача і періоди, які вона рахуватиме; без задачі — жоден період не дозволяє запису.</returns>
    /// <remarks>Типова реалізація — поперіодно (фейки тестів).</remarks>
    public async Task<SourceCascadeEnqueued> RequestSourceCascadeAsync(
        long documentId, int year, IReadOnlyCollection<int> periodKeys, int sourceHop, CascadeOrigins origins, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        string? last = null;
        var queued = new List<int>();
        foreach (var period in periodKeys.Distinct().Order())
        {
            if (await RequestDependentsAsync(documentId, new PeriodKey(period), sourceHop, ct).ConfigureAwait(false) is { } jobId)
            {
                last = jobId;
                queued.Add(period);
            }
        }

        return new SourceCascadeEnqueued(last, queued);
    }

    /// <summary>
    /// Whether <see cref="RequestSourceCascadesAsync"/> really is one request. <c>false</c> - it goes document by document (the in-memory
    /// queue, test fakes), and a caller that has to tell the documents apart when one fails asks for them itself.
    /// </summary>
    public bool RequestsCascadesInBatch => false;

    /// <summary>
    /// <see cref="RequestSourceCascadeAsync"/> for many documents: the same jobs with the same months, target, payload and delay. The
    /// number of commands depends on the number of months, not of documents.
    /// </summary>
    /// <param name="targets">Document and period pairs; duplicates are merged.</param>
    /// <param name="sourceHop">Link of the source chain (≥ 1).</param>
    /// <param name="origins">What caused the cascade.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>One answer per document and year.</returns>
    /// <remarks>The default implementation is one by one (test fakes); the real one is <c>CalculationTrigger</c>.</remarks>
    public async Task<IReadOnlyList<SourceCascadeEnqueued>> RequestSourceCascadesAsync(
        IReadOnlyCollection<CalculationTarget> targets, int sourceHop, CascadeOrigins origins, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var answers = new List<SourceCascadeEnqueued>();
        foreach (var months in targets.Distinct().GroupBy(t => (t.DocumentId, t.PeriodKey.Year)).OrderBy(g => g.Key.DocumentId).ThenBy(g => g.Key.Year))
        {
            answers.Add(await RequestSourceCascadeAsync(
                    months.Key.DocumentId, months.Key.Year, [.. months.Select(t => t.PeriodKey.Value)], sourceHop, origins, ct)
                .ConfigureAwait(false));
        }

        return answers;
    }
}

/// <summary>✎ integ-calc-trigger-batch: пара «документ × період» пакетної постановки (<see cref="ICalculationTrigger.RequestManyAsync(IReadOnlyCollection{CalculationTarget}, CascadeOrigins, CancellationToken)"/>).</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="PeriodKey">Період.</param>
public readonly record struct CalculationTarget(long DocumentId, PeriodKey PeriodKey);

/// <summary>✎ PERF-06 (<c>D-566</c>): результат постановки каскаду від правки документа-джерела.</summary>
/// <param name="JobId">Задача; <c>null</c> — не поставлено (жоден період не дозволяє запису).</param>
/// <param name="Periods">Періоди, які задача рахуватиме (дозволені до запису, без покритих «з затвердженими»).</param>
public sealed record SourceCascadeEnqueued(string? JobId, IReadOnlyList<int> Periods);

/// <summary>
/// B80 N5 (D-554): явне перекриття «перерахувати також затверджені залежні» — лише адміністратор з правом
/// <c>Calculation.RecalculateApprovedDependents</c>; причина обов'язкова й іде в журнал записів аркушів.
/// </summary>
/// <param name="UserId">Who enabled the override.</param>
/// <param name="Reason">Reason (not empty).</param>
/// <param name="ImpactHash">
/// Fingerprint of the impact the person confirmed (<see cref="SourceImpact.Hash"/>): a recalculation started later checks that the
/// approved dependents are still exactly these; <c>null</c> - not known.
/// </param>
/// <param name="ConfirmedAt">
/// When the person confirmed (UTC): a month approved later was not confirmed and is not rewritten; <c>null</c> - not known (jobs
/// queued before this field existed).
/// </param>
public sealed record ApprovedRecalculationOverride(
    int UserId, string Reason, string? ImpactHash = null, DateTime? ConfirmedAt = null);

/// <summary>integ-recalc-queue: what caused a recalculation the system queues; the queue treats them differently.</summary>
[Flags]
public enum CascadeOrigins
{
    /// <summary>A number of a source document, changed by the system.</summary>
    System = 0,

    /// <summary>A person's edit of the source: a person waits for the numbers (<see cref="QueueYieldRule"/>).</summary>
    PersonEdit = 1,

    /// <summary>
    /// A setting the calculation reads: a published methodology version, another template version of the document, a registry, the
    /// state of a source. A chain that already runs has read the old one, so it never does this cascade's work.
    /// </summary>
    SettingsChanged = 2,
}
