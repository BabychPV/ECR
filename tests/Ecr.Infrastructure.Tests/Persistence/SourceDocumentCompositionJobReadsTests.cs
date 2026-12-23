// tests/Ecr.Infrastructure.Tests/Persistence/SourceDocumentCompositionJobReadsTests.cs
using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-recalc-source-scan, part 2: a job that does not write the source document reads its instances and its composition once,
/// however many methodologies and months ask; documents that share a source share the composition, also while jobs with an old and
/// a new run id of the source take turns. A job that may write the source reads every time.
/// </summary>
/// <remarks>
/// A change of the source during a job is seen by the next job (the consumer recorded the source state at its start, so the month
/// shows as out of date) or by the same job after it parked a covered one (<see cref="CalculationJobCache.ForgetForeignData"/>);
/// approvals are read every time.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "perf-recalc-source-scan")]
public sealed class SourceDocumentCompositionJobReadsTests(SqlServerFixture sql)
{
    private const int Year = 2096;
    private const int Months = 3;
    private const int Rows = 2;
    private const string CalculatedKey = "F_SUM";

    /// <summary>A document that is never a source: the consumer's job.</summary>
    private const long Consumer = 900_000_000;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_job_reads_the_instances_and_the_cells_once_for_1_and_25_methodologies(bool monthly)
    {
        var s = await ArrangeAsync(monthly);
        var expected = await ReadAsync(s, cache: null);
        foreach (var methodologies in new[] { 1, 25 })
        {
            var counter = new ReadCounter();
            using (CalculationJobCache.Begin(Consumer))
            {
                var cache = new SourceDocumentCompositionCache();
                for (var i = 0; i < methodologies; i++)
                {
                    AssertSame(expected, await ReadAsync(s, cache, counter));
                }
            }

            Assert.Equal((1, 1), (counter.InstanceReads, counter.CellReads));
        }
    }

    /// <summary>Ceiling: 1 and 10 documents with the same source, 12 months x 2 methodologies each.</summary>
    [Fact]
    public async Task Documents_that_share_a_source_read_its_cells_once_and_its_instances_once_per_job()
    {
        var s = await ArrangeAsync(monthly: false);
        foreach (var documents in new[] { 1, 10 })
        {
            var counter = new ReadCounter();
            var cache = new SourceDocumentCompositionCache();
            for (var document = 0; document < documents; document++)
            {
                using (CalculationJobCache.Begin(Consumer + document))
                {
                    for (var read = 0; read < 24; read++)
                    {
                        await ReadAsync(s, cache, counter);
                    }
                }
            }

            Assert.Equal((documents, 1), (counter.InstanceReads, counter.CellReads));
        }
    }

