// tests/Ecr.Application.Tests/Calculations/CalcSubjectSync/StreamOwnerAndBindingRuleTests.cs
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.CalcSubjectSync;

/// <summary>
/// ✎ project-window (план 12.12, етап 4a, §7.2–7.3): власник місяця потоку (<see cref="StreamOwner"/>) і правило «один
/// потік — один об'єкт» (<see cref="StreamBindingRule"/>, перевірка в <see cref="CalcSubjectStreamService"/>).
/// </summary>
/// <remarks>
/// Мутації (локально): місяць події за UTC замість місцевого часу — червоні обидва тести межі року; «перший із кількох»
/// замість <c>null</c> у <see cref="StreamOwner.OwnerOf"/> — червоне «кілька прив'язок»; прибрати умову
/// <c>!a.Enforced &amp;&amp; !b.Enforced</c> — червоне «типово 0 — як доти»; прибрати виняток довідкового потоку —
/// червоне «довідковий потік».
/// </remarks>
public sealed class StreamOwnerAndBindingRuleTests
{
    private const int UserId = 3;

    /// <summary>UTC+5 цілий рік, без переходу на літній час.</summary>
    private const string Zone = "Asia/Atyrau";

    private static readonly CalcSubjectProjectLink Y2026 = Link(26, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31));

    private static readonly CalcSubjectProjectLink Y2027 = Link(27, new DateOnly(2027, 1, 1), new DateOnly(2027, 12, 31));

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    // 31.12.2026 18:59:59 UTC = 31.12 23:59:59 місцевого → грудень 2026, проєкт 2026.
    [InlineData("2026-12-31T18:59:59Z", 202612, 26)]
    // 31.12.2026 19:00:00 UTC = 01.01.2027 00:00 місцевого → січень 2027, проєкт 2027 (за UTC це ще 2026 рік).
    [InlineData("2026-12-31T19:00:00Z", 202701, 27)]
    // 31.12.2025 19:00 UTC = 01.01.2026 00:00 місцевого → перший місяць проєкту 2026.
    [InlineData("2025-12-31T19:00:00Z", 202601, 26)]
    public void Власник_на_межі_року_рахується_за_місцевим_часом_пояса_UTC_плюс_5(string startUtc, int periodKey, int owner)
    {
        var start = DateTime.Parse(startUtc, null, System.Globalization.DateTimeStyles.AdjustToUniversal);

        Assert.Equal(periodKey, StreamOwner.PeriodKeyOf(start, Zone));
        Assert.Equal((owner, periodKey), StreamOwner.OwnerOfEvent(start, [Y2026, Y2027]));
        Assert.Equal(owner, StreamOwner.OwnerOf(periodKey, [Y2026, Y2027]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Подія_через_північ_31_грудня_цілком_належить_року_початку()
    {
        // Початок 31.12.2026 23:30 місцевого (18:30 UTC), кінець 01.01.2027 00:30 місцевого: власник — за ПОЧАТКОМ.
        var start = new DateTime(2026, 12, 31, 18, 30, 0, DateTimeKind.Utc);
        var end = start.AddHours(1);

        Assert.Equal((26, 202612), StreamOwner.OwnerOfEvent(start, [Y2026, Y2027]));

        // Якби рахували за кінцем — був би вже наступний рік (доказ, що приклад справді перетинає межу).
        Assert.Equal((27, 202701), StreamOwner.OwnerOfEvent(end, [Y2026, Y2027]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Місяць_без_прив_язки_з_кількома_прив_язками_чи_з_непридатним_ключем_власника_не_має()
    {
        var overlapping = Link(30, new DateOnly(2026, 7, 1), new DateOnly(2027, 6, 30));

        Assert.Null(StreamOwner.OwnerOf(202512, [Y2026, Y2027]));
        Assert.Null(StreamOwner.OwnerOf(202801, [Y2026, Y2027]));
        Assert.Null(StreamOwner.OwnerOf(202609, [Y2026, overlapping]));
        Assert.Equal(26, StreamOwner.OwnerOf(202606, [Y2026, overlapping]));
        Assert.Null(StreamOwner.OwnerOf(202613, [Y2026]));
        Assert.Null(StreamOwner.OwnerOf(0, [Y2026]));
        Assert.Null(StreamOwner.OwnerOf(202606, []));
        Assert.Null(StreamOwner.OwnerOfEvent(new DateTime(2026, 9, 10, 0, 0, 0, DateTimeKind.Utc), [Y2026, overlapping]));

        // Лише ДАТИ проєкту: місяць, чий перший день раніше початку проєкту (проєкт із середини місяця), — без власника.
        var midMonth = Link(31, new DateOnly(2026, 3, 15), new DateOnly(2026, 12, 31));
        Assert.Null(StreamOwner.OwnerOf(202603, [midMonth]));
        Assert.Equal(31, StreamOwner.OwnerOf(202604, [midMonth]));
    }

    /// <summary>
    /// ✎ етап 4b (§7.2): місяць рядка — за початком події лише там, де проєкт-власник місяця початку під новими правилами;
    /// місяць без власника — лише коли під новими правилами всі прив'язки. Інакше — як доти (колонка дати).
    /// </summary>
    /// <remarks>
    /// Мутації (локально): власника не питати (лише «всі прив'язки») — червоне «власник увімкнув, сусід ні»; для місяця без
    /// власника <c>Any</c> замість <c>All</c> — червоне «без власника, увімкнули не всі».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Місяць_рядка_за_початком_події_лише_під_новими_правилами_власника()
    {
        var start = new DateTime(2026, 12, 31, 23, 30, 0);   // місцевий початок
        var date = new DateTime(2027, 1, 1);                 // колонка дати — наступний місяць
        var on2026 = Y2026 with { Enforced = true };
        var on2027 = Y2027 with { Enforced = true };

        // Типово 0 — як доти.
        Assert.Equal(202701, StreamOwner.RowPeriodKey(start, date, [Y2026, Y2027]));

        // Власник місяця початку (2026) увімкнув, сусід ні — за початком; навпаки — як доти.
        Assert.Equal(202612, StreamOwner.RowPeriodKey(start, date, [on2026, Y2027]));
        Assert.Equal(202701, StreamOwner.RowPeriodKey(start, date, [Y2026, on2027]));

        // Місяць початку без власника (до першого проєкту): нове правило — лише коли ввімкнули всі.
        var before = new DateTime(2025, 12, 31, 23, 30, 0);
        var beforeDate = new DateTime(2026, 1, 1);
        Assert.Equal(202601, StreamOwner.RowPeriodKey(before, beforeDate, [on2026, Y2027]));
        Assert.Equal(202512, StreamOwner.RowPeriodKey(before, beforeDate, [on2026, on2027]));
        Assert.Equal(202601, StreamOwner.RowPeriodKey(before, beforeDate, []));

        // Місяці збігаються — той самий ключ за будь-яких правил.
        Assert.Equal(202606, StreamOwner.RowPeriodKey(new DateTime(2026, 6, 30, 23, 0, 0), new DateTime(2026, 6, 30), [on2026]));
        Assert.Equal(202606, StreamOwner.RowPeriodKey(new DateTime(2026, 6, 30, 23, 0, 0), new DateTime(2026, 6, 30), [Y2026]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public void Правило_перевіряє_лише_пари_де_хоча_б_один_проєкт_увімкнув_нові_правила()
    {
        var a = Project(1, "A", 2026, enforced: false);
        var b = Project(2, "B", 2026, enforced: false);
        var c = Project(3, "C", 2026, enforced: true);
        var next = Project(4, "N", 2027, enforced: true);
        var otherZone = Project(5, "Z", 2028, enforced: true) with { TimeZoneId = "Europe/Kyiv" };

        // Типово 0 — як доти: перетин двох старих проєктів не порушення.
        Assert.Null(StreamBindingRule.FirstViolation([a, b]));

        // Один із пари ввімкнув — перетин дат відмовляє (порядок пари — за Id).
        var overlap = StreamBindingRule.FirstViolation([c, a]);
        Assert.Equal((StreamBindingViolationKind.DatesOverlap, "A", "C"), (overlap!.Kind, overlap.First.ProjectCode, overlap.Second.ProjectCode));

        // Сусідні роки не перетинаються (межа включна з обох боків: 31.12 і 01.01 — різні дні).
        Assert.Null(StreamBindingRule.FirstViolation([c, next]));
        Assert.Null(StreamBindingRule.FirstViolation([a, next]));

        // Один день спільний — уже перетин.
        var touching = next with { ProjectId = 6, ProjectCode = "T", PeriodStart = new DateOnly(2026, 12, 31) };
        Assert.Equal(StreamBindingViolationKind.DatesOverlap, StreamBindingRule.FirstViolation([c, touching])!.Kind);

        // Різні пояси без перетину дат — окреме порушення; між двома старими проєктами — ні.
        Assert.Equal(StreamBindingViolationKind.TimeZonesDiffer, StreamBindingRule.FirstViolation([next, otherZone])!.Kind);
        Assert.Null(StreamBindingRule.FirstViolation([a, otherZone with { Enforced = false }]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public async Task Запис_потоку_відмовляє_другій_прив_язці_з_перетином_дат_коли_правило_ввімкнено()
    {
        var (service, admin) = Create(Project(1, "LAND26", 2026, enforced: true), Project(2, "LAND26B", 2026, enforced: false));

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => service.CreateAsync(Config(methodologyId: 4, 1, 2), default));

        Assert.Equal(CalcSubjectStreamService.ProjectOverlapKey, error.Details!["messageKey"]);
        Assert.Equal(("LAND26", "LAND26B", "projects"), (error.Details["projectA"], error.Details["projectB"], error.Details["field"]));
        await admin.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default);

        // Зміна наявного потоку — те саме правило.
        admin.LoadAsync(11, Arg.Any<CancellationToken>()).Returns(Config(methodologyId: 4, 1) with { Id = 11 });
        await Assert.ThrowsAsync<BusinessRuleException>(() => service.UpdateAsync(11, Config(methodologyId: 4, 1, 2), default));
        await admin.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public async Task Запис_потоку_відмовляє_проєктам_у_різних_поясах_коли_правило_ввімкнено()
    {
        var (service, _) = Create(
            Project(1, "LAND26", 2026, enforced: true), Project(2, "LAND27", 2027, enforced: false) with { TimeZoneId = "Europe/Kyiv" });

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => service.CreateAsync(Config(methodologyId: 4, 1, 2), default));

        Assert.Equal(CalcSubjectStreamService.ProjectTimeZoneKey, error.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public async Task Типово_правило_вимкнене_і_запис_з_перетином_дат_проходить_як_доти()
    {
        var (service, admin) = Create(Project(1, "LAND26", 2026, enforced: false), Project(2, "LAND26B", 2026, enforced: false));

        await service.CreateAsync(Config(methodologyId: 4, 1, 2), default);

        await admin.Received(1).SaveAsync(null, Arg.Any<CalcSubjectStreamDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public async Task Довідковий_потік_прив_язується_до_двох_проєктів_з_перетином_дат_і_з_увімкненим_правилом()
    {
        var (service, admin) = Create(Project(1, "LAND26", 2026, enforced: true), Project(2, "LAND26B", 2026, enforced: true));

        await service.CreateAsync(Config(methodologyId: null, 1, 2), default);

        await admin.Received(1).SaveAsync(null, Arg.Any<CalcSubjectStreamDto>(), Arg.Any<CancellationToken>());
        await admin.DidNotReceiveWithAnyArgs().BindingProjectsAsync(default!, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public async Task Потік_без_методології_потоку_але_з_методологією_в_правилі_рядка_не_довідковий()
    {
        var (service, _) = Create(Project(1, "LAND26", 2026, enforced: true), Project(2, "LAND26B", 2026, enforced: true));
        var config = Config(methodologyId: null, 1, 2) with { RowMethodologies = [new CalcSubjectRuleDto("EFID", "Any", null, 4)] };

        var error = await Assert.ThrowsAsync<BusinessRuleException>(() => service.CreateAsync(config, default));

        Assert.Equal(CalcSubjectStreamService.ProjectOverlapKey, error.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "project-window")]
    public async Task Сусідні_роки_в_одному_поясі_з_увімкненим_правилом_записуються()
    {
        var (service, admin) = Create(Project(1, "LAND26", 2026, enforced: true), Project(2, "LAND27", 2027, enforced: true));

        await service.CreateAsync(Config(methodologyId: 4, 1, 2), default);

        await admin.Received(1).SaveAsync(null, Arg.Any<CalcSubjectStreamDto>(), Arg.Any<CancellationToken>());
    }

    private static CalcSubjectProjectLink Link(int projectId, DateOnly start, DateOnly end)
        => new(projectId, "P" + projectId, start, end, Zone, 45, 0, 0, []);

    private static StreamBindingProject Project(int id, string code, int year, bool enforced)
        => new(id, code, new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), Zone, enforced);

    private static CalcSubjectStreamDto Config(int? methodologyId, params int[] projectIds)
        => new(
            null, "S_A", "Stream A", 2, 9, ["EFID"], "StartTime", methodologyId, "Event", true, "EFID", "Modified", "StartTime", null, null,
            null, "None", null, null, false, null, [], [], [], [],
            [.. projectIds.Select(id => new CalcSubjectProjectLinkDto(id, 0, 0, []))]);

    private static (CalcSubjectStreamService Service, ICalcSubjectStreamAdminStore Admin) Create(params StreamBindingProject[] projects)
    {
        var admin = Substitute.For<ICalcSubjectStreamAdminStore>();
        admin.FindViewAsync(2, 9, Arg.Any<CancellationToken>()).Returns((ExternalTransport.PiSqlClient, "V"));
        admin.MissingMethodologiesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([]);
        admin.MissingProjectsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns([]);
        admin.BindingProjectsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(ci => (IReadOnlyList<StreamBindingProject>)[.. projects.Where(p => ci.Arg<IReadOnlyCollection<int>>().Contains(p.ProjectId))]);
        admin.SaveAsync(null, Arg.Any<CalcSubjectStreamDto>(), Arg.Any<CancellationToken>()).Returns(11);
        admin.LoadAsync(11, Arg.Any<CancellationToken>()).Returns(Config(4) with { Id = 11 });

        var access = Substitute.For<IAccessDecisionService>();
        var profile = new AccessBuilder { UserId = UserId }
            .Permission(CalcSubjectStreamService.ManagePermission)
            .Permission(CalcSubjectService.ViewPermission)
            .Permission(CalcSubjectStreamService.SourceBindingPermission)
            .Build();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(profile);
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(new DateTime(2026, 12, 13, 0, 0, 0, DateTimeKind.Utc));

        var view = Substitute.For<IExternalTableSource, IExternalEventIdSource>();
        view.Transport.Returns(ExternalTransport.PiSqlClient);
        ((IExternalEventIdSource)view).Transport.Returns(ExternalTransport.PiSqlClient);
        ((IExternalEventIdSource)view).DefaultRangeColumn.Returns("StartTime");
        view.ReadTableAsync(0, default!, default, default!, 0, default)
            .ReturnsForAnyArgs(new ExternalTable(["EFID", "StartTime", "Modified"], [], false));

        var service = new CalcSubjectStreamService(
            admin, Substitute.For<ICalcSubjectSyncStore>(), [view], [(IExternalEventIdSource)view], access, user,
            Substitute.For<IBackgroundJobScheduler>(), clock);
        return (service, admin);
    }
}
