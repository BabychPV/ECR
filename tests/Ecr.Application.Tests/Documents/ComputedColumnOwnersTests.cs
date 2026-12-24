// tests/Ecr.Application.Tests/Documents/ComputedColumnOwnersTests.cs
using Ecr.Application.Documents.FormulaOverride;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Documents;

/// <summary>
/// fx-one-cell-two-numbers: the mark of a manual value is looked for in the month whose number is shown: for a computed column and for an
/// entered one that a formula writes into. An entered column without a formula has no such mark.
/// </summary>
public sealed class ComputedColumnOwnersTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage2)]
    [Trait("Requirement", "fx-one-cell-two-numbers")]
    public async Task The_mark_is_looked_for_where_the_number_comes_from()
    {
        var builder = new TemplateBuilder { TemplateVersionId = 1 };
        var table = builder.Table(builder.Sheet("Water"), "Main");
        var computed = builder.Column(table, "Computed", CellDataType.Formula);
        var written = builder.Column(table, "Written");
        var entered = builder.Column(table, "Entered");
        var november = new PeriodKey(202611);
        var router = Substitute.For<IMonthColumnRouter>();
        router.Enabled.Returns(true);
        router.ForeignColumnsOfTableAsync(7, table, new PeriodKey(202610), Arg.Any<CancellationToken>()).Returns(
            [new ForeignColumn(computed, november), new ForeignColumn(written, november, WrittenByFormula: true), new ForeignColumn(entered, november)]);

        var owners = await ComputedColumnOwners.ForAsync(router, 7, table, new PeriodKey(202610), CancellationToken.None);

        Assert.Equal([(computed.Id, 202611), (written.Id, 202611)], owners.Select(o => (o.Key, o.Value)).Order());
    }
}