    [Fact]
    public async Task Parallel_branches_of_a_job_share_one_read()
    {
        var s = await ArrangeAsync(monthly: false);
        var counter = new ReadCounter();
        var cache = new SourceDocumentCompositionCache();
        using (CalculationJobCache.Begin(Consumer))
        {
            var reads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => ReadAsync(s, cache, counter))));
            Assert.All(reads, r => AssertSame(reads[0], r));
        }

        Assert.Equal((1, 1), (counter.InstanceReads, counter.CellReads));
    }

    /// <summary>AC-1: a new run of the source appears while a job still holds the old one; the two jobs take turns.</summary>
    [Fact]
    public async Task Jobs_with_an_old_and_a_new_run_of_the_source_do_not_evict_each_other()
    {
        var s = await ArrangeAsync(monthly: false);
        await SourceRunAsync(s, 5m);
        var counter = new ReadCounter();
        var cache = new SourceDocumentCompositionCache();
        using var older = CalculationJobCache.Begin(Consumer);
        await ReadAsync(s, cache, counter);

        await SourceRunAsync(s, 6m);
        for (var turn = 0; turn < 5; turn++)
        {
            using (CalculationJobCache.Begin(Consumer + 1 + turn))
            {
                Assert.Contains((await ReadAsync(s, cache, counter)).Rows, r => r.Value == 6m);
            }

            // The old job keeps the numbers it started with (its month shows as out of date), not a mix of two runs.
            Assert.Contains((await ReadAsync(s, cache, counter)).Rows, r => r.Value == 5m);
        }

        Assert.Equal(2, counter.CellReads);
    }

    /// <summary>AC-D: each change of the source is seen by the next job, and by the same job once it forgets foreign data.</summary>
    [Theory]
    [InlineData("edit")]
    [InlineData("run")]
    [InlineData("row-deleted")]
    [InlineData("new-document")]
    [InlineData("excluded")]
    public async Task A_change_of_the_source_is_seen_by_the_next_job(string change)
    {
        var s = await ArrangeAsync(monthly: false);
        await SourceRunAsync(s, 5m);
        var cache = new SourceDocumentCompositionCache();
        using (CalculationJobCache.Begin(Consumer))
        {
            var before = await ReadAsync(s, cache);
            Assert.NotEmpty(before.Rows);
            await ChangeAsync(s, change);
            AssertSame(before, await ReadAsync(s, cache));

            CalculationJobCache.Current!.ForgetForeignData();
            var fresh = await ReadAsync(s, cache: null);
            Assert.NotEqual(Text(before), Text(fresh));
            AssertSame(fresh, await ReadAsync(s, cache));
        }

        using (CalculationJobCache.Begin(Consumer))
        {
            AssertSame(await ReadAsync(s, cache: null), await ReadAsync(s, cache));
        }
    }

    /// <summary>
    /// A newer source document that appears during a job is used by the next job only, and is not hidden: the state recorded at the
    /// start of the job differs from the present one, so the calculated months show as out of date.
    /// </summary>
    [Fact]
    public async Task A_newer_source_document_changes_the_recorded_source_state()
    {
        var world = await SourceIssueWorld.ArrangeAsync(sql, DocumentSourceState.Any);
        await using var db = sql.CreateContext();
        Task<string> StateAsync() => new DocumentSourceIssues(db, DependencyGraphTestKit.Provider(db))
            .SourceStatesJsonAsync(world.Land.DocumentId, [SourceIssueWorld.March / 100], CancellationToken.None);
        var recorded = await StateAsync();
        var tableId = await db.TableInstances.Where(i => i.DocumentId == world.Source.DocumentId)
            .OrderByDescending(i => i.Id).Select(i => i.TableDefId).FirstAsync();

        var newer = new Document(world.Source.ProjectId, $"NEWER{Guid.NewGuid().ToString("N")[..8]}", 1, DateTime.UtcNow);
        db.Documents.Add(newer);
        await db.SaveChangesAsync();
        var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        db.TableInstances.Add(new TableInstance(new PeriodKey(SourceIssueWorld.March), id, newer.Id, tableId, DateTime.UtcNow));
        await db.SaveChangesAsync();

        Assert.NotEqual("{}", recorded);
        Assert.NotEqual(recorded, await StateAsync());
    }

    /// <summary>
    /// A job that may write the source sees its own change at once: the job of the chosen document, a job of any documents, and the
    /// job of an older document of the source template, which becomes the source of another year by its own instance.
    /// </summary>
    [Theory]
    [InlineData("source")]
    [InlineData("any")]
    [InlineData("older")]
    public async Task A_job_that_may_write_the_source_reads_every_time(string job)
    {
        var s = await ArrangeAsync(monthly: false);
        var older = s.Source.DocumentId;
        var chosen = await NewDocumentAsync(s, Year, 700m);
        var cache = new SourceDocumentCompositionCache();
        using (CalculationJobCache.Begin(job switch { "source" => chosen, "older" => older, _ => null }))
        {
            Assert.Equal([Year], (await ReadAsync(s, cache)).Years);
            await InstanceAsync(s, older, Year + 1, 800m);

            var after = await ReadAsync(s, cache);
            Assert.Equal([Year, Year + 1], after.Years.Order());
            Assert.Contains(after.Rows, r => r.Year == Year + 1 && r.Value == 800m);
            await ChangeAsync(s, "edit");
            await ExecAsync($"UPDATE doc.CellValue SET ValueNumeric = 701 WHERE PeriodKey = {Period(1)} AND ValueNumeric = 700; "
                            + $"UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {Period(1)}");
            Assert.Contains((await ReadAsync(s, cache)).Rows, r => r.Value == 701m);
        }
    }

    /// <summary>No source document yet: the first one is seen inside the same job, whoever creates it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_first_source_document_is_seen_in_the_middle_of_a_job(bool consumerJob)
    {
        var s = await ArrangeAsync(monthly: false);
        await ExecAsync($"UPDATE doc.Project SET ExcludeFromSources = 1 WHERE Id = {s.Source.ProjectId}");
        var cache = new SourceDocumentCompositionCache();
        using (CalculationJobCache.Begin(consumerJob ? Consumer : null))
        {
            Assert.Empty((await ReadAsync(s, cache)).Years);
            await ExecAsync($"UPDATE doc.Project SET ExcludeFromSources = 0 WHERE Id = {s.Source.ProjectId}");
            Assert.Equal([Year], (await ReadAsync(s, cache)).Years);
        }
    }

    /// <summary>Approved only: approval and reopening of a source month in the middle of a job are seen at once.</summary>
    [Fact]
    public async Task Approval_and_reopening_are_seen_in_the_middle_of_a_job()
    {
        var s = await ArrangeAsync(monthly: false);
        var cache = new SourceDocumentCompositionCache();
        using (CalculationJobCache.Begin(Consumer))
        {
            Assert.Empty((await ReadAsync(s, cache, approvedOnly: true)).Rows);
            await using var db = sql.CreateContext();
            var state = new ApprovalState(s.Source.DocumentId, s.Source.SheetDefId, Period(1));
            state.Submit(userId: 5, DateTime.UtcNow);
            state.Approve(userId: 6, DateTime.UtcNow);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
            Assert.NotEmpty((await ReadAsync(s, cache, approvedOnly: true)).Rows);

            state.Reopen(userId: 7, "correction", DateTime.UtcNow);
            await db.SaveChangesAsync();
            Assert.Empty((await ReadAsync(s, cache, approvedOnly: true)).Rows);
        }
    }

    /// <summary>A bounded number of states per scope; the one used last stays.</summary>
    [Fact]
    public void The_cache_keeps_a_bounded_number_of_states_per_scope()
    {
        var cache = new SourceDocumentCompositionCache();
        static SourceDocumentComposition Value(int n) => new([], [n], []);
        cache.Set("a", "used", Value(0));
        for (var n = 1; n <= SourceDocumentCompositionCache.MaxStatesPerScope * 3; n++)
        {
            cache.Set("a", $"s{n}", Value(n));
            Assert.True(cache.TryGet("a", "used", out _));
        }

        var kept = Enumerable.Range(1, SourceDocumentCompositionCache.MaxStatesPerScope * 3).Count(n => cache.TryGet("a", $"s{n}", out _));
        Assert.Equal(SourceDocumentCompositionCache.MaxStatesPerScope - 1, kept);
        Assert.False(cache.TryGet("b", "used", out _));
        cache.Set("a", "used", Value(9));
        Assert.True(cache.TryGet("a", "used", out var replaced));
        Assert.Equal([9], replaced.Years);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    private sealed record Scene(TestDocument Source, string TemplateCode, string MonthCode);

    private static int Period(int month) => (Year * 100) + month;

    /// <summary>A new source template: rows x months of input, a calculated row, a sheet copy; monthly = an instance per month.</summary>
    private async Task<Scene> ArrangeAsync(bool monthly)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var source = await builder.BuildAsync(
            Period(1), columnCount: 1, rowCount: Rows, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: Months);
        await using var db = sql.CreateContext();
        db.RowDefs.Add(CalculatedRowFixture.Mark(new RowDef(
            source.TableDefId, RowKey.Create(CalculatedKey), 9,
            new LocalizedText(new Dictionary<string, string> { ["en"] = CalculatedKey }), RowKind.Item)));
        var original = new DocumentSheet(source.DocumentId, source.SheetDefId);
        db.DocumentSheets.Add(original);
        await db.SaveChangesAsync();
        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();
        if (monthly)
        {
            // Months have owners (an instance per month) only in the year layout.
            await ExecAsync($"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {source.TemplateVersionId}");
        }

        var firstMonth = source.MonthColumnDefIds[0];
        var s = new Scene(
            source,
            await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync(),
            await db.ColumnDefs.Where(c => c.Id == firstMonth).Select(c => c.Code).SingleAsync());

        await FillAsync(s, source.TableInstanceId, Period(1), 10m, addRows: false);
        await FillAsync(s, await AddInstanceAsync(s, source.DocumentId, Period(1), copy.Id), Period(1), 5000m, addRows: true);
        for (var month = 2; monthly && month <= Months; month++)
        {
            await FillAsync(s, await AddInstanceAsync(s, source.DocumentId, Period(month), null), Period(month), month * 100m, addRows: true);
        }

        return s;
    }

    private async Task ChangeAsync(Scene s, string change)
    {
        switch (change)
        {
            case "edit":
                await ExecAsync(
                    $"UPDATE doc.CellValue SET ValueNumeric = 77 WHERE PeriodKey = {Period(1)} AND TableRowId = {s.Source.RowIds[0]}; "
                    + $"UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() WHERE PeriodKey = {Period(1)} AND Id = {s.Source.RowIds[0]}");
                break;
            case "run":
                await SourceRunAsync(s, 6m);
                break;
            case "row-deleted":
                await ExecAsync($"UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {Period(1)} AND Id = {s.Source.RowIds[1]}");
                break;
            case "new-document":
                await NewDocumentAsync(s, Year, 700m);
                break;
            case "excluded":
                await ExecAsync($"UPDATE doc.Project SET ExcludeFromSources = 1 WHERE Id = {s.Source.ProjectId}");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change), change, "unknown");
        }
    }

    private async Task<long> NewDocumentAsync(Scene s, int year, decimal value)
    {
        await using var db = sql.CreateContext();
        var document = new Document(s.Source.ProjectId, $"NEWER{Guid.NewGuid().ToString("N")[..8]}", 1, DateTime.UtcNow);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        await InstanceAsync(s, document.Id, year, value);
        return document.Id;
    }

    private async Task InstanceAsync(Scene s, long documentId, int year, decimal value)
        => await FillAsync(s, await AddInstanceAsync(s, documentId, (year * 100) + 1, null), (year * 100) + 1, value, addRows: true);

    private async Task<long> AddInstanceAsync(Scene s, long documentId, int period, long? copyId)
    {
        var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        await using var db = sql.CreateContext();
        db.TableInstances.Add(new TableInstance(new PeriodKey(period), id, documentId, s.Source.TableDefId, DateTime.UtcNow, copyId));
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>Every row x every month column: <paramref name="first"/>, first + 1, ...</summary>
    private async Task FillAsync(Scene s, long instanceId, int period, decimal first, bool addRows)
    {
        await using var db = sql.CreateContext();
        var key = new PeriodKey(period);
        var keys = await db.TableRows.AsNoTracking().Where(r => r.TableInstanceId == s.Source.TableInstanceId)
            .OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync();
        var firstRow = addRows
            ? await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", Rows, CancellationToken.None)
            : s.Source.RowIds[0];
        for (var row = 0; addRows && row < Rows; row++)
        {
            db.TableRows.Add(new TableRow(key, firstRow + row, instanceId, RowKey.Create(keys[row]), row + 1, DateTime.UtcNow));
        }

        await db.SaveChangesAsync();
        for (var n = 0; n < Rows * Months; n++)
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(key, firstRow + (n / Months), s.Source.MonthColumnDefIds[n % Months]), s.Source.TableDefId,
                new CellValueData { ValueNumeric = first + n }));
        }

        await db.SaveChangesAsync();
    }

    /// <summary>A new current run of the source with one calculated value (read by <see cref="StoredResults"/>).</summary>
    private async Task SourceRunAsync(Scene s, decimal value)
    {
        await ExecAsync($"UPDATE calc.CalculationRun SET Status = N'Superseded' WHERE DocumentId = {s.Source.DocumentId} AND Status = N'Current'");
        await using var db = sql.CreateContext();
        var run = new CalculationRun(s.Source.ProjectId, Period(1), 5, DateTime.UtcNow, s.Source.DocumentId);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        run.Complete(CalculationRun.CurrentStatus, DateTime.UtcNow, null, null);
        await db.SaveChangesAsync();
        _runValue = value;
    }

    private decimal? _runValue;

    private ICalculationResultStore StoredResults(Scene s)
    {
        var results = Substitute.For<ICalculationResultStore>();
        results.ReadCurrentAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlyList<CalculationResultRow>>(
                _runValue is { } value && call.ArgAt<long>(0) == s.Source.DocumentId ? [new CalculationResultRow(1, CalculatedKey, s.MonthCode, value, 1, null, s.Source.TableInstanceId)] : []));
        return results;
    }

    private async Task<SourceDocumentComposition> ReadAsync(
        Scene s, SourceDocumentCompositionCache? cache, ReadCounter? counter = null, bool approvedOnly = false)
    {
        await using var db = counter is null ? sql.CreateContext() : sql.CreateContext(counter);
        return await new SourceDocumentCompositionReader(db, StoredResults(s), s.TemplateCode, cache)
            .ReadCompositionAsync(approvedOnly, CancellationToken.None, s.Source.ProjectId);
    }

    private static void AssertSame(SourceDocumentComposition expected, SourceDocumentComposition actual) => Assert.Equal(Text(expected), Text(actual));

    private static string Text(SourceDocumentComposition c)
        => string.Join('\n', c.Rows.Select(r => r.ToString())) + "|" + string.Join(',', c.Years.Order()) + "|" + string.Join(',', c.EmptyMonths);

    private async Task ExecAsync(string text)
    {
        await using var db = sql.CreateContext();
#pragma warning disable EF1002 // Test text built from numbers.
        await db.Database.ExecuteSqlRawAsync(text);
#pragma warning restore EF1002
    }

    /// <summary>Statements that list the source instances and statements that read cells; shared by parallel branches.</summary>
    private sealed class ReadCounter : DbCommandInterceptor
    {
        private int _instances;
        private int _cells;

        public int InstanceReads => Volatile.Read(ref _instances);

        public int CellReads => Volatile.Read(ref _cells);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (command.CommandText.Contains("[doc].[TableInstance]", StringComparison.Ordinal)
                && command.CommandText.Contains("[ExcludeFromSources]", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _instances);
            }

            if (command.CommandText.Contains("[doc].[CellValue]", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _cells);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
