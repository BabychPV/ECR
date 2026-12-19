// src/Ecr.Application/Ports/IBackgroundJobScheduler.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Планувальник фонових задач. Порт існує, щоб заміна реалізації
/// (Quartz ↔ Hangfire) коштувала день, а не рефакторинг (D-09): допустимість
/// LGPL — відкрите питання до ІБ.
/// </summary>
public interface IBackgroundJobScheduler
{
    /// <summary>
    /// Чи постановка приєднується до ПОТОЧНОЇ транзакції викликача (MI-02 (в)).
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
    /// ✎ PERF-06 (<c>D-566</c>): чи злиття постановок перерахунку на ту саму ціль ОБ'ЄДНУЄ періоди каскаду (payload
    /// <c>cascadePeriods</c>) і дописує їх у ланцюжок, що вже йде (<c>cascadeAppend</c>).
    /// </summary>
    /// <remarks>
    /// <c>true</c> — черга в базі (<c>DbJobQueue</c>): одна задача каскаду на документ-споживач і рік. <c>false</c> (типово;
    /// Quartz у пам'яті) — злиття лишає payload ПЕРШОЇ постановки, і місяці наступних правок губилися б: каскад іде
    /// поперіодними цілями, як до D-566.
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
    /// ✎ integ-calc-trigger-batch: чи <see cref="EnqueueCoalescedManyAsync{TJob}"/> ставить пакет ОДНИМ зверненням до черги.
    /// </summary>
    /// <remarks>
    /// <c>true</c> — черга в базі (<c>DbJobQueue.EnqueueBatchSql</c>: та сама постановка з тим самим злиттям для кожного рядка).
    /// <c>false</c> (типово; Quartz у пам'яті, фейки тестів) — викликачі ставлять поштучно, як доти.
    /// </remarks>
    public bool EnqueuesInBatch => false;

