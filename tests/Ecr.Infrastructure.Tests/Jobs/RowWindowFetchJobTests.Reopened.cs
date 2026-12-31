// tests/Ecr.Infrastructure.Tests/Jobs/RowWindowFetchJobTests.Reopened.cs
using Ecr.Application.Documents.Dto;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>F417: a month that is opened again reads everything the source has not answered yet, whatever the age of the windows.</summary>
public sealed partial class RowWindowFetchJobTests
{
    /// <summary>Far beyond the days of repeated reading.</summary>
    private static readonly DateTime MuchLater = Now.AddDays(30);

    /// <param name="answer">What the source said before the month was closed.</param>
    /// <param name="monthOfTarget">The column belongs to this month of a table with months in columns; else a table of one month.</param>
    [Theory]
    [InlineData(RowWindowValueStatus.NoData, null)]
    [InlineData(RowWindowValueStatus.Partial, null)]
    [InlineData(RowWindowValueStatus.SourceError, null)]
    [InlineData(RowWindowValueStatus.NoData, 2)]
    [InlineData(RowWindowValueStatus.Partial, 2)]
    [InlineData(RowWindowValueStatus.SourceError, 2)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_month_opened_again_reads_the_windows_without_an_answer_whatever_their_age(RowWindowValueStatus answer, int? monthOfTarget)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId), monthOfTarget);
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, Answering(answer));
        Assert.Equal(answer, Assert.Single(await ValuesAsync(stand)).Status);

        await SetJanuaryAsync(stand, PeriodState.Closed);
        Assert.Empty(await OpenedAsync(stand)); // Not opened: nothing to ask, and the record stays.
        Assert.True(Assert.Single(await ValuesAsync(stand)).IsCurrent);

        await SetJanuaryAsync(stand, PeriodState.Grace);
        Assert.Equal([stand.InstanceId], await OpenedAsync(stand));
        await RunAsync(stand, new FakeWindowSource(Result(5m)), now: MuchLater);

        Assert.Equal(5m, await NumberAsync(stand));
        Assert.Equal(RowWindowValueStatus.Fetched, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
    }

    /// <summary>A row that was never read has no record. The hourly job looks at records, so only the opening can bring its table.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_month_opened_again_reads_a_row_that_was_never_read()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await SetJanuaryAsync(stand, PeriodState.Closed);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        Assert.Empty(await ValuesAsync(stand));

        await SetJanuaryAsync(stand, PeriodState.Open);

        Assert.Equal([stand.InstanceId], await OpenedAsync(stand));
    }

    /// <summary>
    /// A sheet comes back while its month is closed: nothing can be read into it yet, so the refusal of the approved month stays on record until the
    /// month is opened.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_sheet_returned_in_a_closed_month_gets_its_refused_window_when_the_month_is_opened()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await ApproveJanuaryAsync(stand);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        var refused = Assert.Single(await ValuesAsync(stand));
        Assert.Equal((RowWindowValueStatus.SourceError, ErrorCodes.AccessDenied), (refused.Status, refused.ErrorCode));

        await SetJanuaryAsync(stand, PeriodState.Closed);
        await using (var db = sql.CreateContext())
        {
            await db.ApprovalStates.Where(a => a.DocumentId == stand.DocumentId).ExecuteDeleteAsync();
        }

        Assert.Empty(await ReturnedAsync(stand));
        Assert.True(Assert.Single(await ValuesAsync(stand)).IsCurrent);

        await SetJanuaryAsync(stand, PeriodState.Open);
        Assert.Equal([stand.InstanceId], await OpenedAsync(stand));
        await RunAsync(stand, new FakeWindowSource(Result(5m)), now: MuchLater);
        Assert.Equal(5m, await NumberAsync(stand));
    }

    /// <summary>In an open month the return asks at once, as before.</summary>
    /// <remarks>A guard: green before the repair as well.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_sheet_returned_in_an_open_month_gets_its_refused_window_at_once()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await ApproveJanuaryAsync(stand);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));

        Assert.Equal([stand.InstanceId], await ReturnedAsync(stand));
        Assert.False(Assert.Single(await ValuesAsync(stand)).IsCurrent);
    }

    /// <summary>The month is opened, but its sheet is still approved: the cell stays as it was approved.</summary>
    /// <remarks>A guard: green before the repair as well.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task An_approved_sheet_of_a_month_opened_again_keeps_its_number()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, Answering(RowWindowValueStatus.Partial));
        var approved = await NumberAsync(stand);
        Assert.NotNull(approved);
        await ApproveJanuaryAsync(stand);
        await SetJanuaryAsync(stand, PeriodState.Closed);
        await SetJanuaryAsync(stand, PeriodState.Open);

        await OpenedAsync(stand);
        await RunAsync(stand, new FakeWindowSource(Result(5m)), now: MuchLater);

        Assert.Equal(approved, await NumberAsync(stand));
    }

    /// <summary>The number of a person stays, also one typed over a number the source gave in part and that no load has met since.</summary>
    /// <param name="met">A load has found the number of the person already.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task The_number_of_a_person_stays_when_the_month_is_opened_again(bool met)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, Answering(RowWindowValueStatus.Partial));
        await HumanWriteAsync(stand, "R1", new PatchCell(stand.VolumeCode, 42m));
        if (met)
        {
            await RunAsync(stand, new FakeWindowSource(Result(5m)), now: Now.AddMinutes(30));
        }

        await SetJanuaryAsync(stand, PeriodState.Closed);
        await SetJanuaryAsync(stand, PeriodState.Open);

        await OpenedAsync(stand);
        await RunAsync(stand, new FakeWindowSource(Result(5m)), now: MuchLater);

        Assert.Equal(42m, await NumberAsync(stand));
        Assert.Equal(RowWindowValueStatus.KeptManual, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
    }

    /// <summary>Only the months of the project that has been opened: the tables of another project keep their records.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_month_opened_again_asks_for_the_tables_of_its_project_only()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await using var other = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        foreach (var each in new[] { stand, other })
        {
            await AddRowAsync(each, "R1", LocalStart, LocalEnd);
            await RunAsync(each, Answering(RowWindowValueStatus.NoData));
        }

        Assert.Equal([stand.InstanceId], await OpenedAsync(stand));

        Assert.False(Assert.Single(await ValuesAsync(stand)).IsCurrent);
        Assert.True(Assert.Single(await ValuesAsync(other)).IsCurrent);
    }

    /// <summary>The opening sends as many commands for ten documents as for one, and queues all of their tables in one go.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task The_commands_of_an_opening_do_not_grow_with_the_documents()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, Answering(RowWindowValueStatus.NoData));
        var one = await CommandsAsync(stand, tables: 1);
        await ExecuteAsync(
            $"""
            DECLARE @new TABLE (Id bigint NOT NULL PRIMARY KEY);
            INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
            OUTPUT inserted.Id INTO @new
            SELECT d.ProjectId, LEFT(CONVERT(nvarchar(36), NEWID()), 30), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
              FROM doc.Document AS d CROSS JOIN (VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9)) AS n (N)
             WHERE d.Id = {stand.DocumentId};
            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT t.PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, n.Id, t.TableDefId, t.CreatedAt, t.ModifiedAt
              FROM @new AS n CROSS JOIN doc.TableInstance AS t
             WHERE t.PeriodKey = 202601 AND t.Id = {stand.InstanceId};
            INSERT INTO ext.RowWindowValue (PeriodKey, TableInstanceId, {RecordColumns})
            SELECT v.PeriodKey, t.Id, {RecordColumns.Replace("IsCurrent", "1", StringComparison.Ordinal)}
              FROM @new AS n
              JOIN doc.TableInstance AS t ON t.PeriodKey = 202601 AND t.DocumentId = n.Id
             CROSS JOIN ext.RowWindowValue AS v
             WHERE v.PeriodKey = 202601 AND v.TableInstanceId = {stand.InstanceId};
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT r.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, t.Id, r.RowKey, r.Ordinal, 0, 0, r.ModifiedAt
              FROM @new AS n
              JOIN doc.TableInstance AS t ON t.PeriodKey = 202601 AND t.DocumentId = n.Id
             CROSS JOIN doc.TableRow AS r
             WHERE r.PeriodKey = 202601 AND r.TableInstanceId = {stand.InstanceId};
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueDate, IsCalculated, IsEmpty)
            SELECT m.PeriodKey, m.Id, c.ColumnDefId, c.TableDefId, c.ValueDate, 0, 0
              FROM @new AS n
              JOIN doc.TableInstance AS t ON t.PeriodKey = 202601 AND t.DocumentId = n.Id
              JOIN doc.TableRow AS m ON m.PeriodKey = t.PeriodKey AND m.TableInstanceId = t.Id
              JOIN doc.TableRow AS r ON r.PeriodKey = 202601 AND r.TableInstanceId = {stand.InstanceId} AND r.RowKey = m.RowKey
              JOIN doc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.ValueDate IS NOT NULL;
            """);

        Assert.Equal(one, await CommandsAsync(stand, tables: 10));
    }

    private const string RecordColumns =
        "RowKey, ColumnDefId, RowWindowMapId, SourceEntityId, SourceField, FromUtc, ToUtc, Summary, ComputedBy, TargetUnitId, PointCount, Status, RetrievedAt, IsCurrent";

    /// <summary>Everything has been answered: an opening has nothing to ask, and no job takes a place in the queue.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task An_opened_month_whose_windows_are_all_answered_queues_nothing(int? monthOfTarget)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId), monthOfTarget);
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        await SetJanuaryAsync(stand, PeriodState.Closed);
        await SetJanuaryAsync(stand, PeriodState.Open);

        Assert.Empty(await OpenedAsync(stand));
        Assert.True(Assert.Single(await ValuesAsync(stand)).IsCurrent);
    }

    /// <summary>Several months opened in one go are read one after another; a table that waits is queued once.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task Months_opened_in_one_go_queue_a_table_once(int? monthOfTarget)
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId), monthOfTarget);
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, Answering(RowWindowValueStatus.NoData));

        var queued = await QueuedAsync(stand, s => s.EnqueueAfterTransitionAsync(stand.ProjectId, [202602, 202601, 202602], CancellationToken.None));

        Assert.Equal([stand.InstanceId], queued);
        Assert.False(Assert.Single(await ValuesAsync(stand)).IsCurrent);
    }

    /// <summary>The month is opened, the source has nothing again, and it is opened a second time; also twice in a row without a load between.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_month_opened_twice_asks_twice()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, Answering(RowWindowValueStatus.NoData));

        Assert.Equal([stand.InstanceId], await OpenedAsync(stand));
        Assert.Equal([stand.InstanceId], await OpenedAsync(stand));
        await RunAsync(stand, Answering(RowWindowValueStatus.NoData), now: MuchLater);
        Assert.Equal(RowWindowValueStatus.NoData, Assert.Single(await ValuesAsync(stand), v => v.IsCurrent).Status);
        await SetJanuaryAsync(stand, PeriodState.Closed);
        await SetJanuaryAsync(stand, PeriodState.Open);

        Assert.Equal([stand.InstanceId], await OpenedAsync(stand));
        await RunAsync(stand, new FakeWindowSource(Result(5m)), now: MuchLater.AddDays(30));
        Assert.Equal(5m, await NumberAsync(stand));
        Assert.Empty(await OpenedAsync(stand));
    }

    /// <summary>
    /// The row is of January, the column of February, and February is closed. The number is not written, so the record says it waits; it comes when
    /// February is opened.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_number_for_the_column_of_a_closed_month_comes_when_that_month_is_opened()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId), monthOfTarget: 2);
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await SetMonthAsync(stand, 202602, PeriodState.Closed);
        await RunAsync(stand, new FakeWindowSource(Result(5m)));
        Assert.Null(await NumberAsync(stand));
        var waits = Assert.Single(await ValuesAsync(stand));
        Assert.Equal((RowWindowValueStatus.SourceError, ErrorCodes.AccessDenied), (waits.Status, waits.ErrorCode));
        Assert.Empty(await OpenedAsync(stand, 202602)); // Not opened yet.

        await SetMonthAsync(stand, 202602, PeriodState.Open);
        Assert.Equal([stand.InstanceId], await OpenedAsync(stand, 202602));
        await RunAsync(stand, new FakeWindowSource(Result(5m)), now: MuchLater);

        Assert.Equal(5m, await NumberAsync(stand));
        Assert.Empty(await OpenedAsync(stand, 202602));
    }

    /// <summary>The template of the document has closed the month, the project has not: the refusal stays on record, where the next look finds it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task A_number_refused_by_the_rule_of_the_template_is_recorded()
    {
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await CloseByTemplateAsync(stand);

        await RunAsync(stand, new FakeWindowSource(Result(5m)));

        Assert.Null(await NumberAsync(stand));
        var refused = Assert.Single(await ValuesAsync(stand));
        Assert.Equal((RowWindowValueStatus.SourceError, ErrorCodes.AccessDenied, true), (refused.Status, refused.ErrorCode, refused.IsCurrent));
        Assert.Equal([stand.InstanceId], await OpenedAsync(stand));
    }

    /// <summary>Thousands of records are taken off in one opening: the table of all records is not locked for everybody until it is committed.</summary>
    /// <remarks>
    /// Mutation: take them off in one statement. An OBJECT lock with a subtype is not the lock of the table: when the server renews the statistics inside
    /// the transaction it keeps <c>UPDSTATS X</c> on their metadata, and the rows stay free for others.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "F417")]
    public async Task Many_records_taken_off_at_once_do_not_lock_the_whole_table()
    {
        const int many = 12_000;
        await using var stand = await ArrangeAsync(RowWindowSummaryKind.Average, s => (s.StdCubicId, s.StdCubicId));
        await AddRowAsync(stand, "R1", LocalStart, LocalEnd);
        await RunAsync(stand, Answering(RowWindowValueStatus.NoData));
        try
        {
            await ExecuteAsync(
                $"""
                INSERT INTO ext.RowWindowValue (PeriodKey, TableInstanceId, {RecordColumns})
                SELECT v.PeriodKey, v.TableInstanceId, {RecordColumns.Replace("RowKey", "CONCAT(N'M', n.N)", StringComparison.Ordinal)}
                  FROM ext.RowWindowValue AS v
                 CROSS JOIN (SELECT TOP ({many}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n
                 WHERE v.PeriodKey = 202601 AND v.TableInstanceId = {stand.InstanceId};
                INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
                SELECT r.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, r.TableInstanceId, v.RowKey, r.Ordinal, 0, 0, r.ModifiedAt
                  FROM doc.TableRow AS r
                  JOIN ext.RowWindowValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableInstanceId = r.TableInstanceId AND v.RowKey LIKE N'M%'
                 WHERE r.PeriodKey = 202601 AND r.TableInstanceId = {stand.InstanceId} AND r.RowKey = N'R1';
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueDate, IsCalculated, IsEmpty)
                SELECT m.PeriodKey, m.Id, c.ColumnDefId, c.TableDefId, c.ValueDate, 0, 0
                  FROM doc.TableRow AS r
                  JOIN doc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.ValueDate IS NOT NULL
                  JOIN doc.TableRow AS m ON m.PeriodKey = r.PeriodKey AND m.TableInstanceId = r.TableInstanceId AND m.RowKey LIKE N'M%'
                 WHERE r.PeriodKey = 202601 AND r.TableInstanceId = {stand.InstanceId} AND r.RowKey = N'R1';
                """);
            var jobs = Substitute.For<IBackgroundJobScheduler>();
            jobs.EnlistsInCallerTransaction.Returns(true);
            await using var db = sql.CreateContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await new MaterializationScheduler(db, jobs).EnqueueAfterTransitionAsync(stand.ProjectId, [202601], CancellationToken.None);

            Assert.Equal(0, await db.RowWindowValues.CountAsync(v => v.PeriodKey == 202601 && v.TableInstanceId == stand.InstanceId && v.IsCurrent));
            var locks = await db.Database
                .SqlQueryRaw<LockCount>(
                    """
                    SELECT CONCAT(l.resource_type, N'.' + NULLIF(l.resource_subtype, N''), N' ', l.request_mode) AS Kind, COUNT(*) AS Count
                      FROM sys.dm_tran_locks AS l
                      LEFT JOIN sys.partitions AS p ON l.resource_type IN (N'KEY', N'PAGE', N'HOBT') AND p.hobt_id = l.resource_associated_entity_id
                     WHERE l.request_session_id = @@SPID AND l.resource_database_id = DB_ID()
                       AND (p.object_id = OBJECT_ID(N'ext.RowWindowValue')
                            OR (l.resource_type = N'OBJECT' AND l.resource_associated_entity_id = OBJECT_ID(N'ext.RowWindowValue')))
                     GROUP BY l.resource_type, l.resource_subtype, l.request_mode
                    """)
                .ToListAsync();
            output.WriteLine($"locks of the opening: {string.Join(", ", locks.Select(l => $"{l.Kind} x {l.Count}"))}");
            Assert.Contains(locks, l => l.Kind == "OBJECT IX");
            Assert.DoesNotContain(locks, l => l.Kind is "OBJECT X" or "HOBT X");

            // Swapped locks are gone; here each record still has its own in both indexes.
            Assert.True(locks.Single(l => l.Kind == "KEY X").Count >= 2 * many);

            // Somebody else writes to the table before the opening is committed.
            await using var other = sql.CreateContext();
            await other.Database.OpenConnectionAsync();
            await other.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 5000;");
            await other.Database.ExecuteSqlRawAsync("UPDATE ext.RowWindowValue SET PointCount = 1 WHERE PeriodKey = 202601 AND Id = -1;");
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM ext.RowWindowValue WHERE PeriodKey = 202601 AND TableInstanceId = {stand.InstanceId} AND RowKey LIKE N'M%'");
        }
    }

    private sealed record LockCount(string Kind, int Count);

    private async Task<int> CommandsAsync(Stand stand, int tables)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueuesInBatch.Returns(true);
        var cost = new DbCommandCounter();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(cost).Options);
        await new MaterializationScheduler(db, jobs).EnqueueAfterTransitionAsync(stand.ProjectId, [202601], CancellationToken.None);
        var batch = Assert.Single(
            jobs.ReceivedCalls(), c => c.GetMethodInfo().Name == nameof(IBackgroundJobScheduler.EnqueueCoalescedManyAsync));
        Assert.Equal(typeof(IRowWindowFetchJob), batch.GetMethodInfo().GetGenericArguments()[0]);
        Assert.Equal(tables, ((IReadOnlyList<(string, object?)>)batch.GetArguments()[0]!).Count);
        return cost.Tally.Snapshot().Total;
    }

    private static FakeWindowSource Answering(RowWindowValueStatus status) => status switch
    {
        RowWindowValueStatus.Partial => new FakeWindowSource(Result(3m, percentGood: 1m)),
        RowWindowValueStatus.SourceError => new FakeWindowSource(Result(3m)) { Fail = _ => true },
        _ => new FakeWindowSource(Result(null, percentGood: 0m)),
    };

    private Task SetJanuaryAsync(Stand stand, PeriodState state) => SetMonthAsync(stand, 202601, state);

    private Task SetMonthAsync(Stand stand, int month, PeriodState state)
        => ExecuteAsync($"UPDATE doc.Period SET State = {(byte)state} WHERE ProjectId = {stand.ProjectId} AND PeriodKey = {month}");

    private Task<List<long>> OpenedAsync(Stand stand, int month = 202601)
        => QueuedAsync(stand, s => s.EnqueueAfterTransitionAsync(stand.ProjectId, [month], CancellationToken.None));

    private async Task<List<long>> ReturnedAsync(Stand stand)
    {
        await using var db = sql.CreateContext();
        var sheet = await db.TableInstances.Where(i => i.PeriodKeyValue == 202601 && i.Id == stand.InstanceId)
            .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (_, t) => t.SheetDefId).SingleAsync();
        return await QueuedAsync(stand, s => s.EnqueueAfterSheetReturnAsync(stand.DocumentId, sheet, 202601, CancellationToken.None));
    }

    /// <summary>The tables whose windows are queued.</summary>
    private async Task<List<long>> QueuedAsync(Stand stand, Func<MaterializationScheduler, Task> call)
    {
        await using var scope = stand.Provider.CreateAsyncScope();
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await using var db = sql.CreateContext();
        await call(new MaterializationScheduler(db, jobs, monthRouter: scope.ServiceProvider.GetRequiredService<IMonthColumnRouter>()));
        return [.. jobs.ReceivedCalls().SelectMany(c => c.GetArguments()).OfType<RowWindowFetchRequest>().Select(r => r.TableInstanceId)];
    }
}
