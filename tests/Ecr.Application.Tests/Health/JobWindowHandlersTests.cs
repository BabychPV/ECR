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
    }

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
            string.Join(',', JobWindowCatalog.DeploymentOverlaps(JobWindow.Parse(kind, text)!.Value).Select(w => w.ToString())));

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

    /// <summary>Невідома задача — 404; зміна без <c>System.RunJob</c> — відмова доступу.</summary>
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
