// src/Ecr.Infrastructure/Jobs/QuartzDocumentFifo.cs
using Ecr.Application.Ports;
using Quartz;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ M11 (репетиція W15z, JQ-FIFO у режимі Quartz): перерахунки документа (<see cref="IRecalculationJob"/>)
/// стартують у порядку ПОСТАНОВКИ — задача документа не стартує, поки в цьому планувальнику чекає чи виконується
/// раніше поставлена задача перерахунку того самого документа.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Чому окремо від лока документа (<see cref="RecalculationDocumentLock"/>). Лок серіалізує прогони, але не
/// впорядковує: задача, що не дочекалась лока, відкладається новим триґером (<see cref="RecalculationDocumentLock.DeferDelay"/>),
/// а постановка, що прийшла у вільну мить, бере лок одразу. W15z: правка HSE400 у жовтні поставила залежні Land
/// <c>p202610</c> (EnqueueSeq 39) і <c>p202611</c> (40); 39 чекав лок і відклався, 40 прийшов у мить звільнення й
/// стартував першим (21:46:34 проти 21:46:44). Дві постановки однієї мілісекунди (29/30) — порядок вирішував GUID у
/// ключі триґера (<c>RAMJobStore</c> сортує однаковий час спрацювання за ключем). Черга в базі цього не має
/// (<c>ORDER BY AvailableAt, EnqueueSeq, JobId</c> і <c>DocumentExclusion</c>), Quartz — тепер теж.
/// </para>
/// <para>
/// ⚠ Порядок — лічильник процесу (<see cref="NextSequence"/>) у даних задачі, а не <c>itg.JobProgress.EnqueueSeq</c>:
/// сховище прогресу для адаптера необов'язкове, а черга Quartz однаково в пам'яті процесу. Злиття в задачу, що чекає
/// (<c>EnqueueCoalesced</c>), нового номера не дає — вона лишається на своєму місці, як злиття в базі.
/// </para>
/// <para>
/// ⚠ «Чекає» — є триґер (зокрема відкладення чи пауза ретраю) або виконується зараз. Задача, що впала остаточно
/// (дурабельна деталь без триґера), і знята з черги нікого не тримають — мертвої голови немає. Перерахунок, який
/// натиснула людина (<see cref="RecalculationJob.IsManualPress"/>), не стоїть за системними — як прохід «спершу
/// ручні» черги в базі; за ним — стоять.
/// </para>
/// </remarks>
public static class QuartzDocumentFifo
{
    /// <summary>Ключ документа задачі в <c>JobDataMap</c>.</summary>
    public const string DocumentKey = "ecr.fifoDocumentId";

    /// <summary>Ключ номера постановки в <c>JobDataMap</c>.</summary>
    public const string SequenceKey = "ecr.fifoSequence";

    /// <summary>Через скільки повторити задачу, що стоїть за ранішою задачею документа.</summary>
    public static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(2);

    private static long last;

    /// <summary>Наступний номер постановки (строго зростає в процесі).</summary>
    public static long NextSequence() => Interlocked.Increment(ref last);

    /// <summary>Чи діє порядок на задачу з цим кодом (<c>JobCodeKey</c>).</summary>
    /// <param name="jobCode">Повне ім'я типу-маркера задачі.</param>
    public static bool AppliesTo(string? jobCode)
        => string.Equals(jobCode, JobListKinds.RecalculationJobCode, StringComparison.Ordinal);

    /// <summary>
    /// ✎ Огляд b11 (MEDIUM-3): індекс задач, що чекають, — планувальник × документ → номери постановки за зростанням. Доти
    /// кожен старт (і кожна повторна перевірка за 2 с) перебирав УСІ ключі планувальника з <c>GetJobDetail</c> на кожен —
    /// O(N²) під замком <c>RAMJobStore</c> на 200 споживачах × 12 періодах.
    /// </summary>
    private static readonly Lock IndexGate = new();

    private static readonly Dictionary<(string Scheduler, long Document), SortedDictionary<long, string>> Index = [];

    private static readonly Dictionary<(string Scheduler, string JobId), (long Document, long Sequence, long Generation, bool Scheduling)> ByJob = [];

