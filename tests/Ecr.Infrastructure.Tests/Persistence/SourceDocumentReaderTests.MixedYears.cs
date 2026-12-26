// tests/Ecr.Infrastructure.Tests/Persistence/SourceDocumentReaderTests.MixedYears.cs
using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>A source with one year in the archive and one live year, the normal state: what a reading costs, and that no cache keeps an old number.</summary>
public sealed partial class SourceDocumentReaderTests
{
    /// <summary>A document that is never a source: the job of the consumer.</summary>
    private const long Consumer = 900_000_000;

    /// <summary>
    /// Ceiling: commands and pages of 1 and 12 readings in one job, before and after another year of the source was moved, for the live year, the
    /// archived one and a year of which one month only was moved.
    /// </summary>
    [Fact]
    [Trait("Finding", "perf-recalc-source-scan")]
    public async Task Readings_of_a_job_cost_the_same_with_1_and_12_readings_and_with_an_archived_year_beside()
    {
        var s = await ArrangeAsync(MovedYear);
        await AddMonthAsync(s, PeriodKeyValue, RowKeyValue, 0.33m);
        await AddMonthAsync(s, MovedPeriod + 1, "Ethane", 0.44m);
        await AddExtraRowsAsync(s, MovedPeriod, 5000);

        await PlansAnewAsync();
        var liveBefore = (One: await CostAsync(s, Year, 1), Many: await CostAsync(s, Year, 12));
        await MoveAsync(s);
        try
        {
            await PlansAnewAsync();
            var live = (One: await CostAsync(s, Year, 1), Many: await CostAsync(s, Year, 12));
            var moved = (One: await CostAsync(s, MovedYear, 1), Many: await CostAsync(s, MovedYear, 12));
            var report = $"live year before the move {liveBefore}\nlive year {live}\nmoved year {moved}";
            output.WriteLine(report);

            Assert.Multiple(
                () => Assert.True(live.One.ArchiveCellReads == 0 && live.Many.ArchiveCellReads == 0, "The live year reads cells of the archive.\n" + report),
                () => Assert.True((live.Many.LiveCellReads, moved.Many.LiveCellReads, moved.Many.ArchiveCellReads) == (1, 1, 1), "Cells are read more than once.\n" + report),
                () => Assert.True(live.Many.Commands == live.One.Commands && moved.Many.Commands == moved.One.Commands, "Commands grow with the readings.\n" + report),
                () => Assert.True(live.Many.Pages <= live.One.Pages * 1.1 && moved.Many.Pages <= moved.One.Pages * 1.1, "Pages grow with the readings.\n" + report),
                () => Assert.True(live.One.Commands == liveBefore.One.Commands, "Commands of the live year grow with the archived one.\n" + report),
                () => Assert.True(live.One.Pages <= liveBefore.One.Pages * 1.1, "Pages of the live year grow with the archived one.\n" + report));
        }
        finally
        {
            await ReturnAsync(s);
        }
    }

    /// <summary>
    /// Ceiling: a reading of a table with one row costs the same beside 60,000 rows of another year. The stamp of the rows was taken from every row of
    /// the database, also with fresh statistics: 521 pages beside 50,000 rows and 2,085 beside 200,000 (SQL Server 2019), 10,747 beside 5,000 (2025).
    /// </summary>
    [Fact]
    [Trait("Finding", "perf-recalc-source-scan")]
    public async Task A_reading_does_not_look_at_the_rows_of_another_year()
    {
        const int Other = ((Year - 1) * 100) + 1;
        var s = await ArrangeAsync();
        await AddMonthAsync(s, Other, RowKeyValue, 0.33m);
        await PlansAnewAsync();
        var alone = await CostAsync(s, Year, 1);
        await AddExtraRowsAsync(s, Other, 60_000);
        await PlansAnewAsync();
        var beside = await CostAsync(s, Year, 1);

        // The indexes get a level deeper and a plan for many rows makes a seek twice: some tens of pages. The rows of the others are 600 and more.
        Assert.True(beside.Commands == alone.Commands && beside.Pages <= alone.Pages + 250, $"alone {alone}, beside 60,000 rows {beside}");
    }

