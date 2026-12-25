// tests/Ecr.Infrastructure.Tests/Persistence/ChangedCellMarksTests.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-source-changed-cells-in-grid: the read of the marks costs two commands whatever there is, one when nothing has come since, looks at a limited number of records and
/// says so, and never takes the original of a sheet for its copy. What it finds is proven over HTTP (<c>CellsChangedSinceSubmissionApiTests</c>).
/// </summary>
[Collection("SqlServer")]
public sealed class ChangedCellMarksTests(SqlServerFixture sql)
{
    private static readonly DateTime Submitted = new(2021, 6, 12, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(300, 1)]
    [InlineData(1, 12)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task Two_commands_whatever_the_number_of_cells_and_months_and_one_until_something_comes(int cells, int months)
    {
        var (doc, db) = await ArrangeAsync(cells);
        await using var _ = db;
        await WriteAsync(db, doc, [.. Enumerable.Range(0, cells).Select(row => Cell(doc, row, 1, "1", "2"))]);
        IReadOnlyList<SubmittedMonthColumns> scope =
        [
            .. Enumerable.Range(0, months).Select(m => new SubmittedMonthColumns(doc.PeriodKey.Value + m, Submitted.AddMinutes(-m), doc.ColumnDefIds)),
        ];

        using var counter = new SqlClientCommandCounter(new CommandTally(), command => IsOf(command, doc));
        using var cache = new ChangedCellMarkCache();
        var read = await Store(db, cache).ReadChangedCellsAsync(doc.DocumentId, null, scope, 2000, CancellationToken.None);
        Assert.Equal((cells, false), (read.Stored.Count, read.MoreStored));
        Assert.Equal(2, counter.Tally.Snapshot().Total);

        // Another person who sees the same columns: only the cheap question.
        Assert.Same(read, await Store(db, cache).ReadChangedCellsAsync(doc.DocumentId, null, scope, 2000, CancellationToken.None));
        Assert.Equal(3, counter.Tally.Snapshot().Total);

        // Who sees fewer columns has an own answer.
        IReadOnlyList<SubmittedMonthColumns> narrow = [.. scope.Select(m => m with { ColumnDefIds = [doc.ColumnDefIds[0]] })];
        Assert.Empty((await Store(db, cache).ReadChangedCellsAsync(doc.DocumentId, null, narrow, 2000, CancellationToken.None)).Stored);

        // A new number: read again.
        await WriteAsync(db, doc, Cell(doc, 0, 2, "2", "3") with { NewValue = "1" });
        Assert.Equal(cells - 1, (await Store(db, cache).ReadChangedCellsAsync(doc.DocumentId, null, scope, 2000, CancellationToken.None)).Stored.Count);
    }

    /// <summary>The cache has a ceiling in cells, whatever is put into it.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public void The_cache_never_holds_more_cells_than_its_ceiling()
    {
        using var cache = new ChangedCellMarkCache();
        var cell = new ChangedStoredCell(202601, "T", "R", "C", "1", Submitted, null, (1, 1, 1));
        var entry = new ChangedCells(
            [.. Enumerable.Repeat(cell, 1999)], false, [], new Dictionary<long, IReadOnlyDictionary<string, string?>>(), 0);
        for (var i = 0; i < 400; i++)
        {
            cache.Set(i.ToString(CultureInfo.InvariantCulture), entry);
        }

        Assert.InRange(cache.Count, 1, (int)(ChangedCellMarkCache.SizeLimit / 2000));
    }

    /// <summary>A long text weighs as many cells as it takes memory: a hundred answers with a text of a million characters aren't all kept.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public void The_ceiling_of_the_cache_counts_the_length_of_the_texts()
    {
        const int length = 1_000_000;
        using var cache = new ChangedCellMarkCache();
        var text = new string('x', length);
        var inCell = new ChangedCells(
            [new ChangedStoredCell(202601, "T", "R", "C", text, Submitted, null, (1, 1, 1))], false, [],
            new Dictionary<long, IReadOnlyDictionary<string, string?>>(), 0);
        var inRow = new ChangedCells(
            [], false, [], new Dictionary<long, IReadOnlyDictionary<string, string?>> { [1] = new Dictionary<string, string?> { ["1"] = text } }, 0);
        for (var i = 0; i < 100; i++)
        {
            cache.Set(i.ToString(CultureInfo.InvariantCulture), i % 2 == 0 ? inCell : inRow);
        }

        // 50 MB hold 25 texts of 2 MB.
        Assert.InRange(cache.Count, 1, 25);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_full_window_is_said_and_the_submitted_value_older_than_it_is_still_found()
    {
        var (doc, db) = await ArrangeAsync(3);
        await using var _ = db;
        await WriteAsync(
            db, doc, Cell(doc, 0, 1, "a", "b"), Cell(doc, 1, 2, "c", "d"), Cell(doc, 2, 3, "g", "h"), Cell(doc, 2, 4, "h", "g"),
            Cell(doc, 0, 5, "b", "e"));
        IReadOnlyList<SubmittedMonthColumns> scope = [new(doc.PeriodKey.Value, Submitted, doc.ColumnDefIds)];

        var window = await Store(db).ReadChangedCellsAsync(doc.DocumentId, null, scope, 2, CancellationToken.None);
        var all = await Store(db).ReadChangedCellsAsync(doc.DocumentId, null, scope, 100, CancellationToken.None);

        // The newest two records: one cell, submitted as «a»; the other one is the submitted value again.
        Assert.Equal(("a", true), (Assert.Single(window.Stored).SubmittedValue, window.MoreStored));
        Assert.Equal(["a", "c"], all.Stored.OrderBy(c => c.Order.Row).Select(c => c.SubmittedValue));
        Assert.False(all.MoreStored);
        Assert.All(all.Stored, c => Assert.Equal("SRC-A", c.Source));

        // The copy of the sheet has none of the changes of the original.
        Assert.Empty((await Store(db).ReadChangedCellsAsync(doc.DocumentId, 1, scope, 100, CancellationToken.None)).Stored);
    }

    /// <summary>
    /// The changes of the other sheets of the document don't push a change of this one out of sight, however many of them are newer: the
    /// columns are told apart in the indexes, before anything is counted.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_change_is_found_behind_any_number_of_newer_ones_of_other_sheets()
    {
        const int others = 10_500;
        var (doc, db) = await ArrangeAsync(3);
        await using var _ = db;
        IReadOnlyList<SubmittedMonthColumns> scope = [new(doc.PeriodKey.Value, Submitted, [doc.ColumnDefIds[1]])];
        await WriteAsync(db, doc, Cell(doc, 0, 1, "1", "2"));
        await WriteAsync(db, doc, [.. Enumerable.Range(0, others).Select(n =>
        {
            var record = Cell(doc, 1, 2 + n, "1", "2");
            return record with { Address = record.Address with { ColumnDefId = doc.ColumnDefIds[0] } };
        })]);

        var read = await Store(db).ReadChangedCellsAsync(doc.DocumentId, null, scope, 2000, CancellationToken.None);

        Assert.Equal((1, false), (read.Stored.Count, read.MoreStored));
    }

    /// <summary>A row is deleted: its frame isn't counted any more, not even from the kept answer.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_deleted_row_is_not_counted_from_the_kept_answer()
    {
        var (doc, db) = await ArrangeAsync(2);
        await using var _ = db;
        await WriteAsync(db, doc, Cell(doc, 0, 1, "1", "2"), Cell(doc, 1, 1, "1", "2"));
        IReadOnlyList<SubmittedMonthColumns> scope = [new(doc.PeriodKey.Value, Submitted, doc.ColumnDefIds)];
        using var cache = new ChangedCellMarkCache();
        Assert.Equal(2, (await Store(db, cache).ReadChangedCellsAsync(doc.DocumentId, null, scope, 2000, CancellationToken.None)).Stored.Count);

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {doc.PeriodKey.Value} AND Id = {doc.RowIds[0]}");

        Assert.Single((await Store(db, cache).ReadChangedCellsAsync(doc.DocumentId, null, scope, 2000, CancellationToken.None)).Stored);
    }

    /// <summary>
    /// Ten people open the sheet at the same moment after a change: each asks the cheap question, one of them reads, all get that answer.
    /// Twenty rounds, each with an empty cache: the moments fall differently every time.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task Ten_askers_at_once_cost_one_read()
    {
        const int askers = 10;
        const int rounds = 20;
        var (doc, db) = await ArrangeAsync(3);
        await using var _ = db;
        await WriteAsync(db, doc, Cell(doc, 0, 1, "1", "2"), Cell(doc, 1, 1, "1", "2"));
        IReadOnlyList<SubmittedMonthColumns> scope = [new(doc.PeriodKey.Value, Submitted, doc.ColumnDefIds)];
        using var counter = new SqlClientCommandCounter(new CommandTally(), command => IsOf(command, doc));

        for (var round = 1; round <= rounds; round++)
        {
            counter.Tally.Reset();
            using var cache = new ChangedCellMarkCache();
            var answers = await Task.WhenAll(Enumerable.Range(0, askers).Select(asker => Task.Run(
                () => Store(db, cache).ReadChangedCellsAsync(doc.DocumentId, null, scope, 2000, CancellationToken.None))));

            Assert.All(answers, a => Assert.Same(answers[0], a));
            Assert.Equal((round, askers + 1), (round, counter.Tally.Snapshot().Total));

            // The next asker after a save has the state after it.
            await WriteAsync(db, doc, Cell(doc, 2, 1 + round, round % 2 == 1 ? "1" : "2", round % 2 == 1 ? "2" : "1"));
            var next = await Store(db, cache).ReadChangedCellsAsync(doc.DocumentId, null, scope, 2000, CancellationToken.None);
            Assert.Equal(round % 2 == 1 ? 3 : 2, next.Stored.Count);
        }
    }

    /// <summary>People still enter the next month: without rules the kept answer for the submitted month stays good.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task An_entry_in_a_month_that_is_not_submitted_costs_no_read()
    {
        var (doc, db) = await ArrangeAsync(2);
        await using var _ = db;
        await WriteAsync(db, doc, Cell(doc, 0, 1, "1", "2"));
        IReadOnlyList<SubmittedMonthColumns> scope = [new(doc.PeriodKey.Value, Submitted, doc.ColumnDefIds)];
        using var cache = new ChangedCellMarkCache();
        var read = await Store(db, cache).ReadChangedCellsAsync(doc.DocumentId, null, scope, 2000, CancellationToken.None);

        var other = Cell(doc, 1, 2, "1", "2");
        await WriteAsync(db, doc, other with { Address = other.Address with { PeriodKey = new PeriodKey(doc.PeriodKey.Value + 1) } });

        Assert.Same(read, await Store(db, cache).ReadChangedCellsAsync(doc.DocumentId, null, scope, 2000, CancellationToken.None));
    }

    /// <summary>The one who reads goes away: those who wait get their answer all the same, from one of them.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_reader_who_goes_away_takes_nobody_along()
    {
        using var cache = new ChangedCellMarkCache();
        using var gone = new CancellationTokenSource();
        var entry = new ChangedCells([], false, [], new Dictionary<long, IReadOnlyDictionary<string, string?>>(), 0);
        var reads = 0;
        var first = cache.GetOrReadAsync(
            "k",
            1,
            async () =>
            {
                await Task.Delay(Timeout.Infinite, gone.Token);
                return entry;
            },
            gone.Token);
        var waiting = Enumerable.Range(0, 5).Select(_ => cache.GetOrReadAsync("k", 1, ReadAsync, CancellationToken.None)).ToArray();
        Assert.All(waiting, w => Assert.False(w.IsCompleted));

        await gone.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.All(await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(30)), a => Assert.Same(entry, a));
        Assert.Equal(1, reads);

        async Task<ChangedCells> ReadAsync()
        {
            Interlocked.Increment(ref reads);
            await Task.Yield();
            return entry;
        }
    }

    /// <summary>A read that fails is said to all who wait for it and isn't kept: the next one who asks reads again.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task A_failed_read_is_not_kept()
    {
        using var cache = new ChangedCellMarkCache();
        var entry = new ChangedCells([], false, [], new Dictionary<long, IReadOnlyDictionary<string, string?>>(), 0);
        var gate = new TaskCompletionSource<ChangedCells>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = cache.GetOrReadAsync("k", 1, () => gate.Task, CancellationToken.None);
        var second = cache.GetOrReadAsync("k", 1, () => Task.FromResult(entry), CancellationToken.None);
        Assert.False(second.IsCompleted);

        gate.SetException(new InvalidOperationException("The read failed."));

        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second);
        Assert.Same(entry, await cache.GetOrReadAsync("k", 1, () => Task.FromResult(entry), CancellationToken.None));
    }

