using Ecr.Application.Calculations.Subjects;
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
/// ✎ integ-calc-subject (L1-API): права, 404 і 409 служби розрахунків без документа — до того, як щось ставиться в чергу
/// чи погоджується.
/// </summary>
public sealed class CalcSubjectServiceTests
{
    private const int UserId = 7;

    private static readonly CalcSubjectInfo Subject = new(
        1, "FLERT_FG", "Flare FG", 2, "FLERT", ExternalTransport.Sql, "SELECT 1", ["EFID"], "StartTime", 3, "M_FG",
        CalcSubjectGrain.Event, null, true);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Без_права_прогону_403_і_задача_не_ставиться()
    {
        var (service, store, jobs) = Create(new AccessBuilder { UserId = UserId }.Permission(CalcSubjectService.ViewPermission));

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(() => service.StartRunAsync(1, 209803, default));

        Assert.Equal("ECR-AUTH-0403", denied.ErrorCode);
        Assert.Equal(CalcSubjectService.RunPermission, denied.Details!["permission"]);
        await store.DidNotReceiveWithAnyArgs().FindAsync(default, default);
        await jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<ICalcSubjectRunJob>(default!, default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Без_права_погодження_403()
    {
        var (service, store, _) = Create(new AccessBuilder { UserId = UserId }.Permission(CalcSubjectService.RunPermission));

        var denied = await Assert.ThrowsAsync<AccessDeniedException>(() => service.ApproveAsync(1, 209803, default));

        Assert.Equal(CalcSubjectService.ApprovePermission, denied.Details!["permission"]);
        await store.DidNotReceiveWithAnyArgs().ApproveAsync(default, default, default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Невідомий_суб_єкт_404()
    {
        var (service, _, _) = Create(Everything());

        var missing = await Assert.ThrowsAsync<NotFoundException>(() => service.ListPeriodsAsync(99, default));

        Assert.Equal(RunCalcSubjectHandler.NotFoundKey, missing.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-3")]
    public async Task Прогін_погодженого_періоду_409_до_черги()
    {
        var (service, store, jobs) = Create(Everything());
        store.FindAsync(1, Arg.Any<CancellationToken>()).Returns(Subject);
        store.FindPeriodAsync(1, 209803, Arg.Any<CancellationToken>())
            .Returns(new CalcSubjectPeriodInfo(209803, CalcSubjectPeriodStatus.Approved, 5, 3, 3, null, null, UserId, null));

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => service.StartRunAsync(1, 209803, default));

        Assert.Equal("ECR-CALC-0409", refused.ErrorCode);
        Assert.Equal(RunCalcSubjectHandler.PeriodApprovedKey, refused.Details!["messageKey"]);
        await jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<ICalcSubjectRunJob>(default!, default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Погодження_непорахованого_періоду_409()
    {
        var (service, store, _) = Create(Everything());
        store.FindAsync(1, Arg.Any<CancellationToken>()).Returns(Subject);
        store.ApproveAsync(1, 209803, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(CalcSubjectApproveOutcome.NotCalculated);

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => service.ApproveAsync(1, 209803, default));

        Assert.Equal(CalcSubjectService.NotCalculatedKey, refused.Details!["messageKey"]);
    }

    /// <summary>✎ integ-calc-streams-live (огляд #1118 MED): тіньовий потік X_PI — лише для звірки паритету, погодженню не підлягає.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "CALC-STREAMS-LIVE-MED")]
    public async Task Погодження_тіньового_потоку_409_і_нічого_не_пише()
    {
        var (service, store, _) = Create(Everything());
        store.FindAsync(1, Arg.Any<CancellationToken>()).Returns(Subject with { Code = "STREAM_CHECK", ShadowOfId = 2, ShadowOfCode = Subject.Code });

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => service.ApproveAsync(1, 209803, default));

        Assert.Equal(CalcSubjectService.ShadowNotApprovableKey, refused.Details!["messageKey"]);
        Assert.Equal(Subject.Code, refused.Details!["shadowOf"]);
        await store.DidNotReceiveWithAnyArgs().ApproveAsync(default, default, default, default, default);
    }

    /// <summary>F198: the mark was saved between the check of the service and the approval: the same answer, with the calculation to approve.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task A_stream_marked_as_a_shadow_in_the_meantime_is_refused_as_a_shadow()
    {
        var (service, store, _) = Create(Everything());
        store.FindAsync(1, Arg.Any<CancellationToken>()).Returns(Subject, Subject with { ShadowOfId = 2, ShadowOfCode = "COMPARED" });
        store.ApproveAsync(1, 209803, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(CalcSubjectApproveOutcome.Shadow);

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => service.ApproveAsync(1, 209803, default));

        Assert.Equal((CalcSubjectService.ShadowNotApprovableKey, "COMPARED"), (refused.Details!["messageKey"], refused.Details["shadowOf"]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Прогін_ставиться_злитою_задачею_з_ключем_суб_єкта_й_періоду()
    {
        var (service, store, jobs) = Create(Everything());
        store.FindAsync(1, Arg.Any<CancellationToken>()).Returns(Subject);
        jobs.EnqueueCoalescedAsync<ICalcSubjectRunJob>(default!, default, default, default).ReturnsForAnyArgs("job-1");

        Assert.Equal("job-1", await service.StartRunAsync(1, 209803, default));

        await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectRunJob>(
            "calc-subject:1:209803", new CalcSubjectRunRequest(1, 209803, UserId), Arg.Any<CancellationToken>(), UserId);
    }

    /// <summary>
    /// ✎ PERF-1 (аудит calc-perf): прогін ПОТОКУ — маркером лейна recalc (<see cref="ICalcSubjectStreamRunJob"/>), з тією самою
    /// ціллю злиття; суб'єкт без потоку — як доти (<see cref="ICalcSubjectRunJob"/>, тест вище).
    /// </summary>
    /// <remarks>Мутація: потік ставиться ICalcSubjectRunJob — червоне (і прогін ішов би в спільні місця default Api).</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Прогін_потоку_ставиться_маркером_лейна_recalc()
    {
        var (service, store, jobs) = Create(Everything());
        store.FindAsync(1, Arg.Any<CancellationToken>()).Returns(Subject with { SourceEntityId = 9 });
        jobs.EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(default!, default, default, default).ReturnsForAnyArgs("job-s");

        Assert.Equal("job-s", await service.StartRunAsync(1, 209803, default));

        await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(
            "calc-subject:1:209803", new CalcSubjectRunRequest(1, 209803, UserId), Arg.Any<CancellationToken>(), UserId);
        await jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<ICalcSubjectRunJob>(default!, default, default, default);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(2098)]
    [InlineData(209813)]
    [InlineData(189912)]
    public async Task Ключ_періоду_не_YYYYMM_422(int periodKey)
    {
        var (service, _, _) = Create(Everything());

        var invalid = await Assert.ThrowsAsync<BusinessRuleException>(() => service.StartRunAsync(1, periodKey, default));

        Assert.Equal("ECR-CALC-0422", invalid.ErrorCode);
    }

    /// <summary>
    /// ✎ огляд #1100 №3: відкритий період зі зміненим складом (у черзі на перерахунок) не погоджується — інакше його числа
    /// замерзли б на старому складі. ✎ AZ-9 (аудит calc-perf): вердикт дає сховище в транзакції погодження
    /// (<see cref="CalcSubjectApproveOutcome.CompositionStale"/>; SQL-доказ — <c>CalcSubjectCompositionSqlTests</c>), служба лише
    /// перекладає його в 409 з ключем повідомлення і нічого не погоджує сама.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-4")]
    public async Task Погодження_відкритого_періоду_зі_зміненим_складом_409_до_запису()
    {
        var (service, store, _) = Create(Everything());
        store.FindAsync(1, Arg.Any<CancellationToken>()).Returns(Subject);
        store.ApproveAsync(1, 209803, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(CalcSubjectApproveOutcome.CompositionStale);

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => service.ApproveAsync(1, 209803, default));

        Assert.Equal("ECR-CALC-0409", refused.ErrorCode);
        Assert.Equal(CalcSubjectService.CompositionStaleKey, refused.Details!["messageKey"]);
        await store.DidNotReceiveWithAnyArgs().FindPeriodAsync(default, default, default);
    }

    /// <summary>
    /// ✎ огляд #1100 №1: період, пораховано до штампів (<c>CompositionStamp = NULL</c>), — склад невідомий: без позначки
    /// «склад змінено» і без заборони погодження. ⛔ Доказ: прибрати <c>p.CompositionStamp is not null</c> в <c>IsStale</c> — червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Період_без_штампа_не_застарілий_і_погоджується()
    {
        var (service, store, _) = Create(Everything());
        var legacy = new CalcSubjectPeriodInfo(209803, CalcSubjectPeriodStatus.Open, 5, 3, 3, null, null, null, null);
        store.FindAsync(1, Arg.Any<CancellationToken>()).Returns(Subject);
        store.CompositionStampsAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, string> { [209803] = S3('b') });
        store.ListPeriodsAsync(1, Arg.Any<CancellationToken>()).Returns([legacy]);
        store.FindPeriodAsync(1, 209803, Arg.Any<CancellationToken>()).Returns(legacy);
        store.ApproveAsync(1, 209803, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(CalcSubjectApproveOutcome.Approved);

        var periods = await service.ListPeriodsAsync(1, default);
        Assert.False(Assert.Single(periods).CompositionChanged);

        var approved = await service.ApproveAsync(1, 209803, default);
        Assert.False(approved.CompositionChanged);
    }

    /// <summary>
    /// ✎ fx-calc-subject-recalc-triggers: штамп старого формату (без префікса <c>s2</c>, рахувався з порожнього cfg.RegistryUse) —
    /// склад невідомий, як <c>NULL</c>: без позначки «склад змінено» і без заборони погодження. ⛔ Доказ: прибрати
    /// <c>IsCurrentFormat</c> в <c>IsStale</c> — червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Період_зі_штампом_старого_формату_не_застарілий()
    {
        var (service, store, _) = Create(Everything());
        var legacy = new CalcSubjectPeriodInfo(209803, CalcSubjectPeriodStatus.Open, 5, 3, 3, null, null, null, new string('e', 64));
        store.FindAsync(1, Arg.Any<CancellationToken>()).Returns(Subject);
        store.CompositionStampsAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, string> { [209803] = S3('b') });
        store.ListPeriodsAsync(1, Arg.Any<CancellationToken>()).Returns([legacy]);

        Assert.False(Assert.Single(await service.ListPeriodsAsync(1, default)).CompositionChanged);
    }

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger (AC-0/AC-1): джерело місяця затвердили ПІСЛЯ прогону (значення ті самі) — екран показує
    /// «змінено», погодження відкритого періоду — 409 до перерахунку; штамп попереднього формату s2 з тими самими значеннями —
    /// не «змінено». ⛔ Доказ: у <c>IsStale</c> порівнювати лише частину значень — червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-1")]
    public async Task Затвердження_джерела_після_прогону_застарілий_s2_з_тими_самими_значеннями_ні()
    {
        var (service, store, _) = Create(Everything());
        var open = new CalcSubjectPeriodInfo(209803, CalcSubjectPeriodStatus.Open, 5, 3, 3, null, null, null, S3('a'));
        var previous = new CalcSubjectPeriodInfo(209804, CalcSubjectPeriodStatus.Open, 6, 3, 3, null, null, null, "s2" + new string('a', 62));
        store.FindAsync(1, Arg.Any<CancellationToken>()).Returns(Subject);
        store.CompositionStampsAsync(1, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, string> { [209803] = S3('a', approved: 1), [209804] = S3('a', approved: 1) });
        store.ListPeriodsAsync(1, Arg.Any<CancellationToken>()).Returns([open, previous]);
        store.FindPeriodAsync(1, 209803, Arg.Any<CancellationToken>()).Returns(open);

        var periods = await service.ListPeriodsAsync(1, default);
        Assert.True(periods.Single(p => p.PeriodKey == 209803).CompositionChanged);
        Assert.False(periods.Single(p => p.PeriodKey == 209804).CompositionChanged);

        // ✎ AZ-9: при погодженні той самий вердикт (CalcSubjectInputStamp.Compare) дає сховище в транзакції погодження.
        store.ApproveAsync(1, 209803, UserId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(CalcSubjectApproveOutcome.CompositionStale);
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => service.ApproveAsync(1, 209803, default));
        Assert.Equal(CalcSubjectService.CompositionStaleKey, refused.Details!["messageKey"]);
    }

    /// <summary>Штамп третього формату: 12 символів найпізнішого затвердження (мс) + 4 кількості частин + 46 символів значень.</summary>
    private static string S3(char values, int approved = 0)
        => "s3" + approved.ToString("x12", System.Globalization.CultureInfo.InvariantCulture)
                + approved.ToString("x4", System.Globalization.CultureInfo.InvariantCulture) + new string(values, 46);

    private static AccessBuilder Everything()
        => new AccessBuilder { UserId = UserId }
            .Permission(CalcSubjectService.ViewPermission)
            .Permission(CalcSubjectService.RunPermission)
            .Permission(CalcSubjectService.ApprovePermission);

    private static (CalcSubjectService Service, ICalcSubjectStore Store, IBackgroundJobScheduler Jobs) Create(AccessBuilder profile)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile.Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var store = Substitute.For<ICalcSubjectStore>();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(new DateTime(2098, 3, 10, 9, 0, 0, DateTimeKind.Utc));

        // ✎ project-window (закрите вікно): прив'язка за старими правилами — сторож вікна нічого не блокує.
        // ✎ sync-months-outside-project: a stream month must lie in a linked project, so the tests' year has one.
        var links = Substitute.For<ICalcSubjectSyncStore>();
        links.ProjectsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(
            [new CalcSubjectProjectLink(1, "P98", new DateOnly(2098, 1, 1), new DateOnly(2098, 12, 31), "UTC", 0, 0, 0, [])]);
        return (new CalcSubjectService(store, access, user, jobs, clock, links), store, jobs);
    }
}