    /// <summary>One cache for the whole life of a year: read, moved, given back, corrected, moved again; the instance and row ids stay the same.</summary>
    [Fact]
    [Trait("Finding", "PERF-11")]
    public async Task The_cache_never_gives_an_old_number_after_an_edit_a_move_and_a_return()
    {
        var s = await ArrangeAsync(MovedYear);
        await AddMonthAsync(s, MovedPeriod + 1, "Ethane", 0.44m);
        await AddCalculatedRowAsync(s, 4.5m);
        var cache = new SourceDocumentCompositionCache();
        const string First = "Density 4.50, Ethane 0.44, F_Density 4.50, Vddg 0.81";
        Assert.Equal(First, await CalculatedAsync(s, cache));

        await MoveAsync(s);
        try
        {
            Assert.Equal(First, await CalculatedAsync(s, cache));

            // The live month of the same year is edited while the other month lies in the archive.
            await EditAsync(s, MovedPeriod + 1, 0.45m);
            const string Second = "Density 4.50, Ethane 0.45, F_Density 4.50, Vddg 0.81";
            Assert.Equal(Second, await CalculatedAsync(s, cache));
            Assert.Equal(Second, await CalculatedAsync(s, cache));

            await ReturnAsync(s);
            Assert.Equal(Second, await CalculatedAsync(s, cache));
            await EditAsync(s, MovedPeriod, 0.95m);
            await using (var db = sql.CreateContext())
            {
                await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationResult SET Value = 5.5 WHERE PeriodKey = {MovedPeriod} AND DocumentId = {s.DocumentA}");
            }

            const string Third = "Density 5.50, Ethane 0.45, F_Density 5.50, Vddg 0.95";
            Assert.Equal(Third, await CalculatedAsync(s, cache));

            await MoveAsync(s);
            Assert.Equal(Third, await CalculatedAsync(s, cache));

            // Approved months only: an approval and a reopening of the month that lies in the archive.
            await using (var db = sql.CreateContext())
            {
                await db.Templates.Where(t => t.Code == s.TemplateCode)
                    .ExecuteUpdateAsync(x => x.SetProperty(t => t.SourceState, DocumentSourceState.ApprovedOnly));
                Assert.Equal(string.Empty, await CalculatedAsync(s, cache));
                using (CalculationJobCache.Begin(Consumer))
                {
                    Assert.Equal(string.Empty, await CalculatedAsync(s, cache));
                    var sheet = await db.SheetDefs.Where(x => x.TemplateVersionId == s.TemplateVersionId).Select(x => x.Id).FirstAsync();
                    var state = new ApprovalState(s.DocumentA, sheet, MovedPeriod);
                    state.Submit(userId: 5, DateTime.UtcNow);
                    state.Approve(userId: 6, DateTime.UtcNow);
                    db.ApprovalStates.Add(state);
                    await db.SaveChangesAsync();
                    Assert.Contains("Vddg 0.95", await CalculatedAsync(s, cache), StringComparison.Ordinal);
                    state.Reopen(userId: 7, "correction", DateTime.UtcNow);
                    await db.SaveChangesAsync();
                    Assert.Equal(string.Empty, await CalculatedAsync(s, cache));
                }
            }
        }
        finally
        {
            await ReturnAsync(s);
        }
    }

    /// <summary>
    /// A job of a source document that has another year only: when it writes a month of the year it reads, it sees it at once, though the list of that
    /// year did not name its document before.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Finding", "perf-recalc-source-scan")]
    public async Task A_job_of_a_source_document_of_another_year_sees_the_month_it_writes(bool templateNamed)
    {
        var s = await ArrangeAsync();
        await using var db = sql.CreateContext();
        var templateId = await db.Templates.Where(t => t.Code == s.TemplateCode).Select(t => t.Id).SingleAsync();
        var own = new Document(s.ProjectA, $"OWN{Guid.NewGuid().ToString("N")[..8]}", 1, DateTime.UtcNow, templateNamed ? templateId : null);
        db.Documents.Add(own);
        await db.SaveChangesAsync();
        await AddMonthAsync(s, PeriodKeyValue - 100, RowKeyValue, 0.11m, own.Id);

        var cache = new SourceDocumentCompositionCache();
        using (CalculationJobCache.Begin(own.Id))
        {
            Assert.Equal(0.81m, Single(await ReadAsync(s, s.ProjectA, cache)));
            await AddMonthAsync(s, PeriodKeyValue, RowKeyValue, 0.77m, own.Id);
            Assert.Equal(0.77m, Single(await ReadAsync(s, s.ProjectA, cache)));
        }
    }