    private static long generations;

    /// <summary>Скільки задач у індексі (тести).</summary>
    internal static int IndexedCount
    {
        get
        {
            lock (IndexGate)
            {
                return ByJob.Count;
            }
        }
    }

    /// <summary>Задача стала в чергу (постановка чи ручний перезапуск).</summary>
    /// <param name="scheduler">Ім'я планувальника.</param>
    /// <param name="detail">Деталь задачі з документом і номером (<see cref="DocumentKey"/>, <see cref="SequenceKey"/>).</param>
    /// <returns>
    /// ✎ Огляд b11-2 (E): покоління запису (кожен <see cref="Track"/> — нове); <c>0</c> — задача поза порядком. Перевірка, що
    /// викидає «мертву» голову, знімає лише ТЕ покоління, яке бачила, — перезапуск, що встиг повернути задачу, не губиться.
    /// </returns>
    /// <remarks>⛔ Кличеться ДО <c>ScheduleJob</c> (постановка, перезапуск): інакше пізніша задача могла стартувати раніше, ніж
    /// раніша потрапила в індекс. Збій планування — <see cref="Forget"/>.</remarks>
    public static long Track(string scheduler, IJobDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        if (!TryRead(detail.JobDataMap, out var document, out var sequence))
        {
            return 0;
        }

        lock (IndexGate)
        {
            if (!Index.TryGetValue((scheduler, document), out var queue))
            {
                Index[(scheduler, document)] = queue = [];
            }

            var generation = ++generations;
            queue[sequence] = detail.Key.Name;
            ByJob[(scheduler, detail.Key.Name)] = (document, sequence, generation, true);
            return generation;
        }
    }

    /// <summary>
    /// Планування покоління <paramref name="generation"/> завершено (<c>ScheduleJob</c> повернувся): до цього запис вважається
    /// таким, що чекає, і перевірка голови його не викидає (триґера ще може не бути).
    /// </summary>
    public static void Scheduled(string scheduler, string jobId, long generation)
    {
        lock (IndexGate)
        {
            if (ByJob.TryGetValue((scheduler, jobId), out var entry) && entry.Generation == generation)
            {
                ByJob[(scheduler, jobId)] = entry with { Scheduling = false };
            }
        }
    }

    /// <summary>Покоління запису задачі; <c>0</c> — немає (тести й перевірка голови).</summary>
    internal static long GenerationOf(string scheduler, string jobId)
    {
        lock (IndexGate)
        {
            return ByJob.TryGetValue((scheduler, jobId), out var entry) ? entry.Generation : 0;
        }
    }

    /// <summary>Знімає запис задачі, лише якщо його покоління — <paramref name="generation"/> (не перезаписаний новим Track).</summary>
    internal static void ForgetIfGeneration(string scheduler, string jobId, long generation)
    {
        long? document = null;
        lock (IndexGate)
        {
            if (ByJob.TryGetValue((scheduler, jobId), out var entry) && entry.Generation == generation)
            {
                document = ForgetLocked(scheduler, jobId);
            }
        }

        WakeWaiters(document);
    }

    /// <summary>Запис задачі в індексі (знімок для відкату перезапуску); <c>null</c> — немає.</summary>
    internal static (long Document, long Sequence, long Generation, bool Scheduling)? EntryOf(string scheduler, string jobId)
    {
        lock (IndexGate)
        {
            return ByJob.TryGetValue((scheduler, jobId), out var entry) ? entry : null;
        }
    }

