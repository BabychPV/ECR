// tests/Ecr.Infrastructure.Tests/Jobs/ChangedColumnsBigJournalTests.cs
using Ecr.Application.Documents;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>What a month changed after a run is asked of the journal of that month, whatever other documents wrote since.</summary>
/// <remarks>
/// Asked in the transaction that switches the runs. Without the index the journal of all documents since the run was read: 550 pages for three
/// edits beside 50,000 entries of others, 2,200 beside 200,000. With the index alone every entry of the month is looked up for its column:
/// 75,000 pages for 24,000 entries the run wrote itself.
/// Everything the tests add to the journal is rolled back: entries can't be deleted, and later tests would read beside them.
/// </remarks>
[Collection(SqlServerLargeCollection.Name)]
[Trait(TestCategories.Stage, TestCategories.Stage7)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "F214")]
public sealed class ChangedColumnsBigJournalTests(SqlServerFixture sql)
    : IClassFixture<SqlServerFixture>
{
    private const int Month = 202601;
    private static readonly DateTime RunAt = new(2026, 9, 10, 12, 0, 0, DateTimeKind.Utc);
    private static int _cases;

    /// <summary>
    /// A document of its own for each case, and the next number for "other documents". Entries that are rolled back stay in the index until the
    /// server cleans up: 24,000 of them under the same document cost the next case 190 pages more.
    /// </summary>
    private readonly long _document = 9_140_000_000 + (10L * Interlocked.Increment(ref _cases));

    /// <summary>MUTATION: without the index named - the first is red; with the index for any number of entries - the second.</summary>
    [Theory]
    [InlineData(0, 200)]
    [InlineData(24_000, 1_500)]
    public async Task The_changes_of_a_month_do_not_cost_the_journal_of_everybody(int writtenByRun, long allowed)
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await AddAsync(db, _document, 24_000, 11, CellChangeOrigins.Recalculation, RunAt.AddDays(-4), stepSeconds: 5);
        await AddAsync(db, _document, writtenByRun, 12, CellChangeOrigins.Recalculation, RunAt.AddMinutes(-10));
        var seen = await LastAsync(db);
        await AddAsync(db, _document, 3, 13, CellChangeOrigins.UserEdit, RunAt.AddDays(20));
        await AddAsync(db, _document + 1, 50_000, 14, CellChangeOrigins.UserEdit, RunAt.AddMinutes(5), stepSeconds: 50);
        await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS aud.CellChange;");

        // The first call compiles the plan, the second one is the price.
        await AskAsync(db, seen, seen);
        var before = await PagesAsync(db);
        var columns = await AskAsync(db, seen, seen);
        var pages = await PagesAsync(db) - before;

        Assert.Equal([13], columns);
        Assert.True(pages <= allowed, $"{pages} pages");
    }

    /// <summary>
    /// Three edits soon after the run, then other documents for a month, then a calculation that writes many entries at once: the edits are few and the
    /// written cells lie together, so neither makes the journal between them be read.
    /// </summary>
    /// <remarks>MUTATION: one count or one pair of times for entered values and computed cells together - red.</remarks>
    [Fact]
    public async Task Edits_long_before_many_written_cells_do_not_cost_what_others_wrote_between()
    {
        await using var db = sql.CreateContext();
        db.Database.SetCommandTimeout(300);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await AddAsync(db, _document, 24_000, 11, CellChangeOrigins.Recalculation, RunAt.AddDays(-4), stepSeconds: 5);
        var seen = await LastAsync(db);
        await AddAsync(db, _document, 3, 13, CellChangeOrigins.UserEdit, RunAt.AddMinutes(1));
        await AddAsync(db, _document + 1, 50_000, 14, CellChangeOrigins.UserEdit, RunAt.AddMinutes(5), stepSeconds: 50);
        await AddAsync(db, _document, 150, 15, CellChangeOrigins.Recalculation, RunAt.AddDays(31));
        await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS aud.CellChange;");

        await AskAsync(db, seen, seen);
        var before = await PagesAsync(db);
        var columns = await AskAsync(db, seen, seen);
        var pages = await PagesAsync(db) - before;

        Assert.Equal([13, 15], columns.Order());
        Assert.True(pages <= 200, $"{pages} pages");
    }

    /// <summary>The same columns whether few entries are looked up or many are read by time.</summary>
    /// <remarks>MUTATION: any of the three conditions left out, or a bound of the times taken from the wrong entries - red.</remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(150)]
    public async Task Only_what_the_run_has_not_seen_counts(int entries)
    {
        await using var db = sql.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await AddAsync(db, _document, entries, 21, CellChangeOrigins.UserEdit, RunAt.AddMinutes(-20)); // seen with the inputs
        var inputs = await LastAsync(db);
        await AddAsync(db, _document, entries, 22, CellChangeOrigins.UserEdit, RunAt.AddMinutes(-15)); // typed while the run calculated
        await AddAsync(db, _document, entries, 23, CellChangeOrigins.Recalculation, RunAt.AddMinutes(-10)); // written by the run
        await AddAsync(db, _document, entries, 24, CellChangeOrigins.Recalculation, RunAt.AddMinutes(-5), CellChangeOrigins.SubmitRecalculationCorrelation);
        await AddAsync(db, _document, entries, 25, CellChangeOrigins.Recalculation, RunAt.AddHours(-3), CellChangeOrigins.SubmitRecalculationCorrelation);
        var seen = await LastAsync(db);
        await AddAsync(db, _document, entries, 26, CellChangeOrigins.CalcError, RunAt.AddHours(2));
        await AddAsync(db, _document, entries, 27, CellChangeOrigins.Import, RunAt.AddDays(3));
        await AddAsync(db, _document, entries, 28, CellChangeOrigins.UserEdit, RunAt.AddHours(-3)); // written later, stamped too long before
        await AddAsync(db, _document + 1, entries, 29, CellChangeOrigins.UserEdit, RunAt.AddHours(2));

        Assert.Equal([22, 24, 26, 27], (await AskAsync(db, seen, inputs)).Order());
    }

    private Task<List<int>> AskAsync(EcrDbContext db, long seen, long inputs)
        => ChangedColumnsOfMonth.ReadAsync(
            db, _document, Month, new(seen, inputs, RunAt.AddHours(-1), RunAt.AddHours(-1), RunAt.AddHours(-1)), CancellationToken.None);

    private static Task<int> AddAsync(
        EcrDbContext db, long document, int entries, int column, string origin, DateTime from, string? correlation = null, int stepSeconds = 0)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange
                   (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, CorrelationId)
            SELECT DATEADD(second, n.N * {stepSeconds}, {from}), {Month}, {document}, n.N, N'R1', {column}, N'1', N'2', 1, {origin}, {correlation}
              FROM (SELECT TOP ({entries}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N
                      FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
            """);

    private static Task<long> LastAsync(EcrDbContext db)
        => db.Database.SqlQuery<long>($"SELECT ISNULL(MAX(Id), 0) AS [Value] FROM aud.CellChange").SingleAsync();

    private static Task<long> PagesAsync(EcrDbContext db)
        => db.Database.SqlQuery<long>($"SELECT logical_reads AS [Value] FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
}