    /// <summary>
    /// Ceiling: the calculated numbers of 1 and 5 archived documents (one a year of the source) take two statements. A run of the document itself
    /// goes before a run of the whole project; a document without one takes the project's.
    /// </summary>
    [Fact]
    [Trait("Finding", "perf-recalc-source-scan")]
    public async Task The_calculated_numbers_of_1_and_5_archived_documents_take_two_statements()
    {
        const int First = 209101;
        List<decimal> expected = [20m, 21m, 22m, 23m, 14m];
        var s = await ArrangeAsync();
        await using var setup = sql.CreateContext();
        var instances = new List<ArchivedSourceDocuments.Instance>();
        for (var n = 0; n < 5; n++)
        {
            var document = new Document(s.ProjectA, $"ARC{Guid.NewGuid().ToString("N")[..8]}", 1, DateTime.UtcNow);
            setup.Documents.Add(document);
            await setup.SaveChangesAsync();
            var period = First + (100 * n);
            instances.Add(new ArchivedSourceDocuments.Instance(
                900_000 + n, document.Id, 1, period, Monthly: true, DateTime.UtcNow, DateTime.UtcNow, ArchiveRunId: null, HasSnapshot: true));

            // The number of the project's run is 10 + n, that of the document's own run is 20 + n; the last document has no run of its own.
            await setup.Database.ExecuteSqlAsync($"""
                INSERT INTO arc.CalcSnapshotRun (PeriodKey, Id, ProjectId, DocumentId, Status)
                SELECT {period}, r.Id, {s.ProjectA}, r.DocumentId, N'Current'
                  FROM (VALUES ({900_100 + n}, CAST(NULL AS bigint)), ({900_200 + n}, CAST({document.Id} AS bigint))) AS r (Id, DocumentId)
                 WHERE r.DocumentId IS NULL OR {n} < 4;
                INSERT INTO arc.CalculationResult (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                SELECT {period}, r.Id, r.Id, 1, {document.Id}, N'F_Density', N'M10', r.Value, 1, {900_000 + n}
                  FROM (VALUES ({900_100 + n}, {10 + n}), ({900_200 + n}, {20 + n})) AS r (Id, Value);
                """);
        }

        try
        {
            foreach (var count in new[] { 1, 5 })
            {
                var counter = new TextCounter();
                await using var db = sql.CreateContext(counter);
                var results = await ArchivedSourceDocuments.ResultsAsync(db, instances[..count], CancellationToken.None);
                Assert.Equal(expected.Take(count), results.OrderBy(r => r.TableInstanceId).Select(r => r.Value));
                Assert.Equal(2, counter.Texts.Count);
            }
        }
        finally
        {
            await setup.Database.ExecuteSqlAsync($"""
                DELETE FROM arc.CalculationResult WHERE PeriodKey IN (209101, 209201, 209301, 209401, 209501);
                DELETE FROM arc.CalcSnapshotRun WHERE PeriodKey IN (209101, 209201, 209301, 209401, 209501);
                """);
        }
    }

    /// <summary>What the readings of one job cost.</summary>
    private sealed record Cost(int Commands, long Pages, int LiveCellReads, int ArchiveCellReads);

    /// <summary>A job of a consumer with a new process cache reads the year; the second such job is measured, with the plans of the first.</summary>
    private async Task<Cost> CostAsync(Scene s, int year, int readings)
    {
        var counter = new TextCounter();
        await using var db = sql.CreateContext(counter);
        await db.Database.OpenConnectionAsync();
        Cost? least = null;

        // The first job compiles the statements. A later one may compile a statement again, when the statistics have changed since: 88 pages for one
        // statement of 24. The session counts them too, so the cheapest of the others is the price; what a job reads itself, each of them reads.
        for (var job = 0; job < 4; job++)
        {
            var reader = new SourceDocumentReader(
                db, new CalculationResultStore(db, new TestClock(DateTime.UtcNow)), new SourceDocumentCompositionCache());
            var before = await SessionReadsAsync();
            counter.Texts.Clear();
            using (CalculationJobCache.Begin(Consumer))
            {
                for (var n = 0; n < readings; n++)
                {
                    Assert.NotEmpty((await reader.GetAsync(s.ProjectA, s.TemplateCode, year, CancellationToken.None))!.Values);
                }
            }

            var texts = counter.Texts.ToList();
            var cost = new Cost(
                texts.Count,
                await SessionReadsAsync() - before,
                texts.Count(t => t.Contains("[doc].[CellValue]", StringComparison.Ordinal)),
                texts.Count(t => t.Contains("arc.CellValue", StringComparison.Ordinal)));
            if (job > 0 && (least is null || cost.Pages < least.Pages))
            {
                least = cost;
            }
        }

        return least!;

        Task<long> SessionReadsAsync() => db.Database
            .SqlQueryRaw<long>("SELECT logical_reads AS Value FROM sys.dm_exec_sessions WHERE session_id = @@SPID").SingleAsync();
    }