    /// <summary>
    /// ✎ Огляд b11 №3 (LOW): відкат <see cref="Track"/> перезапуску, чий <c>ScheduleJob</c> упав, — ТОЧНО до стану перед ним:
    /// запис покоління <paramref name="generation"/> знімається, а попередній (<paramref name="previous"/>; задача, що ще
    /// чекала чи виконувалась) повертається з тим самим номером, поколінням і ознакою планування. Доти відкат знімав запис
    /// цілком — і жива задача, яку не вдалося перезапустити, переставала тримати пізніші задачі документа.
    /// </summary>
    /// <param name="scheduler">Ім'я планувальника.</param>
    /// <param name="jobId">Задача.</param>
    /// <param name="generation">Покоління відкатуваного <see cref="Track"/>.</param>
    /// <param name="previous">Запис до нього (<see cref="EntryOf"/>); <c>null</c> — не було.</param>
    internal static void RollbackIfGeneration(
        string scheduler, string jobId, long generation, (long Document, long Sequence, long Generation, bool Scheduling)? previous)
    {
        lock (IndexGate)
        {
            if (!ByJob.TryGetValue((scheduler, jobId), out var entry) || entry.Generation != generation)
            {
                return;
            }

            _ = ForgetLocked(scheduler, jobId);
            if (previous is not { } before)
            {
                return;
            }

            if (!Index.TryGetValue((scheduler, before.Document), out var queue))
            {
                Index[(scheduler, before.Document)] = queue = [];
            }

            queue[before.Sequence] = jobId;
            ByJob[(scheduler, jobId)] = before;
        }
    }

