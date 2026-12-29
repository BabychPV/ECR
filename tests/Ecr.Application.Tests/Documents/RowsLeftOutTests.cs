using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>F13: what the person who has added rows is told about the approved periods that do not take them.</summary>
public sealed class RowsLeftOutTests
{
    /// <summary>A project of quarters has no months: the message names the approved quarter.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "F13")]
    [InlineData(PeriodKind.Quarterly, "Q1 2026, Q2 2026")]
    [InlineData(PeriodKind.Monthly, "2026-01, 2026-02")]
    public async Task The_approved_periods_are_named_by_the_kind_of_the_project(PeriodKind kind, string expected)
    {
        var builder = new TemplateBuilder();
        var table = builder.Table(builder.Sheet("S"), "T", TableRowMode.Dynamic);
        var instance = new TableInstanceRef(9, 700, table.Id, 1, 202601);
        var rows = Substitute.For<IRowStore>();
        rows.GetRowIdsAsync(9, Arg.Any<Ecr.Domain.ValueObjects.PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, long> { ["NEW"] = 1 });
        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodKindAsync(700, Arg.Any<CancellationToken>()).Returns(kind);

        var told = await RowsLeftOut.ToldAsync(
            rows, Substitute.For<IAccessDecisionService>(), periods, new AccessBuilder().Build(), instance, table,
            new HashSet<int> { 202601, 202602 }, ["NEW"], "en", CancellationToken.None);

        Assert.Equal((expected, 1), (told?.Months, told?.Rows ?? 0));
    }
}
