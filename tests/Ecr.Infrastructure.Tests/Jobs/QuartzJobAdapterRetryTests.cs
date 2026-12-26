// tests/Ecr.Infrastructure.Tests/Jobs/QuartzJobAdapterRetryTests.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Директива №11, T10 #40: задача без <c>RetryPolicy</c> провалювалась
/// НАЗАВЖДИ на першій-ліпшій транзієнтній помилці (обрив з'єднання з SQL
/// Server, дедлок) — ретрая не було жодного, і оператор мусив ставити нову
/// задачу вручну щоразу.
/// </summary>
/// <remarks>
/// ⛔ D-134: задача, що ЗАВЖДИ провалюється, мусить зупинитися рівно на
/// <see cref="QuartzJobAdapter.MaxRetryAttempts"/> — не менше (передчасна
/// відмова ховала б транзієнтну помилку від легального відновлення) і не
/// більше (лічильник, який не зупиняється, — це чергу, що спамить сама себе
/// вічно на систематично зламаній задачі).
/// <para>
/// ⚠ Реальний Quartz-таймер тут не потрібен і шкідливий: базова затримка
/// ретрая — секунди, і чекати на неї в модульному тесті означало б або
/// уповільнити прогін, або зробити тест крихким до годинника машини. Замість
/// цього <see cref="QuartzJobAdapter.Execute"/> викликається НАПРЯМУ кілька
/// разів поспіль із <c>IJobExecutionContext</c>, що симулює те, що Quartz сам
/// передав би на кожен наступний триґер: лічильник спроби в даних триґера.
/// </para>
/// </remarks>
public sealed class QuartzJobAdapterRetryTests
{
    private const string JobId = "retry-job-1";

    /// <summary>The clock of the program; the waits of the repeats go by the clock of the machine.</summary>
    private static readonly DateTime Now = new(2026, 9, 9, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Задача, що провалюється завжди — саме сценарій D-134.</summary>
    private sealed class AlwaysFailingJob : IBackgroundJob
    {
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
            => throw new InvalidOperationException("Симуляція транзієнтної помилки.");
    }

    /// <summary>
    /// Задача, що порушує доменний інваріант: повтор через 30 с прочитає той
    /// самий стан і дістане той самий вердикт.
    /// </summary>
    private sealed class DomainFailingJob : IBackgroundJob
    {
        internal const string Reason = "Версія шаблону вже опублікована: змінити її структуру не можна.";

        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
            => throw new Ecr.Domain.Abstractions.DomainException(
                Ecr.Domain.Errors.ErrorCodes.TemplateFrozen, Reason);
    }

    /// <summary>Прикладна відмова з кодом (ретраїться, як будь-який <c>BusinessRuleException</c>).</summary>
    private sealed class SourceDownJob : IBackgroundJob
    {
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
            => throw new Ecr.Application.Errors.BusinessRuleException(
                Ecr.Domain.Errors.ErrorCodes.SourceUnavailable, "Джерело недоступне.");
    }

    /// <summary>PI віддав відповідь понад межу збирача (Н-Л4): код той самий, що й «джерело лежить».</summary>
    private sealed class TooLargeJob : IBackgroundJob
    {
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
            => throw new Ecr.Application.Errors.SourceResponseTooLargeException(
                Ecr.Domain.Errors.ErrorCodes.SourceUnavailable,
                "PI Web API віддав відповідь понад межу.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-INT-0503.piWebApiResponseTooLarge" });
    }

    /// <summary>Вердикт налаштування з кодом <c>ECR-INT-0422</c>: від повтору не зміниться.</summary>
    private sealed class QueryNotConfiguredJob : IBackgroundJob
    {
        public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
            => throw new Ecr.Application.Errors.BusinessRuleException(
                "ECR-INT-0422", "Запит типу ElementList для PI SQL Client не налаштовано.");
    }

    private static (QuartzJobAdapter Adapter, IJobProgressStore Progress) Adapter()
        => Adapter<AlwaysFailingJob>();

    private static (QuartzJobAdapter Adapter, IJobProgressStore Progress) Adapter<TJob>()
        where TJob : class, IBackgroundJob
    {
        var progress = Substitute.For<IJobProgressStore>();

        var services = new ServiceCollection();
        services.AddSingleton(progress);
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new TestClock(Now));
        services.AddScoped<TJob>();
        var provider = services.BuildServiceProvider();

