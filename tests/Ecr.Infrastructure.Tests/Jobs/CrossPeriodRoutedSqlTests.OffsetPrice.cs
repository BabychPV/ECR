// tests/Ecr.Infrastructure.Tests/Jobs/CrossPeriodRoutedSqlTests.OffsetPrice.cs
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class CrossPeriodRoutedSqlTests
{
    /// <summary>
    /// A formula reads the routed column in a fixed month, and the edit is made on October's page: every month gets the new number, October too. It costs
    /// what a formula that reads the column on its own page costs, and one more pass of October at most.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "offset-reads-column-of-year")]
    public async Task A_formula_of_a_fixed_month_gets_the_edit_in_every_month_for_one_more_pass_at_most()
    {
        var ofOwnPage = await PriceOfEditInOctoberAsync(absolute: false);
        var ofFixedMonth = await PriceOfEditInOctoberAsync(absolute: true);

        output.WriteLine($"An edit of a year of twelve pages, read on the own page: {ofOwnPage}, in a fixed month: {ofFixedMonth}.");
        Assert.True(ofFixedMonth.Commands <= ofOwnPage.Commands * 3 / 2, $"{ofOwnPage} -> {ofFixedMonth}");
    }

    private async Task<ConnectionCost> PriceOfEditInOctoberAsync(bool absolute)
    {
        var world = await ArrangeAsync(absolute: absolute, fullYear: true);
        await SetOwnerValueAsync(world, 7m);
        ConnectionCost price = default;
        await RunJobWithStoreAsync(
            world, [],
            new FormulaRecalculationRequest(
                world.Doc.TableInstanceId, Period(ViewMonth),
                [new DirtyCell(world.Doc.RowIds[0], world.Doc.MonthColumnDefIds[OwnerMonth - 1])]),
            routing: true, cost => price = cost);

        for (var month = 1; month <= 12; month++)
        {
            Assert.Equal(14m, await OutputAsync(world, Period(month)));
        }

        return price;
    }
}
