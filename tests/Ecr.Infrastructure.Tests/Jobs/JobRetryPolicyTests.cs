// tests/Ecr.Infrastructure.Tests/Jobs/JobRetryPolicyTests.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// <see cref="JobRetryPolicy"/> — одне визначення ретраїв на Quartz і чергу в базі (MI-02, F1c).
/// </summary>
/// <remarks>
/// Поведінку <see cref="QuartzJobAdapter"/> після виносу тримають наявні
/// <c>QuartzJobAdapterRetryTests</c> і <c>QuartzJobFailureMessageTests</c>; тут —
/// сама політика, якою тепер користуються обидва виконавці.
/// Мутації: 30·2^n замість 30·2^(n-1) — перший тест червоний; прибрати
/// <see cref="JobLeaseLostException"/> з переліку — другий червоний.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage5)]
public sealed class JobRetryPolicyTests
{
    [Fact]
    public void Затримки_30_60_120_і_три_ретраї_четверта_спроба_остання()
    {
        Assert.Equal(
            [TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120)],
            Enumerable.Range(1, JobRetryPolicy.MaxRetryAttempts).Select(JobRetryPolicy.DelayBefore));

        var transient = new TimeoutException("мережа");
        Assert.True(JobRetryPolicy.ShouldRetry(0, transient));
        Assert.True(JobRetryPolicy.ShouldRetry(2, transient));
        Assert.False(JobRetryPolicy.ShouldRetry(3, transient));

        Assert.Throws<ArgumentOutOfRangeException>(() => JobRetryPolicy.DelayBefore(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => JobRetryPolicy.DelayBefore(4));
        Assert.Equal(QuartzJobAdapter.MaxRetryAttempts, JobRetryPolicy.MaxRetryAttempts);
    }

    /// <summary>
    /// ✎ integ-pi-sync-own-query-months: шматок синку потоку, що не прочитався й після свого одного повтору, не повторює задачу
    /// цілим потоком (AF дочитує скасовані запити — повтори їх накопичували); той самий код без цього типу — повторюється.
    /// </summary>
    /// <remarks>Мутація: прибрати арм <see cref="SourceReadTimeoutException"/> — червоне.</remarks>
    [Fact]
    public void Тайм_аут_шматка_синку_не_повторює_задачу()
    {
        Assert.False(JobRetryPolicy.ShouldRetry(0, new SourceReadTimeoutException(ErrorCodes.SourceUnavailable, "шматок")));
        Assert.False(JobRetryPolicy.ShouldRetry(0, new SourceRefreshFailedException(ErrorCodes.SourceUnavailable, "refresh")));
        Assert.True(JobRetryPolicy.ShouldRetry(0, new EcrException(ErrorCodes.SourceUnavailable, "шматок")));
        Assert.Equal(ErrorCodes.SourceUnavailable, JobRetryPolicy.ErrorCodeOf(new SourceReadTimeoutException(ErrorCodes.SourceUnavailable, "x")));
    }

    [Fact]
    public void Вердикти_і_втрачена_оренда_не_повторюються_транзієнтні_так()
    {
        Assert.False(JobRetryPolicy.IsWorthRetrying(new JobLeaseLostException("j-1")));
        Assert.False(JobRetryPolicy.IsWorthRetrying(new NotFoundException("ECR-PRD-0404", "немає")));
        Assert.False(JobRetryPolicy.IsWorthRetrying(new AccessDeniedException("ECR-AUTH-0403", "ні")));

        Assert.True(JobRetryPolicy.IsWorthRetrying(new BusinessRuleException("ECR-INT-0503", "джерело лежить")));
        Assert.True(JobRetryPolicy.IsWorthRetrying(new InvalidOperationException("дедлок")));

        Assert.Equal("ECR-INT-0503", JobRetryPolicy.ErrorCodeOf(new BusinessRuleException("ECR-INT-0503", "x")));
        Assert.Equal(ErrorCodes.Internal, JobRetryPolicy.ErrorCodeOf(new TimeoutException()));
    }

    /// <summary>
    /// Н-Л4: <see cref="BusinessRuleException"/> ретраїться лише з кодом «недоступно»;
    /// завелика відповідь джерела — ні, хоч код у неї той самий.
    /// </summary>
    /// <remarks>
    /// Мутації: прибрати арм <see cref="SourceResponseTooLargeException"/> — червоний
    /// перший рядок; <c>BusinessRuleException =&gt; true</c> — червоні рядки 0422.
    /// </remarks>
    [Fact]
    [Trait("Requirement", "L7-01")]
    public void Надто_глибокий_вираз_не_повторюється_і_має_власний_код()
    {
        // ⛔ L7-01: сторож стека обходу дерева виразу. Той самий вираз — той самий збій:
        // повтор лише ховав причину на 210 с і закінчувався ECR-SYS-0500.
        var tooDeep = new InsufficientExecutionStackException("too deep");

        Assert.False(JobRetryPolicy.IsWorthRetrying(tooDeep));
        Assert.False(JobRetryPolicy.ShouldRetry(0, tooDeep));
        Assert.Equal(ErrorCodes.ExpressionTooComplex, JobRetryPolicy.ErrorCodeOf(tooDeep));
    }

    /// <summary>A first document that can never be written does not take the repeat from the others.</summary>
    [Fact]
    public void Documents_not_written_are_tried_again_when_one_of_them_is_worth_it()
    {
        var never = new InsufficientExecutionStackException("too deep");
        var later = new TimeoutException("test");

        Assert.True(JobRetryPolicy.IsWorthRetrying(new DocumentsNotWrittenException(["A", "B"], [never, later])));
        Assert.False(JobRetryPolicy.IsWorthRetrying(new DocumentsNotWrittenException(["A", "B"], [never, never])));
    }

