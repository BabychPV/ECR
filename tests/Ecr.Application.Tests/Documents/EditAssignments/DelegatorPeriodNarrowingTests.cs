// tests/Ecr.Application.Tests/Documents/EditAssignments/DelegatorPeriodNarrowingTests.cs
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Errors;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents.EditAssignments;

/// <summary>
/// integ-b47-srv: передавач, чиї права — надання на ОДИН місяць (роль, звужена періодом, D-214), видає передачу саме цього місяця
/// на цей аркуш; інший місяць, інший аркуш і аркуш із забороною йому недоступні. Власник і роль без звуження — як доти.
/// </summary>
/// <remarks>
/// ⛔ Мутація: у <c>EditAssignmentAccess.SheetsBeyondOwnRights</c> замінити <c>CanReadSheetIn(scope, sheet.Code, slice.PeriodKey)</c>
/// на <c>scope.CanReadSheetCode(sheet.Code)</c> — червоніє <see cref="Видача_передачі_місяця_у_межах_власних_прав_передавача_з_наданням_на_цей_місяць"/>;
/// те саме в <c>OwnLevelOver</c> — червоніє <see cref="Власний_рівень_передавача_на_місяць_надання_не_менший_за_Write"/>.
/// </remarks>
public sealed class DelegatorPeriodNarrowingTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Owner = 1;
    private const int Month = 202601;
    private const int OtherMonth = 202602;

    private static EditAssignmentSlice SliceOf(string sheet, int? period)
        => EditAssignmentSlice.Create(sheet, tableCode: null, monthNumber: null, periodKey: period);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "integ-b47-srv")]
    public void Видача_передачі_місяця_у_межах_власних_прав_передавача_з_наданням_на_цей_місяць()
    {
        var (snapshot, _, _) = Snapshot();
        var delegator = NarrowedToMonth(denySheetId: null);

        var check = EditAssignmentAccess.SheetsBeyondOwnRights(delegator, Project, snapshot, SliceOf("S1", Month), Owner);

        Assert.False(check.Exceeds);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "integ-b47-srv")]
    public void Власний_рівень_передавача_на_місяць_надання_не_менший_за_Write()
    {
        var (snapshot, _, _) = Snapshot();
        var delegator = NarrowedToMonth(denySheetId: null);

        var own = EditAssignmentAccess.OwnLevelOver(delegator, Project, snapshot, SliceOf("S1", Month), Owner);

        Assert.True(own >= GrantLevel.Write, $"власний рівень {own}");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "integ-b47-srv")]
    public void Інший_місяць_інший_аркуш_і_аркуш_із_забороною_передавачеві_недоступні()
    {
        var (snapshot, _, s2) = Snapshot();
        var delegator = NarrowedToMonth(denySheetId: s2);

        // Інший місяць.
        Assert.Throws<BusinessRuleException>(
            () => EditAssignmentAccess.SheetsBeyondOwnRights(delegator, Project, snapshot, SliceOf("S1", OtherMonth), Owner));
        Assert.Throws<BusinessRuleException>(
            () => EditAssignmentAccess.OwnLevelOver(delegator, Project, snapshot, SliceOf("S1", OtherMonth), Owner));

        // Аркуш із забороною — у своєму місяці теж.
        Assert.Throws<BusinessRuleException>(
            () => EditAssignmentAccess.SheetsBeyondOwnRights(delegator, Project, snapshot, SliceOf("S2", Month), Owner));
        Assert.Throws<BusinessRuleException>(
            () => EditAssignmentAccess.OwnLevelOver(delegator, Project, snapshot, SliceOf("S2", Month), Owner));

        // Без періоду в зрізі межі роль, звужену періодом, не відкривають.
        Assert.Throws<BusinessRuleException>(
            () => EditAssignmentAccess.SheetsBeyondOwnRights(delegator, Project, snapshot, SliceOf("S1", null), Owner));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Month)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "integ-b47-srv")]
    public void Роль_без_звуження_видає_з_періодом_і_без_як_доти(int? period)
    {
        var (snapshot, _, _) = Snapshot();
        var wide = new AccessBuilder().Grant(ResourceKind.Project, Project, GrantLevel.Write).Build();

        Assert.False(EditAssignmentAccess.SheetsBeyondOwnRights(wide, Project, snapshot, SliceOf("S1", period), Owner).Exceeds);
        Assert.True(EditAssignmentAccess.OwnLevelOver(wide, Project, snapshot, SliceOf("S1", period), Owner) >= GrantLevel.Write);

        // Лише Read — вихід за власні права, як і було.
        var reader = new AccessBuilder().Grant(ResourceKind.Project, Project, GrantLevel.Read).Build();
        Assert.True(EditAssignmentAccess.SheetsBeyondOwnRights(reader, Project, snapshot, SliceOf("S1", period), Owner).Exceeds);
    }

    private static AccessProfile NarrowedToMonth(int? denySheetId)
    {
        var layer = new NarrowedAccess(
            SheetCodes: null, new PeriodKey(Month), new PeriodKey(Month),
            new Dictionary<string, GrantLevel> { [$"{ResourceKind.Project}:{Project}"] = GrantLevel.Write },
            denySheetId is { } id ? new HashSet<string> { $"{ResourceKind.Sheet}:{id}" } : new HashSet<string>(),
            new HashSet<int> { 5 }, new HashSet<string>());
        var baseProfile = new AccessBuilder { UserId = 9 }.Build();

        return new AccessProfile
        {
            OwnerScopedProjectIds = new HashSet<int>(),
            CacheKey = baseProfile.CacheKey,
            UserId = 9,
            SecurityStamp = baseProfile.SecurityStamp,
            Permissions = baseProfile.Permissions,
            Grants = new Dictionary<string, GrantLevel>(),
            Denies = new HashSet<string>(),
            RoleIds = new HashSet<int> { 5 },
            Scoped = new Dictionary<int, ScopedProjectAccess>
            {
                [Project] = new(
                    new Dictionary<string, GrantLevel>(), new HashSet<string>(), new HashSet<int>(), new HashSet<string>())
                {
                    Narrowed = [layer],
                },
            },
        };
    }

    private static (TemplateVersionSnapshot Snapshot, int S1, int S2) Snapshot()
    {
        var builder = new TemplateBuilder { TemplateVersionId = 47, NextId = 4700 };
        var s1 = builder.Sheet("S1");
        builder.Column(builder.Table(s1, "T1"), "C1");
        var s2 = builder.Sheet("S2");
        builder.Column(builder.Table(s2, "T2"), "C2");
        return (builder.Build(), s1.Id, s2.Id);
    }
}
