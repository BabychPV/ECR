using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Whether the numbers of a sheet are up to date is asked of the journal of one document and month, also when that document has a large part of the journal.
/// </summary>
/// <remarks>
/// Without the index named the server found it cheaper to read the journal of all documents once and to keep it for the question: 272,000 pages for one
/// table of one month beside 50,000 entries of others, 31 with the index. It is no matter of old statistics, they are fresh here.
/// Everything the test adds to the journal is rolled back: entries can't be deleted, and later tests would read beside them.
/// </remarks>
[Collection(SqlServerLargeCollection.Name)]
public sealed class CalculationFreshnessBigJournalTests(SqlServerFixture sql)
    : IClassFixture<SqlServerFixture>
{
    /// <summary>Pages of one question for one month: the statement reads about a hundred, most of them not of the journal.</summary>
    private const long AllowedOfMonth = 500;

    /// <summary>Pages of one question for twelve months: about 1,200.</summary>
    private const long AllowedOfYear = 3_000;

    private static readonly DateTime RunAt = new(2026, 9, 10, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>One question about one table of the document.</summary>
    /// <param name="months">How many months are asked at once.</param>
    /// <param name="edited">Whether the table was edited after the run.</param>
    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(12, true)]
    [InlineData(12, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-freshness-big-journal")]
    public async Task The_freshness_of_a_table_does_not_read_the_journal_of_other_documents(int months, bool edited)
    {
        var chain = new TestDocumentBuilder(sql.ConnectionString);
        var document = await chain.BuildAsync();
        var other = await chain.BuildAsync();
        var first = document.PeriodKey.Value;
        for (var month = 1; month < 12; month++)
        {
            await chain.AddPeriodAsync(document, new PeriodKey(first + month));
        }

        await using var db = chain.CreateContext();
        db.Database.SetCommandTimeout(300);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await AddJournalAsync(db, document, first);
        var store = new MethodologyStore(db);
        int[] keys = [.. Enumerable.Range(first, months)];
        int[] tables = [edited ? document.TableDefId : other.TableDefId];

        // The first call compiles the plan, the second one is the price.
        await AskAsync();
        var before = await PagesAsync(db);
        var answer = await AskAsync();
        var pages = await PagesAsync(db) - before;

        Assert.Equal(keys, answer.Keys.Order());
        Assert.All(answer.Values, a => Assert.Equal((RunAt, edited ? RunAt.AddHours(2) : (DateTime?)null), (a.RunStartedAt!.Value, a.LastInputAt)));
        Assert.True(pages <= (months == 1 ? AllowedOfMonth : AllowedOfYear), $"{pages} pages for {months} months");

        async Task<IReadOnlyDictionary<int, CalculationFreshness>> AskAsync()
            => months == 1
                ? new Dictionary<int, CalculationFreshness>
                {
                    [first] = await store.GetCalculationFreshnessAsync(document.DocumentId, first, tables, CancellationToken.None),
                }
                : await store.GetCalculationFreshnessManyAsync(document.DocumentId, keys, tables, CancellationToken.None);
    }

    /// <summary>A run in each month, 48,000 entries of the document written before it and one after it, and 50,000 of other documents.</summary>
    private static Task<int> AddJournalAsync(EcrDbContext db, TestDocument document, int first)
        => db.Database.ExecuteSqlAsync($"""
            DECLARE @n TABLE (N int NOT NULL PRIMARY KEY);
            INSERT INTO @n (N) SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;

            INSERT INTO calc.CalculationRun (ProjectId, PeriodKey, DocumentId, Status, StartedAt, FinishedAt)
            SELECT {document.ProjectId}, {first} + n.N - 1, {document.DocumentId}, {CalculationRun.CurrentStatus}, {RunAt}, {RunAt.AddMinutes(1)}
              FROM @n AS n WHERE n.N <= 12;

            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
            SELECT DATEADD(second, n.N * 15, {RunAt.AddDays(-2)}), {first} + m.N - 1, {document.DocumentId}, n.N, N'R1', {document.ColumnDefIds[0]}, N'1', N'2', 1, N'Recalculation'
              FROM @n AS n CROSS JOIN @n AS m WHERE m.N <= 12;
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
            SELECT {RunAt.AddHours(2)}, {first} + m.N - 1, {document.DocumentId}, 1, N'R1', {document.ColumnDefIds[0]}, N'2', N'3', 1, N'UserEdit'
              FROM @n AS m WHERE m.N <= 12;
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
            SELECT DATEADD(second, n.N, {RunAt.AddMonths(-3)}), {first} + n.N % 12, {document.DocumentId} + 1000000 + d.N, n.N, N'R1', {document.ColumnDefIds[0]}, N'1', N'2', 1, N'UserEdit'
              FROM @n AS n CROSS JOIN @n AS d WHERE n.N <= 2000 AND d.N <= 25;

            UPDATE STATISTICS aud.CellChange;
            """);

    private static Task<long> PagesAsync(EcrDbContext db)
        => db.Database.SqlQuery<long>($"SELECT logical_reads AS [Value] FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
}
