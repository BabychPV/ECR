// tests/Ecr.Api.Tests/Health/ReportViewsHealthTests.cs
using Ecr.Api.Health;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests.Health;

/// <summary>
/// Картка <c>reportviews</c>: збій генерації вʼюх (50422/50409) — жовтий із назвою
/// шаблону й причиною, не 503; після успішного повтору — зелений.
/// </summary>
/// <remarks>
/// Мутація (прогнано): у <see cref="ReportViewsHealthCheck"/> замінити
/// <c>Degraded</c> на <c>Healthy</c> для непорожнього переліку → червоний.
/// </remarks>
public sealed class ReportViewsHealthTests
{
    private static readonly HealthCheckContext Context = new()
    {
        Registration = new HealthCheckRegistration("reportviews", Substitute.For<IHealthCheck>(), null, null),
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Без_збоїв_зелений()
    {
        var result = await CheckAsync(new ReportViewStatus());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [InlineData(50422, "таблиця 7 має 251 колонок")]
    [InlineData(50409, "дві таблиці дають одне ім'я вʼюхи rpt.v_A_B")]
    public async Task Збій_генерації_жовтий_з_шаблоном_версією_і_кодом_а_повтор_очищає(int code, string reason)
    {
        var status = new ReportViewStatus();
        status.Failed(new ReportViewFailure(12, code, $"шаблон WATER, версія 3: {reason}"));

        var result = await CheckAsync(status);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("WATER", result.Description, StringComparison.Ordinal);
        Assert.Contains(reason, result.Description, StringComparison.Ordinal);
        Assert.Contains($"[{code}]", result.Description, StringComparison.Ordinal);
        Assert.Equal("12", result.Data["templateVersionIds"]);

        status.Succeeded(12);

        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(status)).Status);
    }

