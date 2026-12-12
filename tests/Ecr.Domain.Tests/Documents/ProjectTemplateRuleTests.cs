// tests/Ecr.Domain.Tests/Documents/ProjectTemplateRuleTests.cs
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;
using Xunit;

namespace Ecr.Domain.Tests.Documents;

/// <summary>
/// ✎ project-window (етап 2, план §5.2 пп. 2, 7): правило шаблону в проєкті — типове при приєднанні, валідація (вікно шаблону
/// не ширше за проєкт, політика лише для помісячного), межа ручного повторного відкриття — кінець вікна проєкту.
/// </summary>
public sealed class ProjectTemplateRuleTests
{
    private static readonly DateTime Now = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WindowEnd = new(2027, 2, 14, 19, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true, PeriodKind.Monthly, ProjectTemplateRuleKind.WholeWindowYearData)]
    [InlineData(false, PeriodKind.Monthly, ProjectTemplateRuleKind.Inherit)]
    [InlineData(true, PeriodKind.Quarterly, ProjectTemplateRuleKind.Inherit)]
    [InlineData(true, PeriodKind.Yearly, ProjectTemplateRuleKind.Inherit)]
    public void Прапорець_шаблону_лише_типове_правило_як_у_PW01(bool flag, PeriodKind kind, ProjectTemplateRuleKind expected)
        => Assert.Equal(expected, ProjectTemplate.DefaultRuleKind(flag, kind));

    [Fact]
    public void Приєднання_до_місячного_проєкту_бере_правило_з_прапорця()
    {
        var project = Project(PeriodKind.Monthly);
        project.AttachTemplate(7, 70, templateYearEditWindow: true);
        Assert.Equal(ProjectTemplateRuleKind.WholeWindowYearData, Assert.Single(project.Templates).RuleKind);
    }

    [Theory]
    [InlineData(null, 45)]
    [InlineData(0, 45)]
    [InlineData(45, 45)]
    [InlineData(30, 45)]
    public void Вікно_шаблону_вужче_або_рівне_проєкту_приймається(int? own, int project)
    {
        var pt = new ProjectTemplate(1, 7, 70);
        pt.SetRule(ProjectTemplateRuleKind.WholeWindowAll, null, own, null, project);
        Assert.Equal(own, pt.WindowOffsetDays);
    }

    [Theory]
    [InlineData(46, 45)]
    [InlineData(400, 180)]
    [InlineData(-1, 45)]
    public void Вікно_шаблону_ширше_за_проєкт_відмовлено(int own, int project)
    {
        var pt = new ProjectTemplate(1, 7, 70);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => pt.SetRule(ProjectTemplateRuleKind.WholeWindowAll, null, own, null, project));
        Assert.Equal(ProjectTemplateRuleKind.Inherit, pt.RuleKind);
    }

    [Fact]
    public void Політика_лише_для_помісячного_і_обовязкова_для_нього()
    {
        var pt = new ProjectTemplate(1, 7, 70);
        Assert.Throws<ArgumentException>(() => pt.SetRule(ProjectTemplateRuleKind.Monthly, null, null, null, 45));
        Assert.Throws<ArgumentException>(() => pt.SetRule(ProjectTemplateRuleKind.WholeWindowAll, 3, null, null, 45));

        pt.SetRule(ProjectTemplateRuleKind.Monthly, 3, 10, null, 45);
        Assert.Equal((ProjectTemplateRuleKind.Monthly, (int?)3, (int?)10), (pt.RuleKind, pt.PeriodPolicyId, pt.WindowOffsetDays));
    }

    [Fact]
    public void Клон_копіює_правило_джерела()
    {
        var source = new ProjectTemplate(1, 7, 70);
        source.SetRule(ProjectTemplateRuleKind.Monthly, 3, 10, true, 45);
        var clone = new ProjectTemplate(2, 7, 70);
        clone.CopyRuleFrom(source);
        Assert.Equal(
            (source.RuleKind, source.PeriodPolicyId, source.WindowOffsetDays, source.YearEndAutoReopen),
            (clone.RuleKind, clone.PeriodPolicyId, clone.WindowOffsetDays, clone.YearEndAutoReopen));
    }

    [Fact]
    public void Повторне_відкриття_періоду_не_далі_кінця_вікна_проєкту()
    {
        ClosedJanuary().Reopen(WindowEnd, "до кінця вікна", Now, WindowEnd);

        var ex = Assert.Throws<DomainException>(
            () => ClosedJanuary().Reopen(WindowEnd.AddSeconds(1), "після вікна", Now, WindowEnd));
        Assert.Equal("ECR-PRD-0422", ex.ErrorCode);
        Assert.Equal("err.ECR-PRD-0422.reopenUntilAfterWindow", ex.Details!["messageKey"]);

        // Без межі (null) — як доти.
        ClosedJanuary().Reopen(WindowEnd.AddYears(1), "без межі", Now);
    }

    [Fact]
    public void Виняток_документа_не_далі_кінця_вікна_проєкту()
    {
        _ = DocumentPeriodReopen.Open(1, 202601, WindowEnd, "до кінця вікна", 5, Now, WindowEnd);

        var ex = Assert.Throws<DomainException>(
            () => DocumentPeriodReopen.Open(1, 202601, WindowEnd.AddSeconds(1), "після вікна", 5, Now, WindowEnd));
        Assert.Equal("err.ECR-PRD-0422.reopenUntilAfterWindow", ex.Details!["messageKey"]);
    }

    private static Period ClosedJanuary()
    {
        var period = new Period(1, new PeriodKey(202601), 1, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31));
        period.TransitionTo(PeriodState.Open, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        period.TransitionTo(PeriodState.Grace, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        period.TransitionTo(PeriodState.Closed, Now);
        return period;
    }

    private static Project Project(PeriodKind kind)
        => new(
            EcrCode.Create("PW_RULE"),
            new LocalizedText(new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = "Rule" }),
            new DateOnly(2026, 1, 1),
            new DateOnly(2026, 12, 31),
            70,
            kind,
            1,
            "Asia/Atyrau");
}