    /// <summary>Ставить задачу в чергу негайно.</summary>
    /// <param name="payload">Завдання.</param>
    /// <param name="ct">Токен скасування.</param>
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
    /// <typeparam name="TJob">Маркер задачі.</typeparam>
    /// <param name="targetKey">
    /// Ціль: те, над чим задача працює (документ і період, проєкт). Дві задачі
    /// з однаковою ціллю — це та сама робота, а не дві різні.
    /// </param>
    /// <param name="payload">Завдання.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор нової задачі.</returns>
    /// <remarks>
    /// ⛔ Заради цього методу існує <see cref="CancelAsync"/>, у якого доти не
    /// було жодного викликача (<c>H-23c</c>): довгу задачу — річний
    /// перерахунок — не можна було зупинити НІЯК, доки вона не завершиться
    /// сама. У чинній системі такий перерахунок іде двадцять хвилин, а з
    /// дворічною звіркою наш буде довшим; про те, що його не спинити, дізнаються
    /// один раз і в найгірший день.
    ///
    /// ⛔ Витіснення — не оптимізація. Два повні перерахунки одного документа
    /// за один період пишуть у <c>calc.CalculationResult</c> одночасно й обидва
    /// перемикають актуальність прогону: числа лишаються правдоподібними, а
    /// який із двох прогонів переміг — не скаже ніхто.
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
    /// <typeparam name="TJob">Маркер задачі.</typeparam>
    /// <param name="targetKey">
    /// Ціль — той самий сенс і той самий ключ, що в
    /// <see cref="EnqueueExclusiveAsync{TJob}"/>: обидва методи бачать задачі одне одного.
    /// </param>
    /// <param name="payload">Завдання.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="createdByUserId">Хто поставив задачу; <c>null</c> — системна (Q-156).</param>
    /// <returns>
    /// Ідентифікатор задачі, яка виконає роботу: наявної (злиття) або нової.
    /// </returns>
    /// <remarks>
    /// ⛔ Для автоматичних постановок, що йдуть сплесками (автоперерахунок після
    /// матеріалізації PI, HSE301 A4): три сутності, що пишуть в один документ,
    /// дають три постановки, і з <see cref="EnqueueExclusiveAsync{TJob}"/>
    /// кожна переривала б попередній перерахунок — на «гарячому» документі він
    /// не доходив би до кінця ніколи.
    /// <para>
    /// ⚠ Семантика «після» залежить від реалізації: черга в базі ставить
    /// <c>Queued</c> ПОЗАДУ <c>Running</c> (claim не бере її, доки ціль зайнята);
    /// Quartz у пам'яті такого бар'єра не має, тож за наявної задачі на ціль —
    /// у черзі чи виконуваної — нову зараз не ставить і повертає наявну; злиття
    /// з ВИКОНУВАНОЮ позначає її, і після завершення задача ставиться ще раз
    /// (один раз, з payload останньої постановки).
    /// </para>
    /// <para>
    /// ⚠ Виняток — задачі з масивом злиття (<see cref="IFormulaRecalculationJob"/>,
    /// <see cref="FormulaRecalculationTarget.MergedArrayPath"/>): payload не
    /// відкидається, а його масив дописується в задачу, що чекає; у Quartz задача,
    /// що вже виконується, злиття не приймає — поруч ставиться нова.
    /// </para>
    /// </remarks>
    public Task<string> EnqueueCoalescedAsync<TJob>(
        string targetKey, object? payload, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob;

    /// <summary>
    /// ✎ integ-calc-trigger-batch: <see cref="EnqueueCoalescedAsync{TJob}"/> для кожної цілі пакета, у порядку пакета.
    /// </summary>
    /// <typeparam name="TJob">Маркер задачі.</typeparam>
    /// <param name="items">Ціль і payload кожної постановки.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="createdByUserId">Автор усіх постановок; <c>null</c> — системні.</param>
    /// <returns><c>JobId</c> кожної постановки в порядку <paramref name="items"/>.</returns>
    /// <remarks>Типово — поштучно; черга в базі — одним зверненням (<see cref="EnqueuesInBatch"/>).</remarks>
    public async Task<IReadOnlyList<string>> EnqueueCoalescedManyAsync<TJob>(
        IReadOnlyList<(string TargetKey, object? Payload)> items, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob
    {
        ArgumentNullException.ThrowIfNull(items);
        var jobIds = new List<string>(items.Count);
        foreach (var (targetKey, payload) in items)
        {
            jobIds.Add(await EnqueueCoalescedAsync<TJob>(targetKey, payload, ct, createdByUserId).ConfigureAwait(false));
        }

        return jobIds;
    }

    /// <summary>
    /// ✎ PSS-07 (<c>D-561</c>): те саме, що <see cref="EnqueueCoalescedAsync{TJob}(string, object?, CancellationToken, int?)"/>,
    /// але задача стає доступною не раніше ніж через <paramref name="delay"/> — постановки на ту саму ціль за це вікно
    /// зливаються в одну (каскад: залежні від зміни документа-джерела чи довідника).
    /// </summary>
    /// <remarks>
    /// ⚠ Злиття лишає РАНІШИЙ момент доступності (черга в базі: <c>AvailableAt</c> — MIN), тож вікно не подовжується
    /// новими постановками: перша постановка каскаду чекає щонайбільше <paramref name="delay"/>. Типова реалізація
    /// (Quartz у пам'яті) затримки не має — ставить одразу.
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
    /// <typeparam name="TJob">Маркер задачі.</typeparam>
    /// <param name="targetKey">Ціль — той самий ключ, що в <see cref="EnqueueCoalescedAsync{TJob}"/>.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Для постановок, що знають: задача ІНШОЇ цілі робить ту саму роботу з надлишком (B80 N5: «залежні з затвердженими»
    /// покриває «залежні без них» для того самого документа й періоду). Черга, що не підтримує пошуку (Quartz у
    /// пам'яті), повертає <c>null</c> — постановка йде як завжди.
    /// <para>
    /// ⛔ Пошук іде БЕЗ локу (на відміну від злиття постановки, що тримає UPDLOCK/HOLDLOCK на рядку, який чекає, і так не
    /// пускає його claim до коміту викликача). У НЕЗАКОМІЧЕНІЙ транзакції викликача знайдена задача могла б стартувати й
    /// прочитати входи ДО коміту його зміни — і зміна лишилася б без перерахунку. Тому реалізація в базі у відкритій
    /// транзакції (EF чи ambient) повертає <c>null</c>: покриття немає, постановка йде як завжди.
    /// </para>
    /// </remarks>
    public Task<string?> FindQueuedAsync<TJob>(string targetKey, CancellationToken ct) where TJob : IBackgroundJob
        => Task.FromResult<string?>(null);

    /// <summary>
    /// ✎ integ-pi-sync-b71 (AC-3): ідентифікатор задачі на ціль, що ЧЕКАЄ або ВИКОНУЄТЬСЯ; <c>null</c> — такої немає. Для ручних
    /// дій, де друга постановка тієї самої роботи — дубль (повторне «Синхронізувати» посеред синку).
    /// </summary>
    /// <typeparam name="TJob">Маркер задачі.</typeparam>
    /// <param name="targetKey">Ціль — той самий ключ, що в <see cref="EnqueueCoalescedAsync{TJob}"/>.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<string?> FindActiveAsync<TJob>(string targetKey, CancellationToken ct) where TJob : IBackgroundJob
        => FindQueuedAsync<TJob>(targetKey, ct);

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): те саме, що <see cref="FindQueuedAsync{TJob}"/>, для кількох цілей одним зверненням (постановка
    /// каскаду споживача за 12 періодів): ціль → <c>JobId</c> задачі, що чекає; цілі без такої задачі в результаті немає.
    /// </summary>
    /// <typeparam name="TJob">Маркер задачі.</typeparam>
    /// <param name="targetKeys">Цілі (без префікса типу).</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Ціль → <c>JobId</c>.</returns>
    /// <remarks>Типова реалізація — по одній ціллю (<see cref="FindQueuedAsync{TJob}"/>).</remarks>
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
    /// Скасовує задачу, що ЧЕКАЄ на ціль, не чіпаючи виконуваної.
    /// </summary>
    /// <typeparam name="TJob">Маркер задачі.</typeparam>
    /// <param name="targetKey">Ціль.</param>
    /// <param name="coveredByJobId">Задача, що покриває скасовану (у повідомлення скасованої; <c>null</c> — невідомо).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>true</c> — скасовано; <c>false</c> — чекаючої не було (чи черга не підтримує).</returns>
    public Task<bool> CancelQueuedAsync<TJob>(string targetKey, string? coveredByJobId, CancellationToken ct)
        where TJob : IBackgroundJob
        => Task.FromResult(false);

    /// <summary>Планує задачу за cron-виразом.</summary>
    /// <remarks>
    /// Ключ періодичної задачі — тип плюс payload; cron у нього НЕ входить, тож
    /// повторний виклик із новим cron на тому самому payload ЗАМІНЮЄ розклад, а
    /// не плодить двійника. Невалідний cron (<see cref="IsValidCron"/>) —
    /// <see cref="ArgumentException"/> ще до звернення до планувальника.
    /// </remarks>
    public Task ScheduleAsync<TJob>(string cronExpression, object? payload, CancellationToken ct) where TJob : IBackgroundJob;

    /// <summary>
    /// Знімає періодичну задачу, поставлену <see cref="ScheduleAsync{TJob}"/>
    /// з тим самим типом і payload.
    /// </summary>
    /// <returns><c>false</c> — такої задачі в планувальнику не було.</returns>
    /// <remarks>
    /// ⛔ <see cref="CancelAsync"/> тут не годиться: він приймає <c>jobId</c>,
    /// якого в розкладу зовні немає. Без цього методу вимкнений в інтерфейсі
    /// розклад збирав би далі аж до перезапуску застосунку (ФВ-14.3).
    /// </remarks>
    public Task<bool> UnscheduleAsync<TJob>(object? payload, CancellationToken ct) where TJob : IBackgroundJob;

    /// <summary>Перевіряє cron-вираз, не ставлячи нічого.</summary>
    /// <param name="expression">Вираз.</param>
    /// <param name="error">Чому вираз не приймається; <c>null</c>, коли він валідний.</param>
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
    /// <param name="expression">Cron-вираз Quartz.</param>
    /// <remarks>
    /// ⚠ Член без типової реалізації навмисно: нова реалізація планувальника мусить відповісти сама, а не мовчки
    /// «мінімуму немає» — на цьому стоїть нижня межа частоти розкладів, що ставлять роботу з зовнішніх джерел.
    /// </remarks>
    public TimeSpan? ShortestCronInterval(string expression);

    /// <summary>Скасовує задачу.</summary>
    public Task CancelAsync(string jobId, CancellationToken ct);

    /// <summary>
    /// Вручну перезапускає провалену задачу (директива №11, T10 #40).
    /// </summary>
    /// <param name="jobId">Ідентифікатор задачі, яку ставили раніше.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>
    /// <c>false</c> — деталей задачі більше немає в планувальнику (наприклад,
    /// після перезапуску процесу: чергу тримає сховище В ПАМ'ЯТІ, D-66).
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
    /// ⛔ Окремий метод, а не поле в <see cref="JobStatus"/> (Q-156):
    /// <c>JobStatus</c> — тіло HTTP-відповіді <c>GET /jobs/{jobId}</c>, і
    /// ідентифікатор автора там нікому не потрібен — лише
    /// <see cref="GetStatusAsync"/>-виклику ВСЕРЕДИНІ <c>GetJobStatusHandler</c>,
    /// щоб порівняти з поточним користувачем ДО того, як тіло взагалі
    /// збирається.
    /// </remarks>
    public Task<int?> GetCreatedByUserIdAsync(string jobId, CancellationToken ct);

    /// <summary>
    /// ✎ Аудит BL-4: payload задачі (JSON) — те, що виконається після ручного перезапуску; <c>null</c> — невідомо
    /// (задачі немає, деталь не пережила перезапуск сервера, планувальник не вміє).
    /// </summary>
    /// <param name="jobId">Задача.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⛔ Перезапуск повторює дію з payload від імені й з причиною ПЕРШОГО автора: право на небезпечну частину дії
    /// (перерахунок затверджених, <c>IncludeApproved</c>) перевіряється в того, хто повторює, за цим payload. Типова
    /// реалізація — «невідомо», і перезапуск тоді вирішує закрито.
    /// </remarks>
    public Task<string?> GetPayloadJsonAsync(string jobId, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>
    /// Останні задачі, найновіші перші — для черги в інтерфейсі.
    /// </summary>
    /// <param name="filter">Звуження переліку; порожній — усі задачі.</param>
    /// <param name="limit">Скільки повернути.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⛔ До цього методу задачу можна було переглянути, лише знаючи її GUID
    /// (<c>GET /jobs/{jobId}</c>): збій перерахунку був видимий десь, але не
    /// БУВ ЗНАЙДЕНИЙ, доки хтось не назве точний ідентифікатор
    /// (директива №09 §6.5, `S-25`; `ФВ-12.4`).
    /// </remarks>
    public Task<IReadOnlyList<JobSummary>> ListRecentAsync(
        JobListFilter filter, int limit, CancellationToken ct);
}

/// <summary>
/// Звуження переліку задач (BE-08).
/// </summary>
/// <param name="State">
/// Стан задачі (<c>Queued</c>, <c>Running</c>, <c>Succeeded</c>, <c>Failed</c>,
/// <c>Cancelled</c>); <c>null</c> — будь-який.
/// </param>
/// <param name="JobCode">Код (тип) задачі; <c>null</c> — будь-який.</param>
/// <param name="CreatedByUserId">
/// Автор задачі; <c>null</c> — задачі всіх авторів.
/// <para>
/// ⛔ Значення береться ВИКЛЮЧНО з <c>ICurrentUser</c> в обробнику
/// (<c>ListJobsHandler</c>) і НІКОЛИ з запиту. Це межа доступу, а не
/// зручність: перелік «моїх» задач не вимагає <c>System.ViewHealth</c>, тож
/// параметр, яким можна назвати ЧУЖИЙ ідентифікатор, був би не фільтром, а
/// витоком — будь-хто читав би чужу чергу, назвавши чуже число.
/// </para>
/// </param>
/// <param name="HideRoutine">
/// <c>true</c> — без УСПІШНИХ каскадних перерахунків формул (<c>IFormulaRecalculationJob</c>).
/// <para>
/// ⛔ F4-01 (audit-9): кожне автозбереження, що прийшло після старту попереднього прогону, дає новий
/// рядок перерахунку формул. Перелік обрізається стелею ДО будь-якого клієнтського фільтра, тож
/// після ~50 збережень готовий експорт чи імпорт випадав зі шухляди «Мої задачі», хоча
/// <c>ExportButton</c> обіцяє, що посилання там лишається. Тому рутина відсікається в запиті, ДО
/// <c>TOP</c>. Провалений чи незавершений перерахунок лишається: там є що сказати.
/// </para>
/// </param>
/// <param name="ProjectId">
/// ✎ UAT recalc-progress (08.11): лише задачі проєкту — документні задачі його документів і перерахунки
/// всього проєкту (ціль <c>project{id}-…</c>); <c>null</c> — будь-який проєкт.
/// </param>
/// <param name="ParentJobId">Лише дочірні задачі розкладу цієї батьківської (<c>FanOutParentJobId</c>).</param>
/// <param name="HideChildren">
/// <c>true</c> — без дочірніх задач розкладу: «Мої задачі» показують перерахунок проєкту ОДНИМ записом
/// з лічильниками, а не 92 рядками документів.
/// </param>
/// <param name="Kind">Вид задачі (<see cref="JobListKinds"/>); <c>null</c> — будь-який.</param>
public sealed record JobListFilter(
    string? State = null,
    string? JobCode = null,
    int? CreatedByUserId = null,
    bool HideRoutine = false,
    int? ProjectId = null,
    string? ParentJobId = null,
    bool HideChildren = false,
    string? Kind = null)
{
    /// <summary>Порожнє звуження: усі задачі всіх авторів.</summary>
    public static readonly JobListFilter None = new();
}

/// <summary>Звуження переліку задач із запиту (UAT recalc-progress, 08.11) — без автора, його бере обробник.</summary>
/// <param name="ProjectId">Проєкт; <c>null</c> — будь-який.</param>
/// <param name="ParentJobId">Батько розкладу; <c>null</c> — будь-який.</param>
/// <param name="HideChildren">Без дочірніх задач розкладу.</param>
/// <param name="Kind">Вид із <see cref="JobListKinds.All"/>; <c>null</c> — будь-який.</param>
public sealed record JobListScope(
    int? ProjectId = null, string? ParentJobId = null, bool HideChildren = false, string? Kind = null)
{
    /// <summary>Без звуження.</summary>
    public static readonly JobListScope None = new();
}

/// <summary>Види задач для фільтра <c>GET /jobs?kind=</c> (UAT recalc-progress, 08.11).</summary>
public static class JobListKinds
{
    /// <summary>Перерахунок УСЬОГО проєкту — батько розкладу (без документа).</summary>
    public const string ProjectRecalculation = "projectRecalculation";

    /// <summary>Перерахунок одного документа (зокрема дочірні задачі розкладу).</summary>
    public const string DocumentRecalculation = "documentRecalculation";

    /// <summary>Усі відомі види.</summary>
    public static readonly string[] All = [ProjectRecalculation, DocumentRecalculation];

    /// <summary>Повний код маркера перерахунку (<c>JobProgress.JobCode</c>).</summary>
    public static readonly string RecalculationJobCode = typeof(IRecalculationJob).FullName!;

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
    public static int? ProjectIdOfTarget(string? key)
    {
        const string head = nameof(IRecalculationJob) + "~project";

        if (key is null || !key.StartsWith(head, StringComparison.Ordinal))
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
    Ecr.Domain.ValueObjects.LocalizedText? DocumentNameL10n = null);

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
/// <summary>Фонова задача.</summary>
public interface IBackgroundJob
{
    /// <summary>Виконує задачу. Має бути ідемпотентною і відновлюваною.</summary>
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct);
}

/// <summary>Канал прогресу для довгих операцій (усе довше ~5 с — у фон).</summary>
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
    DateTime? EstimatedStartAt = null);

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
    /// <summary>Розкладено, дочірні ще не завершились.</summary>
    public const string StateFannedOut = "FannedOut";

    /// <summary>Усі дочірні виконано.</summary>
    public const string StateSucceeded = "Succeeded";

    /// <summary>Усі дочірні завершились, але частина з помилками.</summary>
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
/// Маркер задачі перерахунку.
/// </summary>
/// <remarks>
/// ⚠ Потрібен тому, що <see cref="IBackgroundJobScheduler.EnqueueAsync{TJob}"/>
/// обмежений <c>where TJob : IBackgroundJob</c>, а конкретні задачі живуть в
/// <c>Ecr.Infrastructure</c>, якого <c>Ecr.Application</c> не бачить і бачити
/// не має. Маркер дає use-case назвати задачу, не знаючи її реалізації.
/// </remarks>
public interface IRecalculationJob : IBackgroundJob;

/// <summary>
/// Маркер задачі каскадного перерахунку ФОРМУЛ ШАБЛОНУ.
/// </summary>
/// <remarks>
/// ⛔ Окремий маркер, а не той самий, що для методологій. Результати формул
/// шаблону лежать у <c>doc.CellValue</c> з <c>IsCalculated = 1</c>, результати
/// методологій — у <c>calc.CalculationResult</c> (<c>D-69</c>). До появи цього
/// маркера правка комірки ставила в чергу задачу МЕТОДОЛОГІЙ із тілом, якого
/// та не розуміє: розбір давав нулі, і задача не робила нічого (<c>A7-63</c>).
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

/// <summary>Ціль злиття інкрементних задач формул (O1, I2 ФВ-9.8).</summary>
public static class FormulaRecalculationTarget
{
    /// <summary>Масив payload, який злиття об'єднує, а не відкидає.</summary>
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
    /// ✎ L2 (recalc-latency): ціль тепер «документ × автор» (<c>doc{id}-formula[-u{user}]</c>) — ОДНА задача
    /// формул на документ, що обходить усі зачеплені періоди під одним локом. <paramref name="periodKey"/>
    /// лишено в сигнатурі, щоб не чіпати всіх постановників, але в ключ він більше не входить: період несе
    /// кожна комірка масиву <c>cells</c> (<c>RecalculationSeed.PeriodKey</c>), а тіло задачі — лише запасний
    /// період для комірок без позначки.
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
/// Той самий прийом, що й <see cref="IRecalculationJob"/>: use-case називає
/// задачу, не знаючи, що її реалізація живе в <c>Ecr.Infrastructure</c> і
/// спирається на адаптер Excel.
/// </remarks>
public interface IExcelExportJob : IBackgroundJob;

/// <summary>
/// Маркер задачі застосування ВЕЛИКОГО імпорту з <c>.xlsx</c> (директива №11,
/// T10 #45).
/// </summary>
/// <remarks>
/// ⚠ Окремий від <see cref="IExcelExportJob"/>, хоч обидва — Excel: застосування
/// імпорту читає РАНІШЕ побудований diff (<c>previewToken</c>) і пише через
/// звичайний шлях <c>PatchCellsHandler</c>, тоді як експорт лише читає й
/// будує книгу. Спільний маркер змусив би задачу розбирати payload двох
/// різних форм.
/// </remarks>
public interface IExcelImportJob : IBackgroundJob;

/// <summary>
/// Маркер задачі переносу проєкту на нову версію шаблону у фоні (ФВ-7.5, D-2 RC15B).
/// </summary>
/// <remarks>
/// ⚠ Той самий прийом, що й <see cref="IExcelImportJob"/>: use-case називає задачу,
/// не знаючи, що її реалізація живе в <c>Ecr.Infrastructure</c>. Перенос великого
/// проєкту (мільйони значень) іде десятки хвилин — синхронний HTTP-запит такої
/// тривалості обривається проксі й браузером, а виконання лишається неочевидним.
/// </remarks>
public interface IMigrateDocumentVersionJob : IBackgroundJob;

/// <summary>
/// Маркер задачі перенесення зібраних точок у комірки (<c>D-118</c>).
/// </summary>
/// <remarks>
/// ⚠ Потрібен із тієї самої причини, що й решта маркерів: планувальник
/// приймає ТИП, а прикладний шар не бачить реалізацій з інфраструктури.
/// </remarks>
public interface IMaterializeCollectedDataJob : IBackgroundJob;

/// <summary>Маркер задачі збору із зовнішнього джерела.</summary>
public interface ICollectionJob : IBackgroundJob;

/// <summary>
/// Маркер нічної перевірки узгодженості — щоб її можна було запустити НА
/// ВИМОГУ (<c>BE-30</c>, «Run check now»).
/// </summary>
/// <remarks>
/// ⚠ Потрібен із тієї самої причини, що й решта маркерів: реалізація живе в
/// <c>Ecr.Infrastructure</c>, якого прикладний шар не бачить.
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
/// Маркер пошуку осиротілих рядків — щоб його можна було поставити РАЗОВО
/// після ручного відкриття періоду (<c>ReopenPeriodHandler</c>).
/// </summary>
/// <remarks>
/// ⚠ Реалізація (<c>OrphanScanJob</c>) живе в <c>Ecr.Infrastructure</c>, якого
/// прикладний шар не бачить. Нічний розклад і системний Reopen у
/// <c>PeriodStateJob</c> ставлять ТУ САМУ задачу за конкретним типом.
/// </remarks>
public interface IOrphanScanJob : IBackgroundJob;
