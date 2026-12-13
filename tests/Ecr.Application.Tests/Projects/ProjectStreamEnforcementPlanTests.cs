// tests/Ecr.Application.Tests/Projects/ProjectStreamEnforcementPlanTests.cs
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Entities.Calculations;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ project-window (етап 4): порушення «один потік — один об'єкт» для перегляду перед увімкненням правил на проєкті і
/// перехід Approved → Open місяця потоку (§7.6).
/// </summary>
public sealed class ProjectStreamEnforcementPlanTests
{
    private static readonly StreamBindingProject Mine = Project(1, "P2026", 2026);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Порушення_лише_пари_цього_проєкту_з_перетином_дат_або_іншим_поясом()
    {
        var overlap = Project(2, "P2026B", 2026);
        var nextYear = Project(3, "P2027", 2027);
        var otherZone = Project(4, "P2028", 2028, "Europe/Kyiv");
        StreamEnforcementBinding[] bindings =
        [
            new(10, "S_A", Mine), new(10, "S_A", overlap), new(10, "S_A", nextYear),
            new(11, "S_B", Mine), new(11, "S_B", otherZone),

            // Сусідній рік у тому самому поясі — не порушення; потік без цього проєкту сюди не потрапляє взагалі.
            new(12, "S_C", Mine), new(12, "S_C", nextYear),
        ];

        var violations = ProjectStreamEnforcementPlan.Violations(1, bindings, _ => true);

        Assert.Equal(2, violations.Count);
        Assert.Equal(("S_A", StreamBindingViolationKind.DatesOverlap, 2), (violations[0].StreamCode, violations[0].Kind, violations[0].OtherProjectId));
        Assert.Equal(new DateOnly(2026, 1, 1), violations[0].OtherPeriodStart);
        Assert.Equal(("S_B", StreamBindingViolationKind.TimeZonesDiffer, 4), (violations[1].StreamCode, violations[1].Kind, violations[1].OtherProjectId));
        Assert.Equal("Europe/Kyiv", violations[1].OtherTimeZoneId);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Невидимий_інший_проєкт_лишається_порушенням_але_без_коду_й_дат()
    {
        StreamEnforcementBinding[] bindings = [new(10, "S_A", Mine), new(10, "S_A", Project(2, "SECRET", 2026))];

        var hidden = Assert.Single(ProjectStreamEnforcementPlan.Violations(1, bindings, _ => false));
        var shown = Assert.Single(ProjectStreamEnforcementPlan.Violations(1, bindings, _ => true));

        Assert.Equal(("S_A", StreamBindingViolationKind.DatesOverlap), (hidden.StreamCode, hidden.Kind));
        Assert.Null(hidden.OtherProjectId);
        Assert.Null(hidden.OtherProjectCode);
        Assert.Null(hidden.OtherPeriodStart);
        Assert.Equal("SECRET", shown.OtherProjectCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Рівень_правил_іншого_проєкту_на_вид_порушення_не_впливає()
    {
        var legacy = Project(2, "B", 2026);
        var enforced = legacy with { Enforced = true };

        Assert.Equal(StreamBindingViolationKind.DatesOverlap, StreamBindingRule.Between(Mine, legacy));
        Assert.Equal(StreamBindingViolationKind.DatesOverlap, StreamBindingRule.Between(Mine, enforced));
        Assert.Null(StreamBindingRule.Between(Mine, Project(3, "C", 2027)));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Погоджений_місяць_повертається_у_відкритий_із_записом_хто_коли_й_чому()
    {
        var now = new DateTime(2026, 3, 10, 9, 0, 0, DateTimeKind.Utc);
        var period = new CalcSubjectPeriod(5, 202602);
        period.RecordRun(100, 3, 3, null, now);

        // Відкритий місяць повертати нічого.
        Assert.Throws<InvalidOperationException>(() => period.Reopen(7, now, "причина"));

        period.Approve(8, now);
        Assert.Throws<ArgumentException>(() => period.Reopen(7, now, " "));
        Assert.True(period.IsApproved);

        period.Reopen(7, now.AddDays(1), "Виправлення PI");

        Assert.Equal(CalcSubjectPeriodStatus.Open, period.Status);
        Assert.Null(period.ApprovedAt);
        Assert.Null(period.ApprovedByUserId);
        Assert.Equal((7, now.AddDays(1), "Виправлення PI"), (period.ReopenedByUserId, period.ReopenedAt, period.ReopenReason));

        // Після повернення місяць знову рахується й погоджується.
        period.RecordRun(101, 4, 4, null, now.AddDays(2));
        period.Approve(8, now.AddDays(3));
        Assert.True(period.IsApproved);
    }

    private static StreamBindingProject Project(int id, string code, int year, string zone = "Asia/Atyrau")
        => new(id, code, new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), zone, Enforced: false);
}
