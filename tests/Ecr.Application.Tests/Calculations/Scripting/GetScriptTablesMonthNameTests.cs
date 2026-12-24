// tests/Ecr.Application.Tests/Calculations/Scripting/GetScriptTablesMonthNameTests.cs
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations.Scripting;

/// <summary>The name a script reads a month column under is told by the server, by the configured pattern and the links.</summary>
public sealed class GetScriptTablesMonthNameTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    public async Task The_month_name_follows_the_configured_pattern_and_the_links()
    {
        var methodologies = Substitute.For<IMethodologyStore>();
        var units = Substitute.For<IUnitCatalog>();
        var access = Substitute.For<IAccessDecisionService>();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(GetScriptTablesHandler.Permission).Build());
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);
        var live = new LiveTable(
            1, "TPL", 1, 10, "T1",
            [
                new LiveColumn(101, "Hours_P1", CellDataType.Decimal, true, 1, null),
                new LiveColumn(102, "Hours_M02", CellDataType.Decimal, true, 2, null),
                new LiveColumn(103, "Flow_P3", CellDataType.Decimal, true, 3, null),
                new LiveColumn(104, "Rate_P4", CellDataType.Decimal, false, null, null),
            ],
            ["Volume"])
        {
            MonthLinks = [new MonthLink("Volume", 3, 103)],
        };
        methodologies.FindLiveTablesByCodeAsync("T1", null, Arg.Any<CancellationToken>()).Returns([live]);
        var handler = new GetScriptTablesHandler(methodologies, units, access, user, MonthColumnCodes.From("{code}_P{month}"));

        var result = await handler.HandleAsync("T1", CancellationToken.None);

        // Hours_P1 follows the pattern; Hours_M02 does not; the linked column is offered by its alias; the last one is not a month.
        Assert.Equal(["Hours", null, null, null], result.Single().Columns.Select(c => c.MonthName));
    }
}
