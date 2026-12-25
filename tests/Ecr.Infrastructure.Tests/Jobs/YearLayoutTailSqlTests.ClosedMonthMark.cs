// tests/Ecr.Infrastructure.Tests/Jobs/YearLayoutTailSqlTests.ClosedMonthMark.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

// "Recalculated after input closed": what happened (a number of the closed month itself, or only the total of the year kept in it), and in which
// month. The real job with the real formulas over a document of a year; the card is the one the page of the document reads.
public sealed partial class YearLayoutTailSqlTests
{
    /// <summary>
    /// D31: the marks of closed months other than the first one are written, but the page of a year (it stands on its first month) does not get
    /// them. The page of the month itself does.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "recalc-window")]
    public async Task Closed_March_recalculated_is_marked_on_its_own_page_and_on_the_page_of_the_year()
    {
        var world = await ArrangeAsync();
        try
        {
            await IncludeSheetAsync(world);
            await SeedInputsAsync(world);
            await RunJobAsync(world, periodKey: null, year: Year, States(closed: []), audit: true);

            // Only a number of March is out of date; the total of the year stays as it is.
            await SetCellAsync(world, 3, world.CalcMonth[3], -3m, calculated: true);
            await ActivateAsync(world);
            await CloseAsync(world, 3);
            await RunJobAsync(world, periodKey: null, year: Year, States(closed: [3]), audit: true);

            Assert.Equal(3 * Input, await PhysicalAsync(world, 3, world.CalcMonth[3]));
            Assert.Equal(1, await SheetLogAsync(world, 3, RecalculationSkips.AuditRecalculatedAfterInputClosed));
            Assert.Equal(0, await SheetLogAsync(world, Anchor, RecalculationSkips.AuditRecalculatedAfterInputClosed));

            Assert.Contains(await CardSheetsAsync(world, 3), s => s.RecalculatedAfterInputClosed);
            Assert.Contains(
                Period(3).ToString(CultureInfo.InvariantCulture),
                JsonSerializer.Serialize(await CardSheetsAsync(world, Anchor)),
                StringComparison.Ordinal);
        }
        finally
        {
            await CleanupAsync(world);
        }
    }

    /// <summary>
    /// Two different things in one log: February has a number of its own changed; January only the total of the year that is kept in it, because of
    /// the month the job was started for.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "recalc-window")]
    public async Task The_log_tells_a_changed_number_of_the_closed_month_from_a_changed_total_of_the_year()
    {
        var world = await ArrangeAsync();
        try
        {
            await SeedInputsAsync(world);
            await RunJobAsync(world, periodKey: null, year: Year, States(closed: []), audit: true);

            await SetCellAsync(world, Anchor, world.Total, 0m, calculated: true);
            await SetCellAsync(world, 2, world.CalcMonth[2], -2m, calculated: true);
            await ActivateAsync(world);
            await CloseAsync(world, Anchor);
            await CloseAsync(world, 2);
            await RunJobAsync(world, periodKey: null, year: Year, States(closed: [Anchor, 2]), audit: true);

            Assert.Equal("month", await InputClosedDetailAsync(world, 2, "$.kind"));
            Assert.Equal("yearTotal", await InputClosedDetailAsync(world, Anchor, "$.kind"));

            // A run of the whole year has no single month as its cause, and says none; the run of the night is the same request.
            Assert.Null(await InputClosedDetailAsync(world, Anchor, "$.causePeriodKey"));
        }
        finally
        {
            await CleanupAsync(world);
        }
    }

    /// <summary>An edit of September moves the total of the year kept in the closed January: the log names September.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "recalc-window")]
    public async Task An_edit_of_September_that_moves_only_the_total_kept_in_the_closed_January_is_named_as_its_cause()
    {
        var world = await ArrangeAsync();
        try
        {
            await PrepareFanOutAsync(world);
            await ActivateAsync(world);
            await RunFanOutAsync(world, States(closed: [Anchor]), audit: true);

            Assert.Equal(11m * Input, await PhysicalAsync(world, Anchor, world.Total));
            Assert.Equal("yearTotal", await InputClosedDetailAsync(world, Anchor, "$.kind"));
            Assert.Equal(Period(9).ToString(CultureInfo.InvariantCulture), await InputClosedDetailAsync(world, Anchor, "$.causePeriodKey"));
        }
        finally
        {
            await CleanupAsync(world);
        }
    }

    /// <summary>The closed month recalculated by itself: only its figure of the year was out of date. No other month is blamed for it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "recalc-window")]
    public async Task The_closed_January_recalculated_by_itself_names_no_month_as_the_cause()
    {
        var world = await ArrangeAsync();
        try
        {
            await SeedInputsAsync(world);
            await RunJobAsync(world, periodKey: null, year: Year, States(closed: []), audit: true);
            await SetCellAsync(world, Anchor, world.Total, 0m, calculated: true);
            await ActivateAsync(world);
            await CloseAsync(world, Anchor);
            await RunJobAsync(world, periodKey: Period(Anchor), year: null, States(closed: [Anchor]), audit: true);

            Assert.Equal("yearTotal", await InputClosedDetailAsync(world, Anchor, "$.kind"));
            Assert.Null(await InputClosedDetailAsync(world, Anchor, "$.causePeriodKey"));
        }
        finally
        {
            await CleanupAsync(world);
        }
    }