    /// <summary>The rows that a rule asks about are read in one command, whatever the number of tables and rows.</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 40)]
    [InlineData(6, 2)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task Rows_of_the_rules_cost_one_command_for_all_tables(int tables, int rows)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202601, columnCount: 2, rowCount: rows, ct: CancellationToken.None);
        List<TestDocument> all = [doc];
        while (all.Count < tables)
        {
            all.Add(await builder.AddTableAsync(doc, TableLayoutKind.PerPeriodInstance, monthColumns: 0, columnCount: 2, rowCount: rows));
        }

        await using var db = builder.CreateContext();
        var columns = await ArrangeResultsAsync(db, all);
        IReadOnlyList<SubmittedMonthColumns> scope = [new(doc.PeriodKey.Value, Submitted, columns)];

        Measuring.Value = true;
        ChangedCells read;
        using var counter = new SqlClientCommandCounter(
            new CommandTally(), command => Measuring.Value && command.CommandText.Contains("[CellValue]", StringComparison.Ordinal));
        try
        {
            read = await new AuditReader(db, cells: new NormalizedCellStore(db))
                .ReadChangedCellsAsync(doc.DocumentId, null, scope, 2000, CancellationToken.None);
        }
        finally
        {
            Measuring.Value = false;
        }

        Assert.Equal(tables * rows, read.Results.Count);
        Assert.Equal(all.SelectMany(t => t.RowIds).Order(), read.RowTexts.Keys.Order());
        Assert.All(read.RowTexts.Values, texts => Assert.Contains("A", texts.Values));
        Assert.Equal(1, counter.Tally.Snapshot().Total);
    }

    /// <summary>
    /// Ten submitted months of a sheet with thousands of columns and hundreds of bindings: which bindings have changed is found without reading
    /// the columns again for each binding, whichever sheet the kept plan was made for.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task The_columns_are_not_read_again_for_each_binding(bool planOfASheetWithoutBindings)
    {
        const int bindings = 400;
        var (doc, db) = await ArrangeAsync(1);
        await using var _ = db;
        var (plain, other) = await ArrangeAsync(1);
        await using var __ = other;
        var column = await ArrangeBindingsAsync(db, doc, bindings);
        await db.Database.ExecuteSqlRawAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;");
        if (planOfASheetWithoutBindings)
        {
            await Store(db).ReadChangedCellsAsync(plain.DocumentId, null, Months(plain.ColumnDefIds), 2000, CancellationToken.None);
        }

        var before = await PagesOfTheBindingsAsync(db);
        var read = await Store(db).ReadChangedCellsAsync(doc.DocumentId, null, Months([.. doc.ColumnDefIds, column]), 2000, CancellationToken.None);
        var after = await PagesOfTheBindingsAsync(db);

        Assert.Equal((0, 0, 0), (read.Stored.Count, read.Results.Count, read.ResultsNotCompared));
        Assert.Equal(1, after.Runs - before.Runs);

        // One pass over the months and columns is about a hundred pages, and a few for each binding are fair; a pass for each is tens of thousands.
        Assert.InRange(after.Pages - before.Pages, 0, 10 * bindings);

        // The numbers beyond the columns of the sheet are nobody's.
        static IReadOnlyList<SubmittedMonthColumns> Months(IReadOnlyList<int> columns) =>
        [
            .. Enumerable.Range(0, 10).Select(m => new SubmittedMonthColumns(
                202601 + m, Submitted.AddDays(m), [.. columns, .. Enumerable.Range(1, 3_000).Select(i => int.MaxValue - i)])),
        ];
    }

    /// <summary>Bindings of one calculated column, none of them ever changed.</summary>
    private static async Task<int> ArrangeBindingsAsync(EcrDbContext db, TestDocument doc, int count)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Many bindings" });
        var methodology = new Methodology(EcrCode.Create($"CMB{tag}"), name);
        var column = new ColumnDef(doc.TableDefId, EcrCode.Create($"CB_{doc.TableDefId}"), name, 100, CellDataType.Calculated);
        db.Methodologies.Add(methodology);
        db.ColumnDefs.Add(column);
        await db.SaveChangesAsync();
        db.CalculationBindings.AddRange(Enumerable.Range(1, count).Select(i => new CalculationBinding(
            doc.TableDefId, column.Id, methodology.Id, $"OUT_{i.ToString(CultureInfo.InvariantCulture)}", "{}")));
        await db.SaveChangesAsync();
        return column.Id;
    }

    /// <summary>Pages read by the two statements that compare the bindings with those of the submission, and how often the first one ran.</summary>
    /// <remarks>Only the plans of this database are opened, as <see cref="PlanCache"/> does: the text of another one's opens that database.</remarks>
    private static async Task<BindingPages> PagesOfTheBindingsAsync(EcrDbContext db)
        => Assert.Single(await db.Database.SqlQueryRaw<BindingPages>(
            """
            SET NOCOUNT ON;
            DECLARE @own TABLE (plan_handle varbinary(64) PRIMARY KEY);
            INSERT @own
            SELECT cp.plan_handle
              FROM sys.dm_exec_cached_plans AS cp
             CROSS APPLY sys.dm_exec_plan_attributes(cp.plan_handle) AS a
             WHERE a.attribute = N'dbid' AND TRY_CONVERT(int, a.value) = DB_ID();

            DECLARE @stats TABLE (sql_handle varbinary(64), total_logical_reads bigint, execution_count bigint, first_char int, last_char int);
            INSERT @stats
            SELECT qs.sql_handle, qs.total_logical_reads, qs.execution_count, qs.statement_start_offset, qs.statement_end_offset
              FROM sys.dm_exec_query_stats AS qs
              JOIN @own AS o ON o.plan_handle = qs.plan_handle
             WHERE qs.statement_end_offset > 0;

            SELECT ISNULL(SUM(q.total_logical_reads), 0) AS Pages,
                   ISNULL(SUM(CASE WHEN CHARINDEX(N'INSERT INTO @changed ', q.Statement) > 0 THEN q.execution_count ELSE 0 END), 0) AS Runs
              FROM (SELECT s.total_logical_reads, s.execution_count,
                           SUBSTRING(st.text, s.first_char / 2 + 1, (s.last_char - s.first_char) / 2 + 1) AS Statement
                      FROM @stats AS s
                     CROSS APPLY sys.dm_exec_sql_text(s.sql_handle) AS st) AS q
             WHERE CHARINDEX(N'dm_exec_query_stats', q.Statement) = 0
               AND (CHARINDEX(N'INSERT INTO @changed ', q.Statement) > 0 OR CHARINDEX(N'INSERT INTO @off ', q.Statement) > 0)
            """).ToListAsync());

    private sealed record BindingPages(long Pages, long Runs);

    private static readonly AsyncLocal<bool> Measuring = new();

    /// <summary>
    /// One binding, two submitted months, a record of a change after each submission: a month is compared with the first record after its own
    /// submission, not with the first one there is.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-source-changed-cells-in-grid")]
    public async Task Each_month_has_its_own_first_change_of_a_binding(bool switchedOffBeforeTheSecond)
    {
        const int second = 202602;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202601, columnCount: 2, rowCount: 1, ct: CancellationToken.None);
        await builder.AddPeriodInstanceAsync(doc, new PeriodKey(second));
        await using var db = builder.CreateContext();
        var columns = await ArrangeResultsAsync(db, [doc], forEveryRow: true, second);
        var binding = await db.CalculationBindings.SingleAsync(b => b.TableDefId == doc.TableDefId);

        // On today. The record between the submissions is the first one for January, the last record the first one for February.
        await RecordAsync(Submitted.AddHours(5), wasActive: !switchedOffBeforeTheSecond);
        await RecordAsync(Submitted.AddHours(15), wasActive: switchedOffBeforeTheSecond);
        IReadOnlyList<SubmittedMonthColumns> scope = [new(202601, Submitted, columns), new(second, Submitted.AddHours(10), columns)];

        var read = await Store(db).ReadChangedCellsAsync(doc.DocumentId, null, scope, 2000, CancellationToken.None);

        // Where the binding was off, the submitted number isn't known; the other month is compared.
        Assert.Equal([switchedOffBeforeTheSecond ? second : 202601], read.Results.Select(c => c.PeriodKey));
        Assert.Equal(1, read.ResultsNotCompared);

        Task RecordAsync(DateTime at, bool wasActive)
            => new AuditWriter(db).WriteStructureChangeAsync(
                new StructureChangeRecord(
                    at, TemplateVersionId: 0, "cfg.CalculationBinding", binding.Id, ChangeClass.Guarded, "Update",
                    JsonSerializer.Serialize(new { matchJson = "{}", isActive = wasActive }),
                    JsonSerializer.Serialize(new { matchJson = "{}", isActive = !wasActive }),
                    ChangeReason: null, ChangedByUserId: 1, CorrelationId: null),
                CancellationToken.None);
    }

    /// <summary>
    /// In every table a calculated column with a rule (or for every row), submitted as 1 and calculated again as 2, in the month of the document
    /// and in <paramref name="otherMonths"/>.
    /// </summary>
    private static async Task<List<int>> ArrangeResultsAsync(
        EcrDbContext db, List<TestDocument> tables, bool forEveryRow = false, params int[] otherMonths)
    {
        const string output = "OUT_CSS";
        var doc = tables[0];
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Changed cells" });
        var methodology = new Methodology(EcrCode.Create($"CMT{tag}"), name);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Submitted);
        db.MethodologyVersions.Add(version);
        var columns = new List<int>();
        foreach (var table in tables)
        {
            var column = new ColumnDef(table.TableDefId, EcrCode.Create($"CC_{table.TableDefId}"), name, 100, CellDataType.Calculated);
            db.ColumnDefs.Add(column);
            await db.SaveChangesAsync();
            db.CalculationBindings.Add(new CalculationBinding(
                table.TableDefId, column.Id, methodology.Id, output,
                forEveryRow ? "{}" : $"{{\"{table.ColumnDefIds[0].ToString(CultureInfo.InvariantCulture)}\":\"A\"}}"));
            columns.Add(column.Id);
            foreach (var row in table.RowIds)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, IsCalculated, IsEmpty)
                    VALUES ({doc.PeriodKey.Value}, {row}, {table.ColumnDefIds[0]}, {table.TableDefId}, {"A"}, 0, 0)
                    """);
            }
        }

        await db.SaveChangesAsync();
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        foreach (var (month, finished, value) in otherMonths.Prepend(doc.PeriodKey.Value)
                     .SelectMany(m => new[] { (m, Submitted.AddHours(-1), 1m), (m, Submitted.AddDays(1), 2m) }))
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.CalculationRun SET Status = {CalculationRun.SupersededStatus} WHERE DocumentId = {doc.DocumentId} AND PeriodKey = {month} AND Status = {CalculationRun.CurrentStatus}");
            var run = new CalculationRun(doc.ProjectId, month, triggeredByUserId: null, finished.AddMinutes(-1), doc.DocumentId);
            run.Complete("Succeeded", finished, "{}", errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            foreach (var table in tables)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO calc.CalculationResult
                        (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
                    SELECT NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {version.Id}, tr.PeriodKey, {doc.DocumentId}, tr.RowKey, {output}, {value},
                           {unit}, tr.TableInstanceId
                      FROM doc.TableInstance AS ti
                      JOIN doc.TableRow AS tr ON tr.PeriodKey = ti.PeriodKey AND tr.TableInstanceId = ti.Id
                     WHERE ti.PeriodKey = {month} AND ti.DocumentId = {doc.DocumentId} AND ti.TableDefId = {table.TableDefId}
                    """);
            }
        }

        return columns;
    }

    private static bool IsOf(System.Data.Common.DbCommand command, TestDocument doc)
        => command.Parameters.Contains("@documentId")
           && Convert.ToInt64(command.Parameters["@documentId"].Value, CultureInfo.InvariantCulture) == doc.DocumentId;

    private static AuditReader Store(EcrDbContext db, ChangedCellMarkCache? cache = null) => new AuditReader(db, changedCells: cache);

    private async Task<(TestDocument Doc, EcrDbContext Db)> ArrangeAsync(int rows)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(periodKey: 202601, columnCount: 2, rowCount: rows, ct: CancellationToken.None);
        return (doc, builder.CreateContext());
    }

    private static Task WriteAsync(EcrDbContext db, TestDocument doc, params CellChangeRecord[] records)
        => new AuditWriter(db).WriteCellChangesAsync([.. records.Select(r => r with { DocumentId = doc.DocumentId })], CancellationToken.None);

    private static CellChangeRecord Cell(TestDocument doc, int row, int minutes, string? old, string? now)
        => new(
            Submitted.AddMinutes(minutes), new CellAddress(doc.PeriodKey, doc.RowIds[row], doc.ColumnDefIds[1]), doc.DocumentId, $"R{row}", old,
            now, ChangedByUserId: 1, CellChangeOrigins.Integration, IsLateEdit: false, CorrelationId: null, Reason: "SRC-A");
}
