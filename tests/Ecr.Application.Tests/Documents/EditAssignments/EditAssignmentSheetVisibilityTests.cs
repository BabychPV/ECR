// tests/Ecr.Application.Tests/Documents/EditAssignments/EditAssignmentSheetVisibilityTests.cs
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Documents.EditAssignments;

/// <summary>
/// integ-owner-flow: аркуш передачі МІСЯЦЯ видимий виконавцеві в періоді передачі (його надання — надання періоду), і лише там;
/// заборона й відсутність прав діють як доти — з періодом і без.
/// </summary>
/// <remarks>
/// ⛔ Мутація: у <c>EditAssignmentAccess.CanReadSheetIn</c> ігнорувати <c>periodKey</c> — червоніє
/// <see cref="Аркуш_передачі_місяця_видимий_виконавцеві_лише_у_періоді_передачі"/>; відкривати період без перевірки (повертати
/// <c>true</c> для заданого періоду) — червоніють <see cref="Заборона_на_аркуш_діє_в_періоді_передачі_як_і_без_нього"/> і
/// <see cref="Без_прав_і_без_надання_аркуш_схований_з_періодом_і_без"/>.
/// </remarks>
public sealed class EditAssignmentSheetVisibilityTests
{
    private const int Project = AccessBuilder.ProjectId;
    private const int Owner = 1;
    private const int Month = 202601;
    private const string Code = "S1";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "integ-owner-flow")]
    public void Аркуш_передачі_місяця_видимий_виконавцеві_лише_у_періоді_передачі()
    {
        var (snapshot, _) = Snapshot();
        var scope = DocumentReadScope.ForParticipant(
            new AccessBuilder { Participant = true }.Build(), Project, snapshot,
            [new ParticipationGrant(GrantLevel.Write, Code, TableCode: null, new PeriodKey(Month), MonthNumber: null)], Owner, documentId: 1);

        Assert.False(scope.CanReadSheetCode(Code));   // межі без періоду надання періоду не знають — причина «передачі немає»
        Assert.True(EditAssignmentAccess.CanReadSheetIn(scope, Code, Month));
        Assert.False(EditAssignmentAccess.CanReadSheetIn(scope, Code, 202602));
        Assert.False(EditAssignmentAccess.CanReadSheetIn(scope, "OTHER", Month));
        Assert.False(EditAssignmentAccess.CanReadSheetIn(scope, Code, periodKey: null));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "integ-owner-flow")]
    public void Надання_без_періоду_видиме_з_періодом_і_без()
    {
        var (snapshot, _) = Snapshot();
        var scope = DocumentReadScope.ForParticipant(
            new AccessBuilder { Participant = true }.Build(), Project, snapshot,
            [new ParticipationGrant(GrantLevel.Write, Code, TableCode: null, Period: null, MonthNumber: null)], Owner, documentId: 1);

        Assert.True(EditAssignmentAccess.CanReadSheetIn(scope, Code, periodKey: null));
        Assert.True(EditAssignmentAccess.CanReadSheetIn(scope, Code, Month));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "integ-owner-flow")]
    public void Заборона_на_аркуш_діє_в_періоді_передачі_як_і_без_нього()
    {
        var (snapshot, sheetId) = Snapshot();
        var denied = new AccessBuilder { Participant = true }
            .Grant(ResourceKind.Project, Project, GrantLevel.Write)
            .Deny(ResourceKind.Sheet, sheetId)
            .Build();
        var scope = DocumentReadScope.ForParticipant(
            denied, Project, snapshot,
            [new ParticipationGrant(GrantLevel.Write, Code, TableCode: null, new PeriodKey(Month), MonthNumber: null)], Owner, documentId: 1);

        Assert.False(EditAssignmentAccess.CanReadSheetIn(scope, Code, periodKey: null));
        Assert.False(EditAssignmentAccess.CanReadSheetIn(scope, Code, Month));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", "integ-owner-flow")]
    public void Без_прав_і_без_надання_аркуш_схований_з_періодом_і_без()
    {
        var (snapshot, _) = Snapshot();
        var scope = DocumentReadScope.For(new AccessBuilder().Build(), Project, snapshot, Owner, documentId: 1);

        Assert.False(EditAssignmentAccess.CanReadSheetIn(scope, Code, periodKey: null));
        Assert.False(EditAssignmentAccess.CanReadSheetIn(scope, Code, Month));

        // Читач з Read на проєкт: однаково з періодом і без (поведінка без періоду не змінилась).
        var reader = DocumentReadScope.For(
            new AccessBuilder().Grant(ResourceKind.Project, Project, GrantLevel.Read).Build(), Project, snapshot, Owner, documentId: 1);
        Assert.Equal(reader.CanReadSheetCode(Code), EditAssignmentAccess.CanReadSheetIn(reader, Code, periodKey: null));
        Assert.Equal(reader.CanReadSheetCode(Code), EditAssignmentAccess.CanReadSheetIn(reader, Code, Month));
    }

    private static (Ecr.Domain.Entities.Configuration.TemplateVersionSnapshot Snapshot, int SheetId) Snapshot()
    {
        var builder = new TemplateBuilder { TemplateVersionId = 31, NextId = 3100 };
        var sheet = builder.Sheet(Code);
        return (builder.Build(), sheet.Id);
    }
}