    /// <summary>
    /// ✎ perf-phase2 (місце в черзі в режимі Quartz): скільки раніше поставлених задач перерахунку ТОГО САМОГО документа стоять
    /// перед задачею в індексі (чекають чи виконуються) — у будь-якому планувальнику процесу; <c>null</c> — задачі в індексі немає.
    /// </summary>
    /// <param name="jobId">Задача.</param>
    public static int? EarlierCount(string jobId)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        lock (IndexGate)
        {
            foreach (var (key, entry) in ByJob)
            {
                if (!string.Equals(key.JobId, jobId, StringComparison.Ordinal))
                {
                    continue;
                }

                return Index.TryGetValue((key.Scheduler, entry.Document), out var queue)
                    ? queue.Keys.Count(sequence => sequence < entry.Sequence)
                    : 0;
            }

            return null;
        }
    }

    /// <summary>Задача більше не чекає й не виконується (успіх, скасування, остаточний провал, зняття).</summary>
    /// <param name="scheduler">Ім'я планувальника.</param>
    /// <param name="jobId">Задача.</param>
    public static void Forget(string scheduler, string jobId)
    {
        long? document;
        lock (IndexGate)
        {
            document = ForgetLocked(scheduler, jobId);
        }

        WakeWaiters(document);
    }

    /// <summary>
    /// integ-recalc-coalesce: задача документа зійшла з черги — запарковані задачі цього документа (черга чи лок,
    /// <see cref="DocumentRecalcWaiters"/>) перевіряють голову одразу, а не за <see cref="DefaultRetryDelay"/>.
    /// Поза <c>IndexGate</c>: розбудження перепланує триґери.
    /// </summary>
    private static void WakeWaiters(long? document)
    {
        if (document is { } waiting)
        {
            DocumentRecalcWaiters.Release(waiting);
        }
    }

    private static long? ForgetLocked(string scheduler, string jobId)
    {
        {
            if (!ByJob.Remove((scheduler, jobId), out var entry))
            {
                return null;
            }

            if (Index.TryGetValue((scheduler, entry.Document), out var queue)
                && queue.TryGetValue(entry.Sequence, out var id) && string.Equals(id, jobId, StringComparison.Ordinal))
            {
                queue.Remove(entry.Sequence);
                if (queue.Count == 0)
                {
                    Index.Remove((scheduler, entry.Document));
                }
            }

            return entry.Document;
        }
    }

    /// <summary>
    /// Раніше поставлена задача перерахунку того самого документа, що ще чекає чи виконується; <c>null</c> — немає
    /// (задача може стартувати).
    /// </summary>
    /// <param name="scheduler">Планувальник задачі.</param>
    /// <param name="detail">Деталь задачі, що стартує.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// Голова індексу документа — O(log n); перевіряється ЛИШЕ вона (є триґер чи виконується). Голова, що вже не чекає (зникла,
    /// впала остаточно без триґера, зняття пройшло повз <see cref="Forget"/>), з індексу випадає, і береться наступна — мертва
    /// голова нікого не тримає.
    /// </remarks>
    public static async Task<string?> EarlierPendingAsync(IScheduler scheduler, IJobDetail detail, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(detail);

        if (!TryRead(detail.JobDataMap, out var documentId, out var sequence))
        {
            return null;
        }

        var name = scheduler.SchedulerName;

        // ✎ Огляд M4 (D-577): задачі у вікні відкладення (перший триґер ще в майбутньому) — пропущені, а не голова, що тримає.
        var debouncing = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            string? head = null;
            long generation = 0;
            var scheduling = false;
            lock (IndexGate)
            {
                if (Index.TryGetValue((name, documentId), out var queue))
                {
                    foreach (var (number, jobId) in queue)
                    {
                        if (number >= sequence)
                        {
                            break;
                        }

                        if (!string.Equals(jobId, detail.Key.Name, StringComparison.Ordinal) && !debouncing.Contains(jobId))
                        {
                            head = jobId;
                            if (ByJob.TryGetValue((name, jobId), out var entry))
                            {
                                generation = entry.Generation;
                                scheduling = entry.Scheduling;
                            }
                            break;
                        }
                    }
                }
            }

            if (head is null)
            {
                return null;
            }

            // Постановка чи перезапуск ще в процесі (триґера може не бути) — раніша задача чекає.
            if (scheduling)
            {
                return head;
            }

            var key = new JobKey(head);
            var triggers = await scheduler.GetTriggersOfJob(key, ct).ConfigureAwait(false);
            var running = (await scheduler.GetCurrentlyExecutingJobs(ct).ConfigureAwait(false)).Any(c => c.JobDetail.Key.Equals(key));

            // ✎ Огляд M4 (D-577): раніша задача, що ще чекає вікна ВІДКЛАДЕННЯ (автоперерахунок після правки, залежні — 15–20 с;
            // єдиний триґер постановки, без даних повтору, спрацює в майбутньому), не тримає пізніші: доти пізніша негайна
            // задача документа (власний перерахунок джерела, натискання системи) стояла б усе вікно. Її місце в черзі — момент
            // спрацювання, як у базі (`ORDER BY AvailableAt`). Повтор і відкладення за локом (триґер з даними) — тримають, як доти.
            if (!running && triggers.Count > 0 && triggers.All(t => IsDebounceWindow(t)))
            {
                debouncing.Add(head);
                continue;
            }

            if (triggers.Count > 0 || running)
            {
                return head;
            }

            // Лише те покоління, яке бачили: перезапуск, що повернув задачу за цей час, лишається в індексі.
            if (GenerationOf(name, head) != generation)
            {
                continue;
            }

            ForgetIfGeneration(name, head, generation);
        }
    }
    /// <summary>Триґер постановки з відкладенням (без даних повтору), що спрацює пізніше ніж за секунду.</summary>
    internal static bool IsDebounceWindow(ITrigger trigger)
        => trigger.JobDataMap is { Count: 0 }
           && trigger.GetNextFireTimeUtc() is { } next
           && next > SystemTime.UtcNow().AddSeconds(1);

    /// <summary>✎ integ-recalc-coalesce: документ задачі черги документа; <c>null</c> — задача поза чергою.</summary>
    /// <param name="detail">Деталь задачі.</param>
    internal static long? DocumentOf(IJobDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        return detail.JobDataMap is { } map && TryRead(map, out var documentId, out _) ? documentId : null;
    }

    private static bool TryRead(JobDataMap map, out long documentId, out long sequence)
    {
        documentId = 0;
        sequence = 0;

        if (map.TryGetValue(DocumentKey, out var document) && document is long d
            && map.TryGetValue(SequenceKey, out var number) && number is long s)
        {
            documentId = d;
            sequence = s;
            return true;
        }

        return false;
    }
}

/// <summary>Перевизначення паузи <see cref="QuartzDocumentFifo"/>; лише тести (у застосунку не реєструється).</summary>
/// <param name="RetryDelay">Пауза перед повтором задачі, що стоїть за ранішою.</param>
public sealed record QuartzDocumentFifoSettings(TimeSpan RetryDelay);