    /// <summary>
    /// RCN-2: детермінована відмова переносу версії (<c>ECR-DOC-0409</c>, подані аркуші / архів) не
    /// повторюється: задача одразу <c>Failed</c> з кодом, а не «виконується» 210 с із порожнім кодом.
    /// Інші конфлікти версій і транзієнтні збої повторюються, як і раніше.
    /// </summary>
    /// <remarks>
    /// Мутація: прибрати арм <c>ConcurrencyConflictException … IsMigrationRefusal</c> — перші рядки червоні.
    /// </remarks>
    [Fact]
    public void Відмова_переносу_версії_за_станом_не_повторюється_і_має_код_DOC_0409()
    {
        foreach (var key in new[]
                 {
                     "err.ECR-DOC-0409.migrateSheetsLocked", "err.ECR-DOC-0409.migrateProjectArchived",
                     "err.ECR-DOC-0409.migrateLockedOverrides", // V-7
                     "err.ECR-DOC-0409.migrateLockedMonths",
                     "err.ECR-DOC-0409.migrateLockedNewCalculated",
                     "err.ECR-DOC-0409.migrateSheetsLockedMore",
                     "err.ECR-DOC-0409.migrateLockedOverridesMore",
                     "err.ECR-DOC-0409.migrateLockedMonthsMore",
                     "err.ECR-DOC-0409.migrateLockedNewCalculatedMore",
                 })
        {
            var refusal = new ConcurrencyConflictException(
                ErrorCodes.DocumentSubmitted,
                "Перенос зачепив би подані або затверджені аркуші: 2.",
                new Dictionary<string, object?> { ["messageKey"] = key, ["lockedSheetsAffected"] = "2" });

            Assert.False(JobRetryPolicy.IsWorthRetrying(refusal));
            Assert.False(JobRetryPolicy.ShouldRetry(0, refusal));
            Assert.Equal("ECR-DOC-0409", JobRetryPolicy.ErrorCodeOf(refusal));
        }

        // Регресія: відмова даних переносу (ECR-SCHM-0422, BusinessRuleException) і раніше не ретраїлась.
        Assert.False(JobRetryPolicy.ShouldRetry(0, new BusinessRuleException("ECR-SCHM-0422", "dataLoss")));

        // Регресія: конфлікт без ключа переносу (інший ECR-DOC-0409 чи довільний) лишається повторюваним.
        Assert.True(JobRetryPolicy.IsWorthRetrying(
            new ConcurrencyConflictException(ErrorCodes.DocumentSubmitted, "подано")));
        Assert.True(JobRetryPolicy.IsWorthRetrying(
            new ConcurrencyConflictException(
                ErrorCodes.DocumentSubmitted,
                "подано",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-0409.other" })));
        Assert.True(JobRetryPolicy.IsWorthRetrying(new TimeoutException("503/deadlock")));
    }

    /// <summary>H14: the window chosen for a project is shorter than a window of its templates: the job says it at once, not after three waits.</summary>
    [Fact]
    [Trait("Finding", "H14")]
    public void A_window_that_is_too_short_for_the_templates_is_not_tried_again()
        => Assert.False(JobRetryPolicy.IsWorthRetrying(
            new ConcurrencyConflictException(
                "ECR-PRD-0409", "test", new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRD-0409.templateWindowWider" })));

    [Fact]
    public void Прикладна_відмова_ретраїться_лише_з_кодом_недоступності()
    {
        Assert.False(JobRetryPolicy.IsWorthRetrying(
            new SourceResponseTooLargeException(ErrorCodes.SourceUnavailable, "понад 50 МБ")));
        Assert.False(JobRetryPolicy.IsWorthRetrying(new BusinessRuleException("ECR-INT-0422", "запит не налаштовано")));
        Assert.False(JobRetryPolicy.IsWorthRetrying(new BusinessRuleException("ECR-UOM-0422", "одиниця не переводиться")));

        Assert.True(JobRetryPolicy.IsWorthRetrying(new BusinessRuleException(ErrorCodes.SourceUnavailable, "джерело лежить")));
        Assert.True(JobRetryPolicy.IsWorthRetrying(new BusinessRuleException(ErrorCodes.Archiving, "архівування")));
    }

    /// <summary>
    /// Сторож: кожен код каталогу зі статусом <c>503</c> («спробуйте пізніше») —
    /// у переліку транзієнтних, і в переліку немає нічого іншого.
    /// </summary>
    /// <remarks>
    /// ⛔ Новий код <c>…-0503</c>, не внесений у <see cref="JobRetryPolicy.TransientRuleCodes"/>,
    /// мовчки перестав би ретраїтись; код іншого статусу в переліку — повертав би
    /// три марні ретраї вердиктам. Обидва напрямки червоні тут, а не в проді.
    /// Мутація: прибрати <c>Archiving</c> з переліку — тест червоний.
    /// </remarks>
    [Fact]
    public void Сторож_перелік_транзієнтних_кодів_дорівнює_кодам_зі_статусом_503()
    {
        var unavailable = typeof(ErrorCodes)
            .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(f => f is { IsLiteral: true } && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .Where(code => code.EndsWith("-0503", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(
            unavailable.Order(StringComparer.Ordinal),
            JobRetryPolicy.TransientRuleCodes.Order(StringComparer.Ordinal));
    }
}
