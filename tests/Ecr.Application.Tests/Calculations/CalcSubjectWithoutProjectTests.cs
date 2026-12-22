using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// ✎ project-window (етап 4d, §7.5; рішення 11-A, 23-A): місяць «без проєкту» під новими правилами потоків — правило
/// (<see cref="StreamOwner.WithoutProject"/>), відмова ручного запуску, прогону й погодження зі зрозумілим кодом, пропуск
/// обходом складу. Кожна відмова — у парі з «дозволено».
/// </summary>
/// <remarks>
/// Мутації (локально): у <see cref="StreamOwner.WithoutProject"/> не зважати на <c>Enforced</c> власника чи всіх прив'язок —
/// червоні рядки «старі правила»; прибрати перевірку в <see cref="CalcSubjectService"/>, <see cref="RunCalcSubjectHandler"/>
/// чи <see cref="CalcSubjectCompositionSweep"/> — червоний відповідний тест із <c>true</c>.
/// </remarks>
public sealed class CalcSubjectWithoutProjectTests
{
    private const int UserId = 7;
    private const int Period = 202603;

    private static readonly CalcSubjectInfo Subject = new(
        1, "FLERT_FG", "Flare FG", 2, "FLERT", ExternalTransport.Sql, "SELECT 1", ["EFID"], "StartTime", 3, "M_FG",
        CalcSubjectGrain.Event, null, true);