        return (new QuartzJobAdapter(provider, NullLogger<QuartzJobAdapter>.Instance), progress);
    }

    /// <summary>Будує контекст виконання так, наче Quartz щойно відпустив N-ту спробу.</summary>
    private static (IJobExecutionContext Context, IScheduler Scheduler) ContextAt(int attempt)
        => ContextAt(attempt, typeof(AlwaysFailingJob));

    private static (IJobExecutionContext Context, IScheduler Scheduler) ContextAt(int attempt, Type jobType)
    {
        var jobData = new JobDataMap
        {
            { QuartzJobScheduler.JobCodeKey, jobType.FullName! },
            { QuartzJobScheduler.PayloadKey, "null" },
        };

        var jobDetail = Substitute.For<IJobDetail>();
        jobDetail.Key.Returns(new JobKey(JobId));
        jobDetail.JobDataMap.Returns(jobData);

        var triggerData = new JobDataMap();
        if (attempt > 0)
        {
            triggerData[QuartzJobScheduler.RetryAttemptKey] = attempt.ToString(CultureInfo.InvariantCulture);
        }

        var trigger = Substitute.For<ITrigger>();
        trigger.JobDataMap.Returns(triggerData);

        var scheduler = Substitute.For<IScheduler>();

        var context = Substitute.For<IJobExecutionContext>();
        context.JobDetail.Returns(jobDetail);
        context.Trigger.Returns(trigger);
        context.Scheduler.Returns(scheduler);
        context.CancellationToken.Returns(CancellationToken.None);

        return (context, scheduler);
    }

    /// <summary>H13: the queue in memory hands the whole reason over as the queue in the database does.</summary>
    /// <remarks>Mutation: <c>JobRetryPolicy.FailureDetails(ex)</c> in <c>QuartzJobAdapter</c> replaced by <c>null</c>.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "H13")]
    public async Task A_long_refusal_is_finished_with_the_whole_reason()
    {
        var (adapter, progress) = Adapter<WorkerLongRefusalJob>();
        var (context, _) = ContextAt(0, typeof(WorkerLongRefusalJob));

        await Assert.ThrowsAsync<JobExecutionException>(() => adapter.Execute(context));

        var finish = Assert.Single(progress.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(IJobProgressStore.FinishAsync));
        Assert.Contains("SHEET20: ", Assert.IsType<string>(finish.GetArguments()[^1]), StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "T10-40")]
    public async Task Провал_у_межах_ліміту_планує_ретрай_і_не_позначає_Failed()
    {
        var (adapter, progress) = Adapter();

        for (var attempt = 0; attempt < QuartzJobAdapter.MaxRetryAttempts; attempt++)
        {
            var (context, scheduler) = ContextAt(attempt);

            // ⚠ Ретрай не кидає JobExecutionException: Quartz не повинен
            // трактувати це як звичайний провал прогону (той дав би повторний
            // виклик листенерів провалу, яких тут не існує) — контроль
            // повністю на нашій стороні (новий триґер, запланований явно).
            await adapter.Execute(context);

            // ⛔ Саме тут ловиться регресія «лічильник не зупиняється»: якби
            // перевірку `attempt < MaxRetryAttempts` прибрали чи послабили,
            // цей виклик усе одно пройшов би без винятку на КОЖНІЙ ітерації —
            // відрізнити безмежний ретрай від межованого можна лише
            // перевіркою нижче, на КРОЦІ, де ліміт мав спрацювати.
            await scheduler.Received(1).ScheduleJob(
                Arg.Is<ITrigger>(t => t.JobDataMap.GetString(QuartzJobScheduler.RetryAttemptKey)
                                       == (attempt + 1).ToString(CultureInfo.InvariantCulture)),
                Arg.Any<CancellationToken>());

            await scheduler.DidNotReceive().DeleteJob(Arg.Any<JobKey>(), Arg.Any<CancellationToken>());
        }

        await progress.DidNotReceive().FinishAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>(),
            Arg.Any<string?>());
    }

    /// <summary>
    /// Q-326: повідомлення про ретрай — структурований конверт (ключ
    /// каталогу + параметри), не готовий український рядок «Спроба N/M за
    /// … с після помилки: …» — той самий системний дефект, що й у решти
    /// 13 файлів фонових задач (lane6 медіум-аудиту, `Q-325`).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "T10-40")]
    public async Task Повідомлення_про_ретрай_це_структурований_ключ_а_не_готовий_текст()
    {
        var (adapter, progress) = Adapter();
        var (context, _) = ContextAt(0);

        await adapter.Execute(context);

        await progress.Received(1).ReportAsync(
            JobId,
            0,
            Arg.Is<string?>(m => IsRetryScheduledEnvelope(m)),
            Arg.Any<DateTime>(),
            Arg.Any<CancellationToken>());
    }

    /// <summary>Правда лише для повідомлення першого ретраю з очікуваними параметрами.</summary>
    private static bool IsRetryScheduledEnvelope(string? message)
        => JobProgressMessageCodec.TryDecode(message, out var envelope)
           && envelope.Key == "jobs.retryScheduled"
           && envelope.Params!["attempt"] == "1"
           && envelope.Params["max"] == QuartzJobAdapter.MaxRetryAttempts.ToString(CultureInfo.InvariantCulture)
           // SEC (TIER2): текст довільного винятку («Симуляція транзієнтної помилки») в `/jobs` не йде.
           && envelope.Params["error"].Contains("ECR-SYS-0500", StringComparison.Ordinal)
           && !envelope.Params["error"].Contains("транзієнтної", StringComparison.Ordinal);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "T10-40")]
    public async Task Провал_після_вичерпання_ліміту_зупиняється_і_лишає_задачу_для_перезапуску()
    {
        var (adapter, progress) = Adapter();

        // Рівно на межі: усі дозволені ретраї вже відбулись (attempt дорівнює
        // ліміту), і це остання, ЧЕТВЕРТА спроба виконати задачу.
        var (context, scheduler) = ContextAt(QuartzJobAdapter.MaxRetryAttempts);

        var thrown = await Assert.ThrowsAsync<JobExecutionException>(() => adapter.Execute(context));

        Assert.IsType<InvalidOperationException>(thrown.InnerException);

        await progress.Received(1).FinishAsync(
            JobId, "Failed", Arg.Is<string?>(m => m != null && m.Contains("ECR-SYS-0500") && !m.Contains("транзієнтної")),
            Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), "ECR-SYS-0500"); // SEC + BE-08: непередбачена — системний код

        // ⛔ Жодного нового триґера — саме це і є «зупинка на межі», а не
        // «спроба нескінченно».
        await scheduler.DidNotReceive().ScheduleJob(Arg.Any<ITrigger>(), Arg.Any<CancellationToken>());

        // ⚠ Деталь задачі НЕ видаляється: дурабельна саме на цей випадок, щоб
        // IBackgroundJobScheduler.RestartAsync мав що перезапускати.
        await scheduler.DidNotReceive().DeleteJob(Arg.Any<JobKey>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ⛔ Збій САМОГО запису прогресу не сміє підмінити собою результат
    /// задачі.
    /// </summary>
    /// <remarks>
    /// Так і виглядав дефект, знайдений наскрізною перевіркою
    /// (<c>tools/smoke.ps1</c>, крок 23): запис падав із <c>Msg 2628</c> прямо
    /// з блоку <c>catch</c>, тож назовні летіла помилка ЗАПИСУ, стан ніколи не
    /// ставав <c>Failed</c>, а справжня причина провалу губилася — при тому,
    /// що триґер ретраю вже був поставлений рядком вище.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "T10-40")]
    public async Task Збій_запису_прогресу_не_ховає_справжньої_причини_провалу()
    {
        var (adapter, progress) = Adapter();

        progress.ReportAsync(default!, default, default, default, default)
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("Msg 2628 (симуляція)")));
        progress.FinishAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("Msg 2628 (симуляція)")));

        // Ретрай: запис падає, але планування ретраю це не скасовує.
        var (retrying, scheduler) = ContextAt(0);
        await adapter.Execute(retrying);
        await scheduler.Received(1).ScheduleJob(Arg.Any<ITrigger>(), Arg.Any<CancellationToken>());

        // Межа: назовні мусить піти провал ЗАДАЧІ, а не помилка запису про нього.
        var (last, _) = ContextAt(QuartzJobAdapter.MaxRetryAttempts);
        var thrown = await Assert.ThrowsAsync<JobExecutionException>(() => adapter.Execute(last));

        Assert.Contains(
            "транзієнтної", thrown.InnerException!.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Доменна відмова («версія шаблону заморожена», <c>ECR-TMPL-0409</c>) не є
    /// транзієнтною: повтор прочитає той самий стан і дістане той самий
    /// вердикт.
    /// </summary>
    /// <remarks>
    /// ⛔ Дефект знайдено наскрізною перевіркою: <c>catch (Exception)</c>
    /// ретраїв УСЕ однаково, тож користувач 210 с (30+60+120) бачив
    /// «виконується», а причина доїжджала аж наприкінці — при тому, що за
    /// 30 с вона й не могла змінитися.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "T10-40")]
    public async Task Доменна_відмова_провалює_задачу_з_першої_спроби_без_ретраю()
    {
        var (adapter, progress) = Adapter<DomainFailingJob>();

        // Спроба НУЛЬОВА: ретраїв іще не було, ліміт цілий — єдине, що може
        // спинити повтор, це тип винятку.
        var (context, scheduler) = ContextAt(0, typeof(DomainFailingJob));

        var thrown = await Assert.ThrowsAsync<JobExecutionException>(() => adapter.Execute(context));

        Assert.IsType<Ecr.Domain.Abstractions.DomainException>(thrown.InnerException);

        // ⛔ Жодного нового триґера — саме тут видно, що повтору не буде.
        await scheduler.DidNotReceive().ScheduleJob(Arg.Any<ITrigger>(), Arg.Any<CancellationToken>());

        // …і жодного повідомлення «спроба 1 із 3»: воно збрехало б клієнтові
        // про повтор, якого не станеться.
        await progress.DidNotReceive().ReportAsync(
            Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string?>(),
            Arg.Any<DateTime>(), Arg.Any<CancellationToken>());

        // Причина мусить бути в стані задачі впізнаваною, а не «сталася помилка».
        await progress.Received(1).FinishAsync(
            JobId,
            "Failed",
            Arg.Is<string?>(m => m != null && m.Contains(DomainFailingJob.Reason, StringComparison.Ordinal)),
            Arg.Any<DateTime>(),
            Arg.Any<CancellationToken>(),
            "ECR-TMPL-0409"); // BE-08: код доменного винятку, не системний

        // ⚠ Деталь задачі лишається: ручний перезапуск має що перезапускати.
        await scheduler.DidNotReceive().DeleteJob(Arg.Any<JobKey>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Directive", "BE-08")]
    public async Task Остаточний_провал_прикладною_відмовою_пише_її_код_а_не_системний()
    {
        var (adapter, progress) = Adapter<SourceDownJob>();
        var (context, _) = ContextAt(QuartzJobAdapter.MaxRetryAttempts, typeof(SourceDownJob));

        await Assert.ThrowsAsync<JobExecutionException>(() => adapter.Execute(context));

        await progress.Received(1).FinishAsync(
            JobId, "Failed", Arg.Any<string?>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), "ECR-INT-0503");
    }

    /// <summary>
    /// ⛔ Н-Л4: завелика відповідь PI (код <c>ECR-INT-0503</c>, як у «джерело
    /// лежить») і вердикт налаштування (<c>ECR-INT-0422</c>) провалюють задачу з
    /// ПЕРШОЇ спроби. Раніше обидва ретраїлись тричі (30 + 60 + 120 с), і
    /// користувач ~3.5 хв бачив «виконується» замість причини.
    /// </summary>
    /// <remarks>
    /// Мутації: прибрати арм <c>SourceResponseTooLargeException</c> з
    /// <c>JobRetryPolicy.IsWorthRetrying</c> — червоний випадок <c>TooLargeJob</c>;
    /// повернути «будь-який <c>BusinessRuleException</c> ретраїться» — червоні обидва.
    /// </remarks>
    [Theory]
    [InlineData(typeof(TooLargeJob), "ECR-INT-0503")]
    [InlineData(typeof(QueryNotConfiguredJob), "ECR-INT-0422")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "Н-Л4")]
    public async Task Нетранзієнтна_прикладна_відмова_провалює_задачу_з_першої_спроби(Type jobType, string code)
    {
        var (adapter, progress) = jobType == typeof(TooLargeJob)
            ? Adapter<TooLargeJob>()
            : Adapter<QueryNotConfiguredJob>();
        var (context, scheduler) = ContextAt(0, jobType);

        await Assert.ThrowsAsync<JobExecutionException>(() => adapter.Execute(context));

        await scheduler.DidNotReceive().ScheduleJob(Arg.Any<ITrigger>(), Arg.Any<CancellationToken>());
        await progress.Received(1).FinishAsync(
            JobId, "Failed", Arg.Any<string?>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>(), code);
    }

    /// <summary>«Джерело лежить» (<c>ECR-INT-0503</c>) на першій спробі — як і раніше, ретрай.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "Н-Л4")]
    public async Task Недоступне_джерело_на_першій_спробі_ретраїться()
    {
        var (adapter, progress) = Adapter<SourceDownJob>();
        var (context, scheduler) = ContextAt(0, typeof(SourceDownJob));

        await adapter.Execute(context);

        await scheduler.Received(1).ScheduleJob(Arg.Any<ITrigger>(), Arg.Any<CancellationToken>());
        await progress.DidNotReceive().FinishAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>(),
            Arg.Any<string?>());
    }

    /// <summary>
    /// Транзієнтний збій ретраїться так само, як до розрізнення типів: та сама
    /// стеля (<c>3</c>) і ті самі затримки (<c>30/60/120</c> с).
    /// </summary>
    /// <remarks>
    /// ⚠ Числа тут ЛІТЕРАЛАМИ, не через <see cref="QuartzJobAdapter.RetryBaseDelay"/>:
    /// твердження проти константи з того самого модуля поїхало б разом із нею
    /// і лишилося б зеленим на будь-якій зміні відступу.
    /// </remarks>
    [Theory]
    [InlineData(0, 30)]
    [InlineData(1, 60)]
    [InlineData(2, 120)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "T10-40")]
    public async Task Транзієнтний_збій_ретраїться_із_тією_самою_стелею_і_затримками(
        int attempt, int expectedDelaySeconds)
    {
        Assert.Equal(3, QuartzJobAdapter.MaxRetryAttempts);

        var (adapter, _) = Adapter();
        var (context, scheduler) = ContextAt(attempt);

        var earliest = SystemTime.UtcNow().AddSeconds(expectedDelaySeconds - 1);
        await adapter.Execute(context);
        var latest = SystemTime.UtcNow().AddSeconds(expectedDelaySeconds);

        await scheduler.Received(1).ScheduleJob(
            Arg.Is<ITrigger>(t =>
                t.JobDataMap.GetString(QuartzJobScheduler.RetryAttemptKey)
                    == (attempt + 1).ToString(CultureInfo.InvariantCulture)
                && t.StartTimeUtc >= earliest && t.StartTimeUtc <= latest),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Finding", "T10-40")]
    public async Task Успіх_прибирає_дурабельну_деталь_задачі()
    {
        var progress = Substitute.For<IJobProgressStore>();
        var succeeding = Substitute.For<IBackgroundJob>();
        succeeding.ExecuteAsync(default, default!, default).ReturnsForAnyArgs(Task.CompletedTask);

        var services = new ServiceCollection();
        services.AddSingleton(progress);
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(
            new TestClock(new DateTime(2026, 9, 9, 0, 0, 0, DateTimeKind.Utc)));
        services.AddSingleton(succeeding);
        var provider = services.BuildServiceProvider();

        var adapter = new QuartzJobAdapter(provider, NullLogger<QuartzJobAdapter>.Instance);

        var jobData = new JobDataMap
        {
            { QuartzJobScheduler.JobCodeKey, typeof(IBackgroundJob).FullName! },
            { QuartzJobScheduler.PayloadKey, "null" },
        };

        var jobDetail = Substitute.For<IJobDetail>();
        var key = new JobKey(JobId);
        jobDetail.Key.Returns(key);
        jobDetail.JobDataMap.Returns(jobData);

        var trigger = Substitute.For<ITrigger>();
        trigger.JobDataMap.Returns(new JobDataMap());

        var scheduler = Substitute.For<IScheduler>();

        var context = Substitute.For<IJobExecutionContext>();
        context.JobDetail.Returns(jobDetail);
        context.Trigger.Returns(trigger);
        context.Scheduler.Returns(scheduler);
        context.CancellationToken.Returns(CancellationToken.None);

        await adapter.Execute(context);

        await scheduler.Received(1).DeleteJob(key, Arg.Any<CancellationToken>());
    }
}
