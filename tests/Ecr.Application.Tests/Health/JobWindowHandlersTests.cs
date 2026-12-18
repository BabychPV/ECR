// tests/Ecr.Application.Tests/Health/JobWindowHandlersTests.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Health.JobWindows;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Health;

/// <summary>
/// ✎ integ-job-windows-screen (AC-1, AC-U): час фонових задач — формат, джерело (екран → конфігурація → вбудоване),
/// перетин із вікнами викладки, збереження з причиною й журналом, скидання кешу й переставлення розкладу.
/// </summary>
/// <remarks>
/// Мутації: (1) у <c>Resolve</c> поміняти порядок «екран/конфігурація» — червоний «джерело»; (2) прибрати
/// <c>settings.Invalidate()</c> або <c>rescheduler.ApplyAsync</c> у збереженні — червоний «після коміту»; (3) прибрати
/// перевірку причини — червоний «без причини».
/// </remarks>
public sealed class JobWindowHandlersTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    private readonly IJobWindowStore _store = Substitute.For<IJobWindowStore>();
    private readonly IJobWindowSettings _settings = Substitute.For<IJobWindowSettings>();
    private readonly IJobWindowRescheduler _rescheduler = Substitute.For<IJobWindowRescheduler>();
    private readonly IBackgroundJobScheduler _scheduler = Substitute.For<IBackgroundJobScheduler>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly List<JobWindowSettingRow> _rows = [];

    public JobWindowHandlersTests()
    {
        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        Grant(JobWindowHandlers.ViewPermission, JobWindowHandlers.ManagePermission);
        _store.ListSettingsAsync(Arg.Any<CancellationToken>()).Returns(_ => _rows.ToList());
        _store.LastRunsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns([new JobWindowLastRun("consistency-check", Now.AddHours(-7), Now.AddHours(-7).AddMinutes(3), "Succeeded")]);
        _settings.ConfiguredValue(Arg.Any<JobWindowDefinition>()).Returns((string?)null);
        _settings.ConfiguredDeploymentWindows().Returns(_ => _deploymentConfig);
        _store.GetDeploymentWindowsAsync(Arg.Any<CancellationToken>()).Returns(_ => _deploymentRow);
    }

    /// <summary>Вікна викладки тестового майданчика — у конфігурації процесу (як у <c>appsettings.json</c> Api).</summary>
    private const string SiteDeploymentWindows = "02:00-02:45, 03:15-04:15";

    private string? _deploymentConfig = SiteDeploymentWindows;

    private JobWindowSettingRow? _deploymentRow;

    private void Grant(params string[] permissions)
    {
        var builder = new AccessBuilder { UserId = 9 };
        foreach (var permission in permissions)
        {
            builder.Permission(permission);
        }

        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(builder.Build());
    }

    private JobWindowHandlers Handler()
        => new(_store, _settings, _rescheduler, _scheduler, _access, _user, _uow, _audit, _clock);

    /// <summary>Формат: вікно <c>HH:mm-HH:mm</c> (через північ теж), щоденний запуск <c>HH:mm</c>; решта — недійсне.</summary>
    [Theory]
    [Trait("Requirement", "integ-job-windows-screen")]
    [InlineData(JobWindowKind.Window, "02:15-05:00", "02:15-05:00", 165)]
    [InlineData(JobWindowKind.Window, "22:30-01:00", "22:30-01:00", 150)]
    [InlineData(JobWindowKind.Window, " 01:00 - 05:00 ", "01:00-05:00", 240)]
    [InlineData(JobWindowKind.Window, "02:15-02:15", null, 0)]
    [InlineData(JobWindowKind.Window, "2:15-05:00", null, 0)]
    [InlineData(JobWindowKind.Window, "24:00-05:00", null, 0)]
    [InlineData(JobWindowKind.Window, "02:15", null, 0)]
    [InlineData(JobWindowKind.DailyAt, "02:15", "02:15", 0)]
    [InlineData(JobWindowKind.DailyAt, "02:15-05:00", null, 0)]
    [InlineData(JobWindowKind.DailyAt, "", null, 0)]
    public void Формат_часу_задачі(JobWindowKind kind, string text, string? expected, int minutes)
    {
        var window = JobWindow.Parse(kind, text);

        Assert.Equal(expected, window?.ToString());
        Assert.Equal(minutes, (int)(window?.Length.TotalMinutes ?? 0));
    }

    /// <summary>Cron: щоденний запуск — один тік; вікно — тік на початку і щогодини, через північ теж.</summary>
    [Theory]
    [Trait("Requirement", "integ-job-windows-screen")]
    [InlineData(JobWindowKind.DailyAt, "02:15", "0 15 2 * * ?")]
    [InlineData(JobWindowKind.Window, "02:15-05:00", "0 15 2,3,4 * * ?")]
    [InlineData(JobWindowKind.Window, "22:00-02:00", "0 0 22,23,0,1 * * ?")]
    public void Cron_виводиться_з_часу(JobWindowKind kind, string text, string cron)
        => Assert.Equal(cron, JobWindow.Parse(kind, text)!.Value.Cron);

    /// <summary>Перетин із вікнами викладки 02:00–02:45 і 03:15–04:15 (через північ теж).</summary>
    [Theory]
    [Trait("Requirement", "integ-job-windows-screen")]
    [InlineData(JobWindowKind.Window, "02:15-05:00", "02:00-02:45,03:15-04:15")]
    [InlineData(JobWindowKind.Window, "22:00-02:01", "02:00-02:45")]
    [InlineData(JobWindowKind.Window, "02:45-03:15", "")]
    [InlineData(JobWindowKind.Window, "05:00-01:59", "")]
    [InlineData(JobWindowKind.DailyAt, "02:15", "02:00-02:45")]
    [InlineData(JobWindowKind.DailyAt, "04:15", "")]
    [InlineData(JobWindowKind.DailyAt, "00:30", "")]
    public void Перетин_із_вікнами_викладки(JobWindowKind kind, string text, string overlaps)
        => Assert.Equal(
            overlaps,
            string.Join(',', DeploymentWindowList.Resolve(null, SiteDeploymentWindows)
                .Overlaps(JobWindow.Parse(kind, text)!.Value).Select(w => w.ToString())));

    /// <summary>
    /// ✎ огляд #1307: формат переліку вікон викладки — <c>HH:mm-HH:mm</c> через кому/крапку з комою/новий рядок; порожньо —
    /// вікон немає; недійсне вікно, однакові межі, понад <see cref="DeploymentWindowList.MaxCount"/> — відмова.
    /// </summary>
    [Theory]
    [Trait("Requirement", "integ-job-windows-screen")]
    [InlineData("03:15-04:15, 02:00-02:45", "02:00-02:45, 03:15-04:15")]
    [InlineData("01:00-01:30;23:00-00:30\n01:00-01:30", "01:00-01:30, 23:00-00:30")]
    [InlineData("  ", "")]
    [InlineData("", "")]
    [InlineData("01:00-01:00", null)]
    [InlineData("01:00", null)]
    [InlineData("01:00-01:30, x", null)]
    [InlineData("00:00-00:30,01:00-01:30,02:00-02:30,03:00-03:30,04:00-04:30,05:00-05:30,06:00-06:30,07:00-07:30,08:00-08:30,09:00-09:30,10:00-10:30", null)]
    public void Формат_вікон_викладки(string text, string? expected)
        => Assert.Equal(expected, DeploymentWindowList.Parse(text) is { } windows ? DeploymentWindowList.Format(windows) : null);

    /// <summary>
    /// ✎ огляд #1307: джерело вікон викладки — екран (і порожній перелік з екрана теж — «вікон немає»), тоді конфігурація,
    /// тоді нічого. Недійсне пропускається.
    /// </summary>
    [Fact]
    [Trait("Requirement", "integ-job-windows-screen")]
    public void Джерело_вікон_викладки_екран_потім_конфігурація_потім_немає()
    {
        Assert.Equal(("01:00-01:30", JobWindowSource.System), Of(DeploymentWindowList.Resolve("01:00-01:30", SiteDeploymentWindows)));
        Assert.Equal(("", JobWindowSource.System), Of(DeploymentWindowList.Resolve("", SiteDeploymentWindows)));
        Assert.Equal((SiteDeploymentWindows, JobWindowSource.Configuration), Of(DeploymentWindowList.Resolve("bad", SiteDeploymentWindows)));
        Assert.Equal(("", JobWindowSource.Default), Of(DeploymentWindowList.Resolve(null, null)));
        Assert.Equal(("", JobWindowSource.Default), Of(DeploymentWindowList.Resolve(null, "25:00-26:00")));

        static (string, JobWindowSource) Of(DeploymentWindowSet set) => (set.Value, set.Source);
    }

    /// <summary>
    /// ✎ огляд #1307, AC-U: ІНШИЙ набір вікон викладки змінює попередження — і в переліку, і в перегляді. Мутація: повернути
    /// вбудований перелік у код (ігнорувати збережене/конфігурацію) — червоний.
    /// </summary>
    [Theory]
    [Trait("Requirement", "integ-job-windows-screen")]
    [InlineData(null, SiteDeploymentWindows, "02:30", "02:00-02:45")]
    [InlineData(null, "01:00-01:30", "02:30", "")]
    [InlineData(null, "01:00-01:30", "01:15", "01:00-01:30")]
    [InlineData("05:00-05:30", SiteDeploymentWindows, "05:10", "05:00-05:30")]
    [InlineData("05:00-05:30", SiteDeploymentWindows, "02:30", "")]
    [InlineData("", SiteDeploymentWindows, "02:30", "")]
    [InlineData(null, null, "02:30", "")]
    public async Task Інший_набір_вікон_викладки_змінює_попередження(string? saved, string? configured, string start, string overlaps)
    {
        _deploymentConfig = configured;
        _deploymentRow = saved is null ? null : new JobWindowSettingRow(DeploymentWindowList.SettingKey, saved, Now.AddDays(-1), "Адмін");
        _rows.Add(new JobWindowSettingRow("consistency-check", start, Now.AddDays(-1), "Адмін"));

        var view = await Handler().ListAsync(CancellationToken.None);
        var preview = await Handler().PreviewAsync("submission-snapshot-retention", new JobWindowPreviewRequest(start), CancellationToken.None);

        Assert.Equal(overlaps, string.Join(',', view.Items.Single(i => i.Code == "consistency-check").DeploymentOverlaps));
        Assert.Equal(overlaps, string.Join(',', preview.DeploymentOverlaps));
        Assert.Equal(saved is null ? (configured is null ? "Default" : "Configuration") : "System", view.DeploymentWindows.Source);
        Assert.Equal(DeploymentWindowList.ConfigKey, view.DeploymentWindows.ConfigKey);
    }

    /// <summary>
    /// ✎ огляд #1307: збереження вікон викладки — нормалізований перелік, журнал безпеки з причиною і попереднім значенням;
    /// розкладів задач не чіпає. Недійсний перелік чи порожня причина — відмова без запису.
    /// </summary>
    [Fact]
    [Trait("Requirement", "integ-job-windows-screen")]
    public async Task Збереження_вікон_викладки_з_причиною_і_журналом()
    {
        var result = await Handler().SaveDeploymentWindowsAsync(
            new SaveDeploymentWindowsRequest(" 05:00-05:30 ; 01:00-01:30 ", "  New release slot  "), CancellationToken.None);

        await _store.Received(1).WriteDeploymentWindowsAsync("01:00-01:30, 05:00-05:30", 9, Now, Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => e.EventType == JobWindowHandlers.DeploymentWindowsUpdatedEventType
                                             && e.DetailsJson!.Contains("\"reason\":\"New release slot\"", StringComparison.Ordinal)
                                             && e.DetailsJson.Contains($"\"previousValue\":\"{SiteDeploymentWindows}\"", StringComparison.Ordinal)
                                             && e.DetailsJson.Contains("\"previousSource\":\"Configuration\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        Assert.Equal(["01:00-01:30", "05:00-05:30"], result.Windows);
        Assert.Equal("System", result.Source);
        await _rescheduler.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default, default);

        var invalid = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().SaveDeploymentWindowsAsync(
            new SaveDeploymentWindowsRequest("01:00-01:00", "x"), CancellationToken.None));
        Assert.Equal("err.ECR-REQ-0422.deploymentWindowsInvalid", invalid.Details!["messageKey"]);
        var noReason = await Assert.ThrowsAsync<BusinessRuleException>(() => Handler().SaveDeploymentWindowsAsync(
            new SaveDeploymentWindowsRequest("01:00-01:30", " "), CancellationToken.None));
        Assert.Equal("err.ECR-REQ-0422.windowReasonRequired", noReason.Details!["messageKey"]);
        await _store.Received(1).WriteDeploymentWindowsAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// ✎ огляд #1307 (MED): <c>System.RunJob</c> сам по собі НЕ змінює ні часу задачі, ні вікон викладки — потрібне окреме
    /// <c>System.ManageJobSchedules</c>; перегляд лишається за <c>System.ViewHealth</c>. Мутація: повернути
    /// <c>ManagePermission = "System.RunJob"</c> — червоний.
    /// </summary>
    [Fact]
    [Trait("Requirement", "integ-job-windows-screen")]
    public async Task RunJob_без_ManageJobSchedules_не_змінює_вікон()
    {
        Assert.Equal("System.ManageJobSchedules", JobWindowHandlers.ManagePermission);
        Grant(JobWindowHandlers.ViewPermission, "System.RunJob");

        await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().SaveAsync("consistency-check", new SaveJobWindowRequest("03:00", "x"), CancellationToken.None));
        await Assert.ThrowsAsync<AccessDeniedException>(
            () => Handler().SaveDeploymentWindowsAsync(new SaveDeploymentWindowsRequest("01:00-01:30", "x"), CancellationToken.None));
        await _store.DidNotReceiveWithAnyArgs().WriteSettingAsync(default!, default!, default, default, default);
        await _store.DidNotReceiveWithAnyArgs().WriteDeploymentWindowsAsync(default!, default, default, default);
        Assert.Equal(JobWindowCatalog.All.Count, (await Handler().ListAsync(CancellationToken.None)).Items.Count);

        Grant(JobWindowHandlers.ViewPermission, JobWindowHandlers.ManagePermission);
        await Handler().SaveAsync("consistency-check", new SaveJobWindowRequest("03:00", "x"), CancellationToken.None);
        await _store.Received(1).WriteSettingAsync(Arg.Any<JobWindowDefinition>(), "03:00", 9, Now, Arg.Any<CancellationToken>());
    }

    /// <summary>AC-U: для КОЖНОЇ задачі каталогу джерело — екран, тоді конфігурація, тоді вбудоване; недійсне пропускається.</summary>
    [Theory]
    [Trait("Requirement", "integ-job-windows-screen")]
    [MemberData(nameof(Codes))]
    public void Джерело_екран_потім_конфігурація_потім_вбудоване(string code)
    {
        var definition = JobWindowCatalog.Find(code)!;
        var (a, b) = definition.Kind == JobWindowKind.Window ? ("10:00-12:00", "13:00-15:00") : ("10:00", "13:00");

        var system = JobWindowCatalog.Resolve(definition, a, b);
        Assert.Equal((a, JobWindowSource.System), (system.Window.ToString(), system.Source));

        var configured = JobWindowCatalog.Resolve(definition, "bad", b);
        Assert.Equal((b, JobWindowSource.Configuration), (configured.Window.ToString(), configured.Source));

        var fallback = JobWindowCatalog.Resolve(definition, null, "bad");
        Assert.Equal((definition.DefaultValue, JobWindowSource.Default), (fallback.Window.ToString(), fallback.Source));
        Assert.True(fallback.ConfiguredInvalid);
    }

    /// <summary>Коди каталогу для параметризованих тестів.</summary>
    public static TheoryData<string> Codes()
    {
        var data = new TheoryData<string>();
        foreach (var definition in JobWindowCatalog.All)
        {
            data.Add(definition.Code);
        }

        return data;
    }

    /// <summary>Перелік — увесь каталог (клієнт переліку не має), з джерелом, наступним запуском і тривалістю прогону.</summary>
    [Fact]
    [Trait("Requirement", "integ-job-windows-screen")]
    public async Task Перелік_віддає_всі_задачі_каталогу_з_джерелом_і_останнім_прогоном()
    {
        _rows.Add(new JobWindowSettingRow("consistency-check", "03:00", Now.AddDays(-1), "Адмін"));
        _settings.ConfiguredValue(Arg.Is<JobWindowDefinition>(d => d.Code == JobWindowCatalog.SupersededSweepCode))
            .Returns("01:00-05:00");

        var view = await Handler().ListAsync(CancellationToken.None);

        Assert.Equal(JobWindowCatalog.All.Select(d => d.Code), view.Items.Select(i => i.Code));
        var consistency = view.Items.Single(i => i.Code == "consistency-check");
        Assert.Equal(("03:00", "System", "Адмін", 180), (consistency.Value, consistency.Source, consistency.ModifiedBy, consistency.LastRun!.DurationSeconds));
        Assert.True(consistency.NextRunUtc > Now && consistency.NextRunUtc <= Now.AddDays(1));
        var sweep = view.Items.Single(i => i.Code == JobWindowCatalog.SupersededSweepCode);
        Assert.Equal(("01:00-05:00", "Configuration"), (sweep.Value, sweep.Source));
        Assert.Equal("02:15", view.Items.Single(i => i.Code == "orphan-scan").Value);
    }

    /// <summary>
    /// AC-1, AC-U: збереження пише значення, журнал безпеки з причиною і попереднім значенням, ПІСЛЯ коміту скидає кеш і
    /// переставляє розклади — для будь-якої задачі каталогу.
    /// </summary>
    [Theory]
    [Trait("Requirement", "integ-job-windows-screen")]
    [InlineData("superseded-results-sweep", "01:30-05:00", "02:00-02:45,03:15-04:15")]
    [InlineData("consistency-check", "05:10", "")]
    [InlineData("submission-snapshot-retention", "02:30", "02:00-02:45")]
    public async Task Збереження_з_причиною_журналом_і_переставленням_розкладу(string code, string value, string overlaps)
    {
        var order = new List<string>();
        _uow.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(1).AndDoes(_ => order.Add("commit"));
        _settings.When(s => s.Invalidate()).Do(_ => order.Add("invalidate"));
        _rescheduler.ApplyAsync(_scheduler, false, Arg.Any<CancellationToken>()).Returns(1).AndDoes(_ => order.Add("reschedule"));

        var result = await Handler().SaveAsync(code, new SaveJobWindowRequest(value, "  Longer night  "), CancellationToken.None);

        var definition = JobWindowCatalog.Find(code)!;
        await _store.Received(1).WriteSettingAsync(definition, value, 9, Now, Arg.Any<CancellationToken>());
        await _audit.Received(1).WriteSecurityEventAsync(
            Arg.Is<SecurityEventRecord>(e => e.EventType == JobWindowHandlers.UpdatedEventType
                                             && e.DetailsJson!.Contains($"\"job\":\"{code}\"", StringComparison.Ordinal)
                                             && e.DetailsJson.Contains("\"reason\":\"Longer night\"", StringComparison.Ordinal)
                                             && e.DetailsJson.Contains($"\"previousValue\":\"{definition.DefaultValue}\"", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        Assert.Equal(["commit", "invalidate", "reschedule"], order);
        Assert.Equal((value, overlaps), (result.Value, string.Join(',', result.DeploymentOverlaps)));
    }

    /// <summary>Недійсний формат, порожня причина, невідома задача — відмова без запису.</summary>
    [Theory]
    [Trait("Requirement", "integ-job-windows-screen")]
    [InlineData("superseded-results-sweep", "02:15", "Причина", "err.ECR-REQ-0422.jobWindowInvalid")]
    [InlineData("consistency-check", "02:15-03:00", "Причина", "err.ECR-REQ-0422.jobStartInvalid")]
    [InlineData("consistency-check", "03:00", "   ", "err.ECR-REQ-0422.windowReasonRequired")]
    public async Task Відмова_без_запису(string code, string value, string reason, string messageKey)
    {
        var error = await Assert.ThrowsAsync<BusinessRuleException>(
            () => Handler().SaveAsync(code, new SaveJobWindowRequest(value, reason), CancellationToken.None));

        Assert.Equal(messageKey, error.Details!["messageKey"]);
        await _store.DidNotReceiveWithAnyArgs().WriteSettingAsync(default!, default!, default, default, default);
        _settings.DidNotReceive().Invalidate();
    }

    /// <summary>Невідома задача — 404; зміна без <c>System.ManageJobSchedules</c> — відмова доступу.</summary>
    [Fact]
    [Trait("Requirement", "integ-job-windows-screen")]
    public async Task Невідома_задача_і_право_зміни()
    {
        await Assert.ThrowsAsync<NotFoundException>(
            () => Handler().SaveAsync("archive-transfer", new SaveJobWindowRequest("03:00", "x"), CancellationToken.None));

        Grant(JobWindowHandlers.ViewPermission);
        await Assert.ThrowsAnyAsync<EcrException>(
            () => Handler().SaveAsync("consistency-check", new SaveJobWindowRequest("03:00", "x"), CancellationToken.None));
        await _store.DidNotReceiveWithAnyArgs().WriteSettingAsync(default!, default!, default, default, default);

        var preview = await Handler().PreviewAsync("consistency-check", new JobWindowPreviewRequest("nope"), CancellationToken.None);
        Assert.False(preview.Valid);
        Assert.Equal("02:15", preview.CurrentValue);
    }
}