    private static CalcSubjectProjectLink Link(int id, int year, bool enforced, bool draft = false)
        => new(id, "P" + year, new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), "UTC", 0, 0, 0, [])
        {
            Enforced = enforced,
            Draft = draft,
        };

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    // Власник є й активний — з проєктом за будь-яких правил.
    [InlineData(true, false, 202603, false)]
    [InlineData(false, false, 202603, false)]
    // Власник — чернетка: без проєкту лише під новими правилами.
    [InlineData(true, true, 202603, true)]
    [InlineData(false, true, 202603, false)]
    // Власника немає: без проєкту лише коли під новими правилами всі прив'язки.
    [InlineData(true, false, 202703, true)]
    [InlineData(false, false, 202703, false)]
    public void Місяць_без_проєкту_лише_під_новими_правилами(bool enforced, bool draft, int periodKey, bool expected)
        => Assert.Equal(expected, StreamOwner.WithoutProject(periodKey, [Link(1, 2026, enforced, draft)]));

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Місяць_без_власника_під_мішаними_правилами_і_без_привязок_як_доти()
    {
        // Одна прив'язка під старими правилами — місяць поза проєктами лишається за старими правилами.
        Assert.False(StreamOwner.WithoutProject(202803, [Link(1, 2026, true), Link(2, 2027, false)]));
        Assert.True(StreamOwner.WithoutProject(202803, [Link(1, 2026, true), Link(2, 2027, true)]));

        // Прив'язок немає зовсім (суб'єкт без потоку) — правило не діє.
        Assert.False(StreamOwner.WithoutProject(202603, []));

        // Два власники (перетин дат): власника немає — без проєкту лише під новими правилами на обох.
        Assert.True(StreamOwner.WithoutProject(202603, [Link(1, 2026, true), Link(2, 2026, true)]));
        Assert.False(StreamOwner.WithoutProject(202603, [Link(1, 2026, true), Link(2, 2026, false)]));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ручний_запуск_місяця_без_проєкту_409_до_черги(bool withoutProject)
    {
        var (service, store, jobs) = Service(withoutProject);

        var refused = await Record.ExceptionAsync(() => service.StartRunAsync(1, Period, default));

        if (!withoutProject)
        {
            Assert.Null(refused);
            await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectRunJob>(
                CalcSubjectService.TargetKey(1, Period), Arg.Any<object>(), Arg.Any<CancellationToken>(), UserId);
            return;
        }

        var rule = Assert.IsType<BusinessRuleException>(refused);
        Assert.Equal("ECR-CALC-0409", rule.ErrorCode);
        Assert.Equal(RunCalcSubjectHandler.PeriodWithoutProjectKey, rule.Details!["messageKey"]);
        Assert.Equal(("FLERT_FG", "202603"), (rule.Details["code"], rule.Details["periodKey"]));
        await jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<ICalcSubjectRunJob>(default!, default, default, default);
        _ = store;
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Погодження_місяця_без_проєкту_409_без_запису(bool withoutProject)
    {
        var (service, store, _) = Service(withoutProject);
        store.ApproveAsync(1, Period, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(CalcSubjectApproveOutcome.Approved);
        store.FindPeriodAsync(1, Period, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectPeriodInfo(Period, CalcSubjectPeriodStatus.Approved, 5, 3, 3, null, null, UserId, null));
        store.CompositionStampsAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, string>());

        var refused = await Record.ExceptionAsync(() => service.ApproveAsync(1, Period, default));

        if (!withoutProject)
        {
            Assert.Null(refused);
            await store.Received(1).ApproveAsync(1, Period, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
            return;
        }

        var rule = Assert.IsType<BusinessRuleException>(refused);
        Assert.Equal("ECR-CALC-0409", rule.ErrorCode);
        Assert.Equal(RunCalcSubjectHandler.PeriodWithoutProjectKey, rule.Details!["messageKey"]);
        await store.DidNotReceiveWithAnyArgs().ApproveAsync(default, default, default, default, default);
    }

    /// <summary>Задача прогону, що вже стояла в черзі: місяць без проєкту — відмова ДО створення прогону.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Прогін_місяця_без_проєкту_409_і_прогін_не_створюється(bool withoutProject)
    {
        var store = Store(withoutProject);
        store.CompositionStampsAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, string> { [Period] = "stamp" });
        var clock = Substitute.For<IClock>();
        var handler = new RunCalcSubjectHandler(
            store, Substitute.For<ICalcSubjectEvaluator>(), [], clock, Substitute.For<ICalcSubjectRowSource>(), NoLinks());

        var failure = await Record.ExceptionAsync(() => handler.RunAsync(1, Period, null, default));

        if (!withoutProject)
        {
            // Дозволено: прогін створено (далі він падає на підставному джерелі без адаптера — це вже не наша відмова).
            await store.Received(1).StartRunAsync(1, Period, null, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
            Assert.NotEqual(RunCalcSubjectHandler.PeriodWithoutProjectKey, (failure as EcrException)?.Details?["messageKey"]);
            return;
        }

        var rule = Assert.IsType<BusinessRuleException>(failure);
        Assert.Equal(RunCalcSubjectHandler.PeriodWithoutProjectKey, rule.Details!["messageKey"]);
        await store.DidNotReceiveWithAnyArgs().StartRunAsync(default, default, default, default, default);
    }

    /// <summary>Обхід складу: застарілий відкритий місяць без проєкту не ставиться; такий самий місяць із проєктом — ставиться.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task Обхід_складу_пропускає_місяці_без_проєкту(bool withoutProject, int queued)
    {
        var store = Substitute.For<ICalcSubjectStore>();
        store.ListAsync(Arg.Any<CancellationToken>()).Returns([Subject]);
        store.ListPeriodsAsync(1, Arg.Any<CancellationToken>()).Returns(
        [
            new CalcSubjectPeriodInfo(Period, CalcSubjectPeriodStatus.Open, 5, 3, 3, null, null, null, Stamp('a')),
            new CalcSubjectPeriodInfo(Period + 1, CalcSubjectPeriodStatus.Open, 6, 3, 3, null, null, null, Stamp('a')),
        ]);
        store.CompositionStampsAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, string> { [Period] = Stamp('b'), [Period + 1] = Stamp('b') });
        store.PeriodsOnSupersededVersionsAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSupersededPeriods(new HashSet<int>(), 0));
        store.FailedAttemptStampAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        store.PeriodsWithoutProjectAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(withoutProject ? new HashSet<int> { Period } : new HashSet<int>());
        var jobs = Substitute.For<IBackgroundJobScheduler>();

        var result = await new CalcSubjectCompositionSweep(store, jobs, NoLinks(), Substitute.For<IClock>()).RunAsync(default);

        Assert.Equal(queued, result.Queued);
        await jobs.Received(withoutProject ? 0 : 1).EnqueueCoalescedAsync<ICalcSubjectRunJob>(
            CalcSubjectService.TargetKey(1, Period), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
        await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectRunJob>(
            CalcSubjectService.TargetKey(1, Period + 1), Arg.Any<object>(), Arg.Any<CancellationToken>(), Arg.Any<int?>());
    }

    /// <summary>
    /// ✎ sync-months-outside-project: under the old rules too, the sweep does not queue a STREAM month in no linked project; a subject
    /// without a stream has no links and is queued as before.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "sync-months-outside-project")]
    [InlineData(9, 2026, 1)]
    [InlineData(9, 2025, 0)]
    [InlineData(null, 2025, 1)]
    public async Task Обхід_складу_не_ставить_місяць_потоку_поза_проєктами(int? sourceEntityId, int projectYear, int queued)
    {
        var store = Substitute.For<ICalcSubjectStore>();
        store.ListAsync(Arg.Any<CancellationToken>()).Returns([Subject with { SourceEntityId = sourceEntityId }]);
        store.ListPeriodsAsync(1, Arg.Any<CancellationToken>()).Returns(
            [new CalcSubjectPeriodInfo(Period, CalcSubjectPeriodStatus.Open, 5, 3, 3, null, null, null, Stamp('a'))]);
        store.CompositionStampsAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, string> { [Period] = Stamp('b') });
        store.PeriodsOnSupersededVersionsAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSupersededPeriods(new HashSet<int>(), 0));
        store.FailedAttemptStampAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        store.PeriodsWithoutProjectAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(new HashSet<int>());
        var links = Substitute.For<ICalcSubjectSyncStore>();
        links.ProjectsAsync(1, Arg.Any<CancellationToken>()).Returns([Link(1, projectYear, enforced: false)]);

        var result = await new CalcSubjectCompositionSweep(store, Substitute.For<IBackgroundJobScheduler>(), links, Substitute.For<IClock>()).RunAsync(default);

        Assert.Equal(queued, result.Queued);
    }

    /// <summary>
    /// ✎ sync-months-outside-project: a stream month in no linked project that the sweep would have recalculated is put on the dirty list,
    /// so every reader marks its numbers. Both causes: the composition changed, and only the methodology version was superseded.
    /// Once marked, the next passes write nothing; an approved month and an unchanged one are not marked.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "sync-months-outside-project")]
    [InlineData(true, false, false, false, 1)]
    [InlineData(false, true, false, false, 1)]
    [InlineData(true, false, true, false, 0)]
    [InlineData(true, false, false, true, 0)]
    [InlineData(false, false, false, false, 0)]
    public async Task Обхід_складу_позначає_місяць_поза_проєктами_один_раз(
        bool compositionChanged, bool versionSuperseded, bool alreadyDirty, bool approved, int marks)
    {
        var store = Substitute.For<ICalcSubjectStore>();
        store.ListAsync(Arg.Any<CancellationToken>()).Returns([Subject with { SourceEntityId = 9 }]);
        store.ListPeriodsAsync(1, Arg.Any<CancellationToken>()).Returns(
            [new CalcSubjectPeriodInfo(
                Period, approved ? CalcSubjectPeriodStatus.Approved : CalcSubjectPeriodStatus.Open, 5, 3, 3, null, null, null, Stamp('a'))]);
        store.CompositionStampsAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, string> { [Period] = Stamp(compositionChanged ? 'b' : 'a') });
        store.PeriodsOnSupersededVersionsAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectSupersededPeriods(versionSuperseded ? new HashSet<int> { Period } : new HashSet<int>(), 0));
        store.PeriodsWithoutProjectAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(new HashSet<int>());
        var links = Substitute.For<ICalcSubjectSyncStore>();
        links.ProjectsAsync(1, Arg.Any<CancellationToken>()).Returns([Link(1, 2025, enforced: false)]);
        links.FindSyncStateAsync(1, Arg.Any<CancellationToken>()).Returns(
            new CalcSubjectSyncStateInfo(null, null, null, null, "Succeeded", 0, 0, 0, 0, 0, null) { DirtyPeriods = alreadyDirty ? [Period] : [] });

        var result = await new CalcSubjectCompositionSweep(store, Substitute.For<IBackgroundJobScheduler>(), links, Substitute.For<IClock>()).RunAsync(default);

        Assert.Equal(0, result.Queued);
        await links.Received(marks).MarkDirtyAsync(1, Period, Arg.Any<CancellationToken>());
    }

    /// <summary>Штамп поточного формату: 12 + 4 нулі й 46 символів значень.</summary>
    private static string Stamp(char values) => "s3" + new string('0', 16) + new string(values, 46);

    private static ICalcSubjectStore Store(bool withoutProject)
    {
        var store = Substitute.For<ICalcSubjectStore>();
        store.FindAsync(1, Arg.Any<CancellationToken>()).Returns(Subject);
        store.FindPeriodAsync(1, Period, Arg.Any<CancellationToken>()).Returns((CalcSubjectPeriodInfo?)null);
        store.PeriodsWithoutProjectAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(withoutProject ? new HashSet<int> { Period } : new HashSet<int>());
        return store;
    }

    private static (CalcSubjectService Service, ICalcSubjectStore Store, IBackgroundJobScheduler Jobs) Service(bool withoutProject)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = UserId }
                .Permission(CalcSubjectService.ViewPermission)
                .Permission(CalcSubjectService.RunPermission)
                .Permission(CalcSubjectService.ApprovePermission)
                .Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var store = Store(withoutProject);
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(new DateTime(2026, 4, 10, 9, 0, 0, DateTimeKind.Utc));
        return (new CalcSubjectService(store, access, user, jobs, clock, NoLinks()), store, jobs);
    }

    /// <summary>Прив'язок проєктів немає: сторож закритого вікна (рішення 14.12) нічого не блокує — тест перевіряє лише 4d.</summary>
    private static ICalcSubjectSyncStore NoLinks()
    {
        var links = Substitute.For<ICalcSubjectSyncStore>();
        links.ProjectsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<CalcSubjectProjectLink>());
        return links;
    }
}