    /// <summary>A number of the month itself is a changed column of this very month, not of any month (a copy of a sheet keeps them all).</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "recalc-window")]
    public async Task Only_a_column_of_the_closed_month_itself_is_a_number_of_that_month()
    {
        var world = await ArrangeAsync();
        try
        {
            await using var db = world.Builder.CreateContext();
            foreach (var (column, onlyYear) in new[] { (world.CalcMonth[2], false), (world.CalcMonth[5], true), (world.Total, true) })
            {
                var scope = Assert.Single(await SubmittedSheetRecalcLog.InputClosedScopesAsync(
                    db, world.Doc.DocumentId, Period(2), [(world.Doc.TableDefId, column)], CancellationToken.None));
                Assert.Equal(onlyYear, scope.OnlyYearTotal);
            }
        }
        finally
        {
            await CleanupAsync(world);
        }
    }

    /// <summary>
    /// Every sheet of the month of the card is submitted: another closed month of the year may still be a draft, so the marks are read, in one command.
    /// Before the marks of all months there was none in this one case.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "recalc-window")]
    public async Task The_card_of_a_submitted_month_still_shows_the_mark_of_another_month_with_one_command()
    {
        var world = await ArrangeAsync();
        try
        {
            await IncludeSheetAsync(world);
            await SeedInputsAsync(world);
            await RunJobAsync(world, periodKey: null, year: Year, States(closed: []), audit: true);
            await SetCellAsync(world, 3, world.CalcMonth[3], -3m, calculated: true);
            await ActivateAsync(world);
            await CloseAsync(world, 3);
            await RunJobAsync(world, periodKey: null, year: Year, States(closed: [3]), audit: true);
            await using (var db = world.Builder.CreateContext())
            {
                var state = new ApprovalState(world.Doc.DocumentId, world.Doc.SheetDefId, Period(Anchor));
                state.Submit(userId: 5, DateTime.UtcNow);
                db.ApprovalStates.Add(state);
                await db.SaveChangesAsync();
            }

            Assert.Equal(1, (await CardCommandsAsync(world)).Marks);
            var mark = Assert.Single(Assert.Single(await CardSheetsAsync(world, Anchor), s => s.InputClosedMarks is not null).InputClosedMarks!);
            Assert.Equal(new InputClosedMark(Period(3), InputClosedMark.MonthKind, null), mark);
        }
        finally
        {
            await CleanupAsync(world);
        }
    }

    /// <summary>The number of commands of the card does not grow with the marks.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "recalc-window")]
    public async Task The_card_reads_the_marks_of_all_months_in_one_command()
    {
        var world = await ArrangeAsync();
        try
        {
            await IncludeSheetAsync(world);
            await SeedInputsAsync(world);
            var (without, _) = await CardCommandsAsync(world);

            await RunJobAsync(world, periodKey: null, year: Year, States(closed: []), audit: true);
            foreach (var month in new[] { 2, 3, 4, 5 })
            {
                await SetCellAsync(world, month, world.CalcMonth[month], -month, calculated: true);
                await CloseAsync(world, month);
            }

            await ActivateAsync(world);
            await RunJobAsync(world, periodKey: null, year: Year, States(closed: [2, 3, 4, 5]), audit: true);
            var (with, marks) = await CardCommandsAsync(world);

            Assert.True(with == without && marks == 1, $"commands of the card: {without} without marks, {with} with them, of which {marks} read the marks");
        }
        finally
        {
            await CleanupAsync(world);
        }
    }

    /// <summary>The card shows the sheets the document includes; the builder writes no such line.</summary>
    private static async Task IncludeSheetAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        db.DocumentSheets.Add(new Ecr.Domain.Entities.Documents.DocumentSheet(world.Doc.DocumentId, world.Doc.SheetDefId));
        await db.SaveChangesAsync();
    }

    private async Task<(int All, int Marks)> CardCommandsAsync(World world)
    {
        var commands = new CommandRecorder();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(commands).Options);
        _ = await new DocumentStore(db).FindAsync(world.Doc.DocumentId, new PeriodKeyFilter(Period(Anchor)), CancellationToken.None);

        return (commands.Matching(string.Empty).Count, commands.Matching("causePeriodKey").Count);
    }

    private static async Task<IReadOnlyList<DocumentSheetState>> CardSheetsAsync(World world, int month)
    {
        await using var db = world.Builder.CreateContext();
        var card = await new DocumentStore(db).FindAsync(world.Doc.DocumentId, new PeriodKeyFilter(Period(month)), CancellationToken.None);

        return card!.Sheets!;
    }

    private async Task<string?> InputClosedDetailAsync(World world, int month, string path)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT TOP (1) JSON_VALUE(NewJson, @p) FROM aud.StructureChange WHERE EntityType = @t AND Operation = @o AND CorrelationId = @c ORDER BY ChangedAt DESC";
        command.Parameters.AddWithValue("@p", path);
        command.Parameters.AddWithValue("@t", RecalculationSkips.AuditEntityType);
        command.Parameters.AddWithValue("@o", RecalculationSkips.AuditRecalculatedAfterInputClosed);
        command.Parameters.AddWithValue("@c", RecalculationSkips.AuditCorrelation(world.Doc.DocumentId, world.Doc.SheetDefId, Period(month)));

        return await command.ExecuteScalarAsync() as string;
    }
}