    /// <summary>
    /// ✎ P-4b (D-479): вʼюхи після публікації будуються у фоні — картка каже «оновлюються» (зелена, з шаблонами), а збій
    /// важливіший за «оновлюються». Мутація: прибрати гілку pending — перше твердження про текст червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Вʼюхи_у_фоні_оновлюються_зелений_з_шаблонами_а_збій_важливіший()
    {
        var status = new ReportViewStatus();
        var g41 = status.Pending(41);
        var g7 = status.Pending(7);

        var updating = await CheckAsync(status);

        Assert.Equal(HealthStatus.Healthy, updating.Status);
        Assert.Contains("being updated in the background", updating.Description, StringComparison.Ordinal);
        Assert.Contains("7, 41", updating.Description, StringComparison.Ordinal);
        Assert.Equal("7, 41", updating.Data["pendingTemplates"]);

        status.Failed(new ReportViewFailure(12, 50422, "шаблон WATER, версія 3: таблиця 7 має 251 колонок"));
        Assert.Equal(HealthStatus.Degraded, (await CheckAsync(status)).Status);

        status.Succeeded(12);
        status.Settled(7, g7);
        status.Settled(41, g41);
        var done = await CheckAsync(status);
        Assert.Equal(HealthStatus.Healthy, done.Status);
        Assert.DoesNotContain("being updated", done.Description, StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ P-4b (D-479): задача, що стартувала до нової публікації, не знімає «оновлюються» — у черзі злитий повтор.
    /// Мутація: <c>Settled</c> без звірки покоління — друге твердження червоне.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Задача_старша_за_нову_публікацію_не_знімає_оновлюються_повтор_знімає()
    {
        var status = new ReportViewStatus();
        status.Pending(5);

        // Перша задача стартувала; публікація під час прогону ставить нову позначку і злитий повтор; перша завершилась.
        var firstRun = status.PendingGeneration(5);
        status.Pending(5);
        status.Settled(5, firstRun);
        Assert.Equal([5], status.PendingTemplates());
        Assert.Contains("being updated", (await CheckAsync(status)).Description, StringComparison.Ordinal);

        // Повтор стартував і завершився.
        status.Settled(5, status.PendingGeneration(5));
        Assert.Empty(status.PendingTemplates());

        // Задача без позначки (повтор «Restart» після рестарту Api) нічого не ламає.
        status.Settled(9, 0);
        Assert.Empty(status.PendingTemplates());
    }

    /// <summary>A table too wide even in blocks: the card names the table and what to do, stays green, and forgets it once the table fits.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task A_table_too_wide_for_one_row_is_named_until_it_fits()
    {
        var status = new ReportViewStatus();
        status.RowWidth("v_A_S_T", "template A, sheet S, table T, all versions: 9000 bytes, the limit is 8060");

        var wide = await CheckAsync(status);

        Assert.Equal(HealthStatus.Healthy, wide.Status);
        Assert.Contains("template A, sheet S, table T, all versions: 9000 bytes", wide.Description, StringComparison.Ordinal);
        Assert.Contains("split the table", wide.Description, StringComparison.Ordinal);
        Assert.Equal(1, wide.Data["tooWide"]);

        status.RowWidth("v_A_S_T", null);
        Assert.DoesNotContain("too wide", (await CheckAsync(status)).Description, StringComparison.Ordinal);
    }

    /// <summary>Views without room for names: the card gives each with its count and the way to a name, beside the remark about the width, and forgets it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task Views_without_room_for_names_are_listed_with_the_way_to_get_them()
    {
        var status = new ReportViewStatus();
        status.NamesLeftOut("v_B_S_T", 24);
        status.NamesLeftOut("v_A_S_T", 3);

        var said = await CheckAsync(status);

        Assert.Equal(HealthStatus.Healthy, said.Status);
        Assert.Contains("one row has no room for them", said.Description, StringComparison.Ordinal);

        // The names are a list of their own for the page, not a paragraph of the sentence.
        Assert.DoesNotContain("rpt.v_A_S_T", said.Description, StringComparison.Ordinal);
        Assert.Equal(
            [new ViewWithoutNamesDto("rpt.v_A_S_T", 3), new ViewWithoutNamesDto("rpt.v_B_S_T", 24)],
            Assert.IsType<List<ViewWithoutNamesDto>>(said.Data["viewsWithoutNames"]));
        Assert.Equal(2, said.Data["namesLeftOut"]);

        status.RowWidth("v_C_S_T", "template C, sheet S, table T: 9000 bytes, the limit is 8060");
        var both = await CheckAsync(status);
        Assert.Contains("template C, sheet S", both.Description, StringComparison.Ordinal);
        Assert.Contains("one row has no room for them", both.Description, StringComparison.Ordinal);

        status.NamesLeftOut("v_A_S_T", 0);
        status.NamesLeftOut("v_B_S_T", 0);
        Assert.DoesNotContain("no room", (await CheckAsync(status)).Description, StringComparison.Ordinal);
    }

    /// <summary>Two runs at once are usual after an update: green while the job comes back, yellow when its repeats have ended.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "fx-stable-views-job-time-limit")]
    public async Task Views_another_run_builds_are_waited_for_and_yellow_only_when_the_repeats_have_ended()
    {
        var start = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Utc);
        var status = new ReportViewStatus(new TestClock(start));
        var busy = new ReportViewFailure(null, ReportViewGenerator.BusyError, "template 7 is being regenerated by another session");
        status.Waiting(busy);

        var waiting = await CheckAsync(status, start);
        Assert.Equal(HealthStatus.Healthy, waiting.Status);
        Assert.Contains("repeats in 2 min", waiting.Description, StringComparison.Ordinal);
        Assert.Equal(1, waiting.Data["waitingRuns"]);

        // Every repeat finds it busy: the time is counted from the first one.
        status.Waiting(busy);
        Assert.Equal(start, Assert.Single(status.Snapshot()).WaitingSince);
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(status, start + JobDeferral.MaxDeferral)).Status);
        var ended = await CheckAsync(status, start + JobDeferral.MaxDeferral + TimeSpan.FromSeconds(1));
        Assert.Equal(HealthStatus.Degraded, ended.Status);
        Assert.Contains("template 7", ended.Description, StringComparison.Ordinal);

        // A failure beside it isn't hidden by the wait.
        status.Failed(new ReportViewFailure(12, 50422, "template B: 251 columns"));
        Assert.Equal(HealthStatus.Degraded, (await CheckAsync(status, start)).Status);

        status.Succeeded(null);
        Assert.Equal(HealthStatus.Healthy, (await CheckAsync(status, start + TimeSpan.FromDays(1))).Status);
    }

    private static Task<HealthCheckResult> CheckAsync(IReportViewStatus status, DateTime? now = null)
    {
        var user = Substitute.For<ICurrentUser>();
        user.Language.Returns("en");
        return new ReportViewsHealthCheck(status, new FakeUiStringCatalog(), user, new TestClock(now ?? DateTime.UtcNow))
            .CheckHealthAsync(Context, CancellationToken.None);
    }
}
