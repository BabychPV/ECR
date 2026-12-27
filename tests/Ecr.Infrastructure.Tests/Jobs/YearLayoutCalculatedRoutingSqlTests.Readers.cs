// tests/Ecr.Infrastructure.Tests/Jobs/YearLayoutCalculatedRoutingSqlTests.Readers.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

public sealed partial class YearLayoutCalculatedRoutingSqlTests
{
    /// <summary>
    /// I18: a number is calculated in the month that keeps it. Each month reads the one before, and the year reads September: a change wakes the month that
    /// writes the next number and no other.
    /// </summary>
    [Theory]
    [InlineData(3, new[] { 4 })]
    [InlineData(9, new[] { 1, 10 })]
    [InlineData(12, new int[0])]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "I18")]
    public async Task A_changed_month_of_a_chain_wakes_the_month_that_writes_the_next_number(int month, int[] expected)
    {
        var world = await ChainAsync();
        await using var db = world.Builder.CreateContext();
        var (fanOut, _) = FanOut(db, world);

        var readers = await fanOut.FindReadersAsync(
            world.Doc.DocumentId, Key(month), [(world.Doc.TableDefId, world.CalcMonth[month])], onlyEarlierReaders: false, hops: 0,
            CancellationToken.None);

        Assert.Equal(expected.Select(Period), readers.Select(r => r.Reader.Value).Order());
    }

    /// <summary>The input of the year is read by the first month only, though every month depends on it in the end.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "I18")]
    public async Task An_edit_at_the_start_of_the_chain_reaches_every_month_and_the_year()
    {
        var world = await ChainAsync();
        await SeedInputsAsync(world);
        for (var m = 1; m <= 12; m++)
        {
            await SetCellAsync(world, m, world.CalcMonth[m], -1m, calculated: true);
        }

        await SetCellAsync(world, Anchor, world.Total, -1m, calculated: true);

        await using var db = world.Builder.CreateContext();
        var (fanOut, router) = FanOut(db, world);
        var store = new MonthRoutedCellStore(new NormalizedCellStore(db), router, world.Metadata, db);
        await new FormulaRecalculationJob(Formulas(db, world, store, router), db, fanOut, Periods(world)).ExecuteAsync(
            new FormulaRecalculationRequest(
                world.Doc.TableInstanceId, Period(Anchor), [new DirtyCell(world.Doc.RowIds[0], world.Doc.ColumnDefIds[1])]),
            new CapturingJobProgress(),
            CancellationToken.None);

        // CM1 = 1 * 10, each next one adds its own number.
        var sum = Input;
        for (var m = 1; m <= 12; m++)
        {
            sum += m == 1 ? 0 : m;
            Assert.Equal(sum, await PhysicalAsync(world, m, world.CalcMonth[m]));
        }

        Assert.Equal(await PhysicalAsync(world, 9, world.CalcMonth[9]), await PhysicalAsync(world, Anchor, world.Total));
    }

    private async Task<World> ChainAsync()
    {
        var world = (await ArrangeAsync()) with { Chain = true };
        return world with { Metadata = Metadata(world) };
    }

    private (CrossPeriodFanOut FanOut, MonthColumnRouter Router) FanOut(EcrDbContext db, World world)
    {
        var router = new MonthColumnRouter(db, Flag(false), YearRegistry(world));
        return (
            new CrossPeriodFanOut(
                new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now)),
                Versions(world), Periods(world), Substitute.For<IBackgroundJobScheduler>(), db, router, world.Metadata),
            router);
    }
}
