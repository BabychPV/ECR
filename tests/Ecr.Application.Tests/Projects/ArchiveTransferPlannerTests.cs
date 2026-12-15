using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P7a): планувальник нічного перенесення — які роки переносити (рішення власника 15.12:
/// П2 увімкнено типово, П4 кандидат — вікно закрите або натиснуто «Архівувати», готовність — правило ручної кнопки).
/// </summary>
/// <remarks>
/// Мутації (локально, 15.12): <c>IsConsidered</c> без «натиснуто Архівувати» — червоний «Натиснуто_Архівувати…»; без
/// перевірки <c>Status != Archived</c> — червоні «Неготовий_сусід…» і «Активний_сусід…»; межі не звіряються — червоний
/// «Без_меж…»; <c>Candidates</c> не дивиться на перемикач — червоний «Вимкнений_перемикач…».
/// </remarks>
[Trait("Requirement", "project-window")]
public sealed class ArchiveTransferPlannerTests
{
    private const int Year = 2060;

    private static ArchiveTransferProjectFacts Project(
        int id,
        ProjectStatus status = ProjectStatus.Archived,
        bool windowClosed = true,
        PeriodKind kind = PeriodKind.Monthly,
        bool archiving = false,
        params ArchiveBlocker[] blockers)
        => new(id, $"P{id}", status, archiving, kind, windowClosed, blockers);

    private static IReadOnlyCollection<int> AllBounds(int year = Year)
        => [.. Enumerable.Range((year * 100) + 1, 12), ((year + 1) * 100) + 1];

    private static ArchiveTransferYearFacts YearFacts(
        IReadOnlyList<ArchiveTransferProjectFacts> projects,
        IReadOnlyCollection<int>? bounds = null,
        IReadOnlyCollection<int>? archived = null,
        int year = Year)
        => new(year, projects, bounds ?? AllBounds(year), archived ?? []);

    [Fact]
    public void Закрите_вікно_і_позначений_архів_рік_кандидат_з_діапазоном_і_найменшим_проєктом()
    {
        var plan = ArchiveTransferPlanner.Plan(true, [YearFacts([Project(9), Project(4)])]);

        var year = Assert.Single(plan.Candidates);
        Assert.Equal((Year, 206001, 206012, 4), (year.Year, year.FromPeriodKey, year.ToPeriodKey, year.AnchorProjectId));
        Assert.Equal(["P4", "P9"], year.Projects.Select(p => p.Code));
        Assert.Empty(year.Issues);
    }

    [Fact]
    public void Натиснуто_Архівувати_до_закриття_вікна_рік_теж_кандидат()
    {
        var plan = ArchiveTransferPlanner.Plan(true, [YearFacts([Project(1, windowClosed: false)])]);

        Assert.Equal(Year, Assert.Single(plan.Candidates).Year);
    }

    [Fact]
    public void Рік_без_закритих_вікон_і_без_позначки_не_розглядається()
    {
        var plan = ArchiveTransferPlanner.Plan(true, [YearFacts([Project(1, ProjectStatus.Active, windowClosed: false)])]);

        Assert.Empty(plan.Years);
    }

    [Fact]
    public void Неготовий_сусід_блокує_рік_усім_з_причиною()
    {
        var plan = ArchiveTransferPlanner.Plan(
            true,
            [YearFacts([Project(1), Project(2, blockers: [ArchiveBlocker.SubmittedNotApproved, ArchiveBlocker.OpenPeriods])])]);

        Assert.Empty(plan.Candidates);
        var issue = Assert.Single(Assert.Single(plan.Years).Issues);
        Assert.Equal((ArchiveTransferBlocker.NotReady, (int?)2, "SubmittedNotApproved, OpenPeriods"), (issue.Kind, issue.ProjectId, issue.Detail));
    }

    [Fact]
    public void Активний_сусід_із_закритим_вікном_і_чернетка_блокують_рік()
    {
        var plan = ArchiveTransferPlanner.Plan(
            true,
            [YearFacts([Project(1), Project(2, ProjectStatus.Active), Project(3, ProjectStatus.Draft, windowClosed: false)])]);

        Assert.Empty(plan.Candidates);
        Assert.Equal(
            [(ArchiveTransferBlocker.NotArchived, 2, "Active, window closed"), (ArchiveTransferBlocker.NotArchived, 3, "Draft, window open")],
            Assert.Single(plan.Years).Issues.Select(i => (i.Kind, i.ProjectId!.Value, i.Detail)));
    }

    [Fact]
    public void Custom_і_прогін_що_триває_блокують_рік()
    {
        var custom = ArchiveTransferPlanner.Plan(true, [YearFacts([Project(1), Project(2, kind: PeriodKind.Custom)])]);
        var archiving = ArchiveTransferPlanner.Plan(true, [YearFacts([Project(1, archiving: true)])]);

        var year = Assert.Single(custom.Years);
        Assert.False(year.IsCandidate);
        Assert.Null(year.FromPeriodKey);
        Assert.Contains(year.Issues, i => i.Kind == ArchiveTransferBlocker.CustomPeriods);
        Assert.Contains(Assert.Single(archiving.Years).Issues, i => i.Kind == ArchiveTransferBlocker.Archiving);
    }

    [Fact]
    public void Без_меж_партицій_рік_не_переноситься_відмова_до_процедури()
    {
        var bounds = AllBounds().Where(k => k != 206007 && k != 206101).ToList();

        var plan = ArchiveTransferPlanner.Plan(true, [YearFacts([Project(1)], bounds)]);

        var issue = Assert.Single(Assert.Single(plan.Years).Issues);
        Assert.Equal((ArchiveTransferBlocker.PartitionBoundsMissing, "206007, 206101"), (issue.Kind, issue.Detail));
        Assert.Empty(plan.Candidates);
    }

    [Fact]
    public void Річний_проєкт_потребує_двох_меж_а_змішаний_рік_береться_найширшим()
    {
        var yearly = ArchiveTransferPlanner.Plan(true, [YearFacts([Project(1, kind: PeriodKind.Yearly)], bounds: [206001, 206002])]);
        var mixed = ArchiveTransferPlanner.Plan(
            true, [YearFacts([Project(1, kind: PeriodKind.Yearly), Project(2, kind: PeriodKind.Quarterly)], bounds: [206001, 206002])]);

        Assert.Equal((206001, 206001), (Assert.Single(yearly.Candidates).FromPeriodKey!.Value, yearly.Candidates[0].ToPeriodKey!.Value));
        var year = Assert.Single(mixed.Years);
        Assert.Equal(206004, year.ToPeriodKey);
        Assert.Equal("206003, 206004, 206005", Assert.Single(year.Issues).Detail);
    }

    [Fact]
    public void Перенесений_рік_пропускається_а_частково_перенесений_блокується()
    {
        var done = ArchiveTransferPlanner.Plan(true, [YearFacts([Project(1)], archived: [.. Enumerable.Range(206001, 12)])]);
        var partial = ArchiveTransferPlanner.Plan(true, [YearFacts([Project(1)], archived: [206001])]);

        Assert.Empty(done.Years);
        var issue = Assert.Single(Assert.Single(partial.Years).Issues);
        Assert.Equal((ArchiveTransferBlocker.PartiallyTransferred, "206001"), (issue.Kind, issue.Detail));
    }

    [Fact]
    public void Вимкнений_перемикач_нічого_не_переносить_але_показує_що_було_б()
    {
        var plan = ArchiveTransferPlanner.Plan(false, [YearFacts([Project(1)])]);

        Assert.False(plan.Enabled);
        Assert.Empty(plan.Candidates);
        Assert.Equal(Year, Assert.Single(plan.WouldTransfer).Year);
    }

    [Fact]
    public void Роки_незалежні_і_впорядковані()
    {
        var plan = ArchiveTransferPlanner.Plan(
            true,
            [
                YearFacts([Project(5), Project(6, ProjectStatus.Active)], year: 2062),
                YearFacts([Project(3)], year: 2061),
            ]);

        Assert.Equal([2061, 2062], plan.Years.Select(y => y.Year));
        Assert.Equal(2061, Assert.Single(plan.Candidates).Year);
    }

    [Fact]
    public void Перемикач_рядка_немає_увімкнено_лише_нуль_вимикає()
    {
        Assert.True(ProjectArchiveSettings.ParseTransferEnabled(null));
        Assert.True(ProjectArchiveSettings.ParseTransferEnabled("1"));
        Assert.False(ProjectArchiveSettings.ParseTransferEnabled("0"));
    }

    [Fact]
    public async Task Попередній_перегляд_лише_з_правом_керування_і_лише_читає()
    {
        var store = Substitute.For<IArchiveTransferStore>();
        store.ListProjectsWithPeriodsAsync(Arg.Any<CancellationToken>()).Returns([]);
        var settings = Substitute.For<IProjectWindowStore>();
        settings.ReadSettingAsync(ProjectArchiveSettings.TransferEnabledKey, Arg.Any<CancellationToken>()).Returns("0");
        var planning = new ArchiveTransferPlanning(
            store, Substitute.For<IArchiveReadinessStore>(), Substitute.For<IArchivedYearCheck>(), settings);
        var access = Substitute.For<IAccessDecisionService>();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var clock = Substitute.For<IClock>();
        var handler = new ArchiveTransferPreviewHandler(planning, access, user, clock);

        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(new AccessBuilder { UserId = 9 }.Build());
        await Assert.ThrowsAsync<AccessDeniedException>(() => handler.GetAsync(CancellationToken.None));
        await store.DidNotReceive().ListProjectsWithPeriodsAsync(Arg.Any<CancellationToken>());

        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(ArchiveTransferPreviewHandler.Permission).Build());
        var plan = await handler.GetAsync(CancellationToken.None);

        Assert.False(plan.Enabled);
        Assert.Empty(plan.Years);
        await settings.DidNotReceive().WriteSettingAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }
}