    /// <summary>A month of a source document of project A: one row of the source table with a number in its month column.</summary>
    private async Task AddMonthAsync(Scene s, int period, string rowKey, decimal value, long? documentId = null)
    {
        await using var db = sql.CreateContext();
        var source = await db.TableInstances.AsNoTracking().Where(i => i.DocumentId == s.DocumentA).OrderByDescending(i => i.Id).FirstAsync();
        if (!await db.RowDefs.AnyAsync(r => r.TableDefId == source.TableDefId && r.RowKeyValue == rowKey))
        {
            db.RowDefs.Add(new RowDef(source.TableDefId, RowKey.Create(rowKey), 7, Name(rowKey), RowKind.Item));
        }

        var ids = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await ids.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var row = await ids.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        var key = new PeriodKey(period);
        db.TableInstances.Add(new TableInstance(key, instance, documentId ?? s.DocumentA, source.TableDefId, DateTime.UtcNow));
        db.TableRows.Add(new TableRow(key, row, instance, RowKey.Create(rowKey), 1, DateTime.UtcNow));
        await db.SaveChangesAsync();
        var column = await db.ColumnDefs.Where(c => c.TableDefId == source.TableDefId).Select(c => c.Id).SingleAsync();
        db.CellValues.Add(new CellValue(new CellAddress(key, row, column), source.TableDefId, new CellValueData { ValueNumeric = value }));
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// The plans of the next readings are made from what the tables hold now. Kept ones were made from the rows of the tests before: a plan for many
    /// rows makes each seek twice (prefetch), 26 pages and not 14, and two such readings cannot be compared.
    /// </summary>
    private async Task PlansAnewAsync()
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE STATISTICS doc.Document WITH FULLSCAN;
            UPDATE STATISTICS doc.Period WITH FULLSCAN;
            UPDATE STATISTICS doc.TableInstance WITH FULLSCAN;
            UPDATE STATISTICS doc.TableRow WITH FULLSCAN;
            UPDATE STATISTICS doc.CellValue WITH FULLSCAN;
            ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;
            """);
    }

    /// <summary>Rows with a number that the source table does not define: size only, no value for a reader.</summary>
    private async Task AddExtraRowsAsync(Scene s, int period, int count)
    {
        var instance = await SourceInstanceAsync(s, period);
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, ModifiedAt)
            SELECT {period}, NEXT VALUE FOR doc.TableRowSeq, {instance.Id}, CONCAT(N'EXTRA', n.n), 100 + n.n, 0, SYSUTCDATETIME()
              FROM (SELECT TOP ({count}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS int) AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n;
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId, r.Ordinal, 0, 0
              FROM doc.TableRow AS r
              JOIN cfg.ColumnDef AS c ON c.TableDefId = {instance.TableDefId}
             WHERE r.PeriodKey = {period} AND r.TableInstanceId = {instance.Id} AND r.RowKey LIKE N'EXTRA%';
            """);
    }

    /// <summary>An edit as the store of cells writes it: the number and the version of its row.</summary>
    private async Task EditAsync(Scene s, int period, decimal value)
    {
        var instance = await SourceInstanceAsync(s, period);
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE c SET ValueNumeric = {value}
              FROM doc.CellValue AS c
              JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
             WHERE r.PeriodKey = {period} AND r.TableInstanceId = {instance.Id};
            UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {period} AND TableInstanceId = {instance.Id};
            """);
    }

    /// <summary>The table of the source in the month (the other table of the document has a lower id).</summary>
    private async Task<TableInstance> SourceInstanceAsync(Scene s, int period)
    {
        await using var db = sql.CreateContext();
        return await db.TableInstances.AsNoTracking().Where(i => i.DocumentId == s.DocumentA && i.PeriodKeyValue == period)
            .OrderByDescending(i => i.Id).FirstAsync();
    }

    private sealed class TextCounter : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (!command.CommandText.Contains("dm_exec_sessions", StringComparison.Ordinal))
            {
                Texts.Add(command.CommandText);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
