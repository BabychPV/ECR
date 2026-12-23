// tests/Ecr.Application.Tests/Documents/RowStatusVisibilityTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// ✎ R3 F2 (review MED-3): a reader denied the status column (or a result column of the table) must not learn «inactive /
/// empty status» or the methodology codes from the row inspector — the rule of methodology numbers.
/// </summary>
/// <remarks>
/// Mutations (build OK): drop the <c>CanSee</c> check in <c>GetRowCalculationStatusHandler</c> — «hidden» cases red; do not add
/// the exclusion rule columns in <c>RequiredColumnsAsync</c> — the status column case is red.
/// </remarks>
public sealed class RowStatusVisibilityTests
{
    private const long Document = 96;
    private const long Instance = 570;
    private const int Period = 202601;
    private const int Version = 2;

    [Theory]
    [InlineData("none", true)]
    [InlineData("other", true)]
    [InlineData("status", false)]
    [InlineData("result", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R3-F2-AC8")]
    public async Task Схована_колонка_статусу_чи_результату_ховає_статус_рядка(string denied, bool visible)
    {
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var sheet = template.Sheet("S03");
        var table = template.Table(sheet, "T3_00");
        var status = template.Column(table, "Land_Status", CellDataType.String);
        var result = template.Column(table, "Total", CellDataType.Decimal);
        var other = template.Column(table, "Note", CellDataType.String);
        var snapshot = template.Build();

        var profile = new AccessBuilder { UserId = 9 }
            .Permission(GetRowCalculationStatusHandler.Permission)
            .Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read);
        if (denied != "none")
        {
            profile.Deny(ResourceKind.Column, denied == "status" ? status.Id : denied == "result" ? result.Id : other.Id);
        }

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>()).Returns(profile.Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>()).Returns(EditDecision.Allow());
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), Document, Arg.Any<CancellationToken>())
            .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), AccessBuilder.ProjectId, snapshot));
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var rows = Substitute.For<IRowStore>();
        rows.ResolveTableInstanceAsync(Instance, Arg.Any<CancellationToken>())
            .Returns(new TableInstanceRef(Instance, Document, table.Id, Version, Period));
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs([new ColumnResultBinding(table.Id, result.Id, 7, "Total", "{}", [71])]);
        var exclusion = Substitute.For<IRowExclusion>();
        exclusion.ForVersionsAsync(Version, table.Id, Arg.Any<IReadOnlyCollection<RowExclusionVersion>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<int, RowExclusionRule> { [71] = new StatusRule(status.Id) });
        var statuses = Substitute.For<ICalculationRowStatusStore>();
        statuses.ReadCurrentAsync(Document, Period, Instance, "R1", Arg.Any<CancellationToken>())
            .Returns([new RowStatusRow(Instance, "R1", 7, "SECRET_METHOD", RowCalculationReason.ExcludedInactive, 5)]);

        var dto = await new GetRowCalculationStatusHandler(
                statuses, rows, new RowStatusVisibility(methodologies, exclusion), access, user)
            .HandleAsync(Document, Period, Instance, "R1", CancellationToken.None);

        Assert.Equal(visible ? "NotCalculatedInactive" : null, dto.Status);
        Assert.Equal(visible ? ["SECRET_METHOD"] : [], dto.NotCountedBy.Select(m => m.Code));
        Assert.Empty(dto.CountedBy);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R3-F2-AC9")]
    public async Task Таблиця_без_прив_язок_для_вузького_читача_закрита()
    {
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var table = template.Table(template.Sheet("S03"), "T3_00");
        template.Column(table, "Land_Status", CellDataType.String);
        var scope = DocumentReadScope.For(
            new AccessBuilder { UserId = 9 }.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build(),
            AccessBuilder.ProjectId, template.Build());
        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetColumnResultBindingsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).ReturnsForAnyArgs([]);

        var required = await new RowStatusVisibility(methodologies, Substitute.For<IRowExclusion>())
            .RequiredColumnsAsync(1, [202601], [(Version, table.Id)], CancellationToken.None);

        Assert.True(scope.CanReadTable(table.Id));
        Assert.False(RowStatusVisibility.CanSee(required, scope, table.Id));
    }

    /// <summary>
    /// Fail closed (export of the year): a status line of a table with no entry in the required columns (no bindings) is dropped
    /// for a narrowed reader, one with a readable entry is kept. Mutation: keep the lines of tables absent from the map — red.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait("Requirement", "R3-F2-AC9")]
    public void Фільтр_експорту_закриває_таблицю_без_запису_і_лишає_читабельну()
    {
        var template = new TemplateBuilder { TemplateVersionId = Version };
        var open = template.Table(template.Sheet("S03"), "T3_00");
        var status = template.Column(open, "Land_Status", CellDataType.String);
        var closed = template.Table(template.Sheet("S04"), "T4_00");
        var scope = DocumentReadScope.For(
            new AccessBuilder { UserId = 9 }.Grant(ResourceKind.Project, AccessBuilder.ProjectId, GrantLevel.Read).Build(),
            AccessBuilder.ProjectId, template.Build());
        var required = new Dictionary<int, IReadOnlyCollection<int>> { [open.Id] = new[] { status.Id } };
        RowStatusYearLine Line(int table) => new(202601, table, null, "S", "T", "R1", "M", RowCalculationReason.Counted);

        var kept = RowStatusVisibility.Filter([Line(open.Id), Line(closed.Id)], required, _ => scope);

        Assert.Equal([open.Id], kept.Select(l => l.TableDefId));
    }
    private sealed class StatusRule(int columnDefId) : RowExclusionRule
    {
        public override bool HasActivity => true;

        public override IReadOnlyList<int> ColumnIds => [columnDefId];

        public override RowExclusionOutcome Classify(Func<int, string?> valueOf) => RowExclusionOutcome.ExcludedInactive;
    }
}
