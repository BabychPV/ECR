using Ecr.Application.Common;
using Ecr.Application.Periods;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Projects.Archive;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ F-1 / F-2 (рішення власника 17.12, «шаблон не може бути ширшим за проєкт»): політика LAND_OPEN (закриття +900 днів)
/// при зміщенні вікна проєкту 0 — місяці закриваються кінцем вікна, блокера <c>OpenPeriods</c> у готовності архівації
/// немає; календар віддає <c>endsAt</c>, обрізаний кінцем вікна, а не 2028/2029 з політики.
/// </summary>
/// <remarks>
/// Мутації: (1) у <c>PeriodStateCalculator.Calculate</c> без <c>Clip</c> → червоні обидва тести готовності (місяці Open);
/// (2) у <c>GetPeriodCalendarHandler</c> віддати <c>p.ComputedCloseAt</c> без <c>Clip</c> → червоний тест календаря.
/// </remarks>
public sealed class ProjectWindowClipTests
{
    /// <summary>Після кінця вікна (31.12.2026 + 0 днів) за поясом Atyrau (+5).</summary>
    private static readonly DateTime Jan2027 = new(2027, 1, 2, 9, 0, 0, DateTimeKind.Utc);

    private static readonly PeriodPolicy LandOpen = new(
        EcrCode.Create("LAND_OPEN"), openOffsetDays: 0, graceOffsetDays: 900, hardCloseOffsetDays: 900, yearGraceOffsetDays: 0);

    private static Project LandProject()
    {
        var project = ProjectBuilder.Project();
        project.ChangeWindowOffset(0);
        var zone = SiteTimeZone.Create(project.TimeZoneId).ToTimeZoneInfo();
        var periods = Enumerable.Range(1, 12).Select(m =>
        {
            var period = new Period(
                project.Id, new PeriodKey((2026 * 100) + m), (byte)m,
                new DateOnly(2026, m, 1), new DateOnly(2026, m, DateTime.DaysInMonth(2026, m)));
            period.RecomputeBoundaries(LandOpen, zone);
            period.AdvanceTo(PeriodState.Open, new DateTime(2026, m, 2, 0, 0, 0, DateTimeKind.Utc));
            return period;
        }).ToList();
        ProjectBuilder.Attach(project, periods);
        return project;
    }

    private static ProjectWindow Window(Project project, bool autoReopen)
        => ProjectWindowResolver.Instance.Resolve(ProjectWindowFacts.Of(project), 45) with { YearEndAutoReopen = autoReopen };

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "F-1")]
    [InlineData(true)]
    [InlineData(false)]
    public void Land_open_вікно_0_місяці_закриті_і_готовність_без_OpenPeriods(bool autoReopen)
    {
        var project = LandProject();
        var window = Window(project, autoReopen);

        var open = ProjectArchiving.AdvanceAndListOpen(project, Jan2027, window);

        Assert.Empty(open);
        Assert.All(project.Periods, p => Assert.Equal(PeriodState.Closed, p.State));

        var readiness = ArchiveReadinessRule.Evaluate(
            new ArchiveReadinessFacts(Jan2027, window.EndsAtUtc, open, new ArchiveReadinessData([], [], 0, 0)));
        Assert.DoesNotContain(ArchiveBlocker.OpenPeriods, readiness.Blockers(ArchiveMode.Automatic));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "F-2")]
    public async Task Календар_endsAt_обрізано_кінцем_вікна()
    {
        var project = LandProject();
        var periods = Substitute.For<IPeriodStore>();
        periods.FindProjectAsync(project.Id, Arg.Any<CancellationToken>()).Returns(project);
        periods.GetPolicyAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(LandOpen);

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission("Document.View")
                .Grant(ResourceKind.Project, project.Id, GrantLevel.Read)
                .Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);

        var handler = new GetPeriodCalendarHandler(periods, access, user, Substitute.For<ICampaignSummaryStore>());
        var calendar = await handler.HandleAsync(project.Id, CancellationToken.None);

        var windowEnd = Window(project, autoReopen: true).EndsAtUtc;
        Assert.Equal(12, calendar.Periods.Count);
        Assert.All(calendar.Periods, p =>
        {
            Assert.Equal(windowEnd, p.EndsAt.UtcDateTime);
            Assert.Equal(windowEnd, p.GraceEndsAt!.Value.UtcDateTime);
        });
    }
}
