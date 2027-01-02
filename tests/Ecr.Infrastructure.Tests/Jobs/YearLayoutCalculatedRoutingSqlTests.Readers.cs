// tests/Ecr.Infrastructure.Tests/Jobs/YearLayoutCalculatedRoutingSqlTests.Readers.cs
using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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

    /// <summary>
    /// F441: a new document of the year. Nobody has opened a month but the first, so the others have no tables; the first number typed calculates them all.
    /// </summary>
    /// <remarks>Without the repair the months after the first are no readers: they stayed empty, without a mark.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F441")]
    public async Task The_first_number_of_a_document_calculates_the_months_nobody_has_opened()
    {
        var world = await ChainAsync(doubled: true);
        await NeverOpenedAsync(world);
        await SetCellAsync(world, Anchor, world.Doc.ColumnDefIds[1], Input);
        await SetCellAsync(world, Anchor, world.Doc.MonthColumnDefIds[0], 1m);

        await RunEditOfAnchorAsync(world);

        // Each month is twice the one before.
        for (var (m, expected) = (1, Input); m <= 12; m++, expected *= 2)
        {
            Assert.Equal(expected, await CalculatedAsync(world, m, world.CalcMonth[m]));
        }
    }

    /// <summary>F441: a month that is not open yet is not created by a number of another month.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F441")]
    public async Task A_month_that_is_not_open_yet_gets_no_tables()
    {
        var world = await ChainAsync(doubled: true);
        await NeverOpenedAsync(world);
        await SetCellAsync(world, Anchor, world.Doc.ColumnDefIds[1], Input);
        await SetCellAsync(world, Anchor, world.Doc.MonthColumnDefIds[0], 1m);

        await RunEditOfAnchorAsync(world, awaitingOpenMonth: 3);

        Assert.NotNull(await CalculatedAsync(world, 2, world.CalcMonth[2]));
        await using var db = world.Builder.CreateContext();
        Assert.False(await db.TableInstances.AnyAsync(t => t.DocumentId == world.Doc.DocumentId && t.PeriodKeyValue == Period(3)));
    }

    /// <summary>
    /// F441: the months are created once. The next number costs the commands it costs in a document whose months people have opened themselves.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F441")]
    public async Task The_next_number_costs_what_it_costs_in_a_document_with_opened_months()
    {
        var counts = new List<(int First, int Next)>();
        foreach (var neverOpened in new[] { false, true })
        {
            var world = await ChainAsync(doubled: true);
            if (neverOpened)
            {
                await NeverOpenedAsync(world);
            }

            await SetCellAsync(world, Anchor, world.Doc.MonthColumnDefIds[0], 1m);
            await SetCellAsync(world, Anchor, world.Doc.ColumnDefIds[1], Input);
            var first = await RunEditOfAnchorAsync(world);
            await SetCellAsync(world, Anchor, world.Doc.ColumnDefIds[1], Input + 1);
            counts.Add((first, await RunEditOfAnchorAsync(world)));
            Assert.Equal((Input + 1) * 2048, await CalculatedAsync(world, 12, world.CalcMonth[12]));
        }

        var text = string.Join("; ", counts);
        Assert.True(counts[0].Next > 0, text);
        Assert.True(counts[1].Next <= counts[0].Next, $"commands of the first and the next number, opened months; months nobody has opened: {text}");
    }

    private async Task<int> RunEditOfAnchorAsync(World world, int? awaitingOpenMonth = null)
    {
        var commands = new CountedCommands();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(commands).Options);
        var router = new MonthColumnRouter(db, Flag(false), YearRegistry(world));
        var periods = Periods(world, awaitingOpenMonth);
        var rows = new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now), monthRouter: router);
        var fanOut = new CrossPeriodFanOut(rows, Versions(world), periods, Substitute.For<IBackgroundJobScheduler>(), db, router, world.Metadata);
        var store = new MonthRoutedCellStore(new NormalizedCellStore(db), router, world.Metadata, db);
        await new FormulaRecalculationJob(Formulas(db, world, store, router), db, fanOut, periods).ExecuteAsync(
            new FormulaRecalculationRequest(
                world.Doc.TableInstanceId, Period(Anchor), [new DirtyCell(world.Doc.RowIds[0], world.Doc.ColumnDefIds[1])]),
            new CapturingJobProgress(),
            CancellationToken.None);
        return commands.Count;
    }

    private sealed class CountedCommands : DbCommandInterceptor
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>The document as nobody has opened a month of it but the first.</summary>
    private async Task NeverOpenedAsync(World world)
    {
        // The tables of a month are created from the sheets of the document and the version of its project, as in a real one.
        await using (var db = world.Builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(world.Doc.DocumentId, world.Doc.SheetDefId));
            if (!await db.ProjectTemplateVersions.AnyAsync(v => v.ProjectId == world.Doc.ProjectId))
            {
                db.ProjectTemplateVersions.Add(
                    new ProjectTemplateVersion(world.Doc.ProjectId, world.Doc.TemplateId, Period(Anchor), world.Doc.TemplateVersionId));
            }

            await db.SaveChangesAsync();
        }

        foreach (var table in new[] { "doc.CellValue", "doc.TableRow", "doc.TableInstance" })
        {
            var ofDocument = table switch
            {
                "doc.CellValue" => $"TableRowId IN ({string.Join(", ", world.Others.Values.SelectMany(o => o.RowIds))})",
                "doc.TableRow" => $"TableInstanceId IN ({string.Join(", ", world.Others.Values.Select(o => o.TableInstanceId))})",
                _ => $"DocumentId = {world.Doc.DocumentId}",
            };
            await ExecuteAsync($"DELETE FROM {table} WHERE PeriodKey BETWEEN {Period(2)} AND {Period(12)} AND {ofDocument}");
        }
    }

    /// <summary>The number of a column in a month, whichever row it was given when the month was created.</summary>
    private static async Task<decimal?> CalculatedAsync(World world, int month, int columnDefId)
    {
        await using var db = world.Builder.CreateContext();
        return await db.Database.SqlQuery<decimal?>($"""
            SELECT v.ValueNumeric AS Value
              FROM doc.CellValue AS v
              JOIN doc.TableRow AS r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE v.PeriodKey = {Period(month)} AND v.ColumnDefId = {columnDefId} AND i.DocumentId = {world.Doc.DocumentId}
            """).SingleOrDefaultAsync();
    }

    private async Task<World> ChainAsync(bool doubled = false)
    {
        var world = (await ArrangeAsync()) with { Chain = true, Doubled = doubled };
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
