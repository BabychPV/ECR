// tests/Ecr.Infrastructure.Tests/Persistence/ArchivedYearOwnerMonthTests.cs
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// archived-year-owner-month: a year layout stores one number per cell, in the month that owns the column; the copies in the other months
/// may be old. After the year has gone to the archive the table must show the same numbers as before, whichever month is opened, and a
/// returned year holds exactly the cells it had.
/// </summary>
/// <remarks>The year 2055 belongs to this class only: the archive procedures work on whole partitions.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "archived-year-owner-month")]
public sealed class ArchivedYearOwnerMonthTests(SqlServerFixture sql, ITestOutputHelper output) : IDisposable
{
    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();
    private const int First = 205501;
    private const int May = 205505;
    private const int September = 205509;
    private const int Last = 205512;
    private static readonly int[] Opened = [First, May, September];

    private readonly MemoryCache _memory = new(new MemoryCacheOptions());

    public void Dispose() => _memory.Dispose();

    /// <summary>All four ways to read a table, the long report view, and the year brought back.</summary>
    [Fact]
    public async Task An_archived_year_shows_the_number_of_the_month_that_owns_the_column()
    {
        var s = await ArrangeAsync();
        try
        {
            var before = await ShownAsync(s);
            Assert.Equal(s.Expected, before[$"slice {May}"]);
            var reportBefore = await ReportAsync(s);
            var storedBefore = await StoredAsync(s, "doc");

            await ArchiveAsync(s);
            Assert.Equal("", await StoredAsync(s, "doc"));
            Assert.Equal(storedBefore, await StoredAsync(s, "arc"));

            Assert.Equal(Text(before), Text(await ShownAsync(s)));
            Assert.Equal(reportBefore, await ReportAsync(s));

            await RestoreAsync(s);
            Assert.Equal(storedBefore, await StoredAsync(s, "doc"));
            Assert.Equal(Text(before), Text(await ShownAsync(s)));
        }
        finally
        {
            await CleanupAsync(s);
        }
    }

    /// <summary>
    /// The typed report views (of the version and the stable one) have an archive part of their own: every month shows the numbers of
    /// January, before and after the year has gone to the archive. The view with rows by month shows each number once, in its own row.
    /// </summary>
    [Fact]
    public async Task The_typed_report_views_of_an_archived_year_show_the_number_of_the_owner_month()
    {
        var s = await ArrangeAsync();
        List<string> views = [];
        try
        {
            string template, shared, january, table;
            await using (var db = sql.CreateContext())
            {
                (await db.TemplateVersions.SingleAsync(v => v.Id == s.Document.TemplateVersionId)).Publish(1, new DateTime(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc));
                await db.SaveChangesAsync();
                template = await db.Templates.Where(t => t.Id == s.Document.TemplateId).Select(t => t.Code).SingleAsync();
                var januaryId = s.Document.MonthColumnDefIds[0];
                shared = await db.ColumnDefs.Where(c => c.Id == s.Shared).Select(c => c.Code).SingleAsync();
                january = await db.ColumnDefs.Where(c => c.Id == januaryId).Select(c => c.Code).SingleAsync();
                table = await db.TableDefs.Where(t => t.Id == s.Document.TableDefId).Select(t => t.Code).SingleAsync();
                await new ReportViewGenerator(db).GenerateAsync(s.Document.TemplateVersionId, CancellationToken.None);
            }

            views = [.. (await ScalarAsync($"""
                SELECT STRING_AGG(CAST(v.name AS nvarchar(max)), '|') FROM sys.views AS v
                 WHERE v.schema_id = SCHEMA_ID(N'rpt') AND v.name LIKE N'v[_]{template}[_]%'
                   AND EXISTS (SELECT 1 FROM sys.columns AS c WHERE c.object_id = v.object_id AND c.name = N'{january}')
                """)).Split('|', StringSplitOptions.RemoveEmptyEntries)];

            // The view with rows by month has a shape of its own and is read below.
            var byMonth = Assert.Single(views, v => v.EndsWith("_mm", StringComparison.Ordinal));
            views.Remove(byMonth);
            Assert.True(views.Count >= 2, $"views found: {string.Join(", ", views)}");

            var expected = string.Join("; ", Opened.Select(p => $"{p} 11.00 31.00"));
            var before = await WideAsync();
            Assert.Equal(2, before.Count(x => x == expected));

            // The other views with this column show one month of the year; it has the same numbers.
            Assert.All(before, x => Assert.True(x.Length > 0 && expected.Contains(x, StringComparison.Ordinal), x));

            // Rows by month: every number once, so that a sum doesn't double. The columns common to the year (and those of a month under
            // their old names) are in the row of the year, _Month 0; the number of a month is in its row, in the column named after the
            // table. A month without a sheet of its own has its row in the first month of the year.
            const string rowsByMonth =
                "205501 0 11.00 31.00 -; 205501 1 - - 31.00; 205501 2 - - -; 205501 3 - - -; 205501 4 - - -; 205501 6 - - -; 205501 7 - - -; "
                + "205501 8 - - -; 205501 10 - - -; 205501 11 - - -; 205501 12 - - -; 205505 5 - - 41.00; 205509 9 - - 51.00";
            Assert.Equal(rowsByMonth, await RowsByMonthAsync());

            await ArchiveAsync(s);

            Assert.Equal(before, await WideAsync());
            Assert.Equal(rowsByMonth, await RowsByMonthAsync());

            Task<string> RowsByMonthAsync()
                => ScalarAsync($"""
                    SELECT STRING_AGG(CONCAT(_PeriodKey, ' ', _Month, ' ', ISNULL(CONVERT(varchar(40), CAST([{shared}] AS decimal(18, 2))), '-'), ' ',
                                             ISNULL(CONVERT(varchar(40), CAST([{january}] AS decimal(18, 2))), '-'), ' ',
                                             ISNULL(CONVERT(varchar(40), CAST([{table}] AS decimal(18, 2))), '-')), '; ')
                           WITHIN GROUP (ORDER BY _PeriodKey, _Month)
                      FROM rpt.[{byMonth}] WHERE _DocumentId = {s.Document.DocumentId}
                    """);

            async Task<List<string>> WideAsync()
            {
                var rows = new List<string>();
                foreach (var view in views)
                {
                    rows.Add(await ScalarAsync($"""
                        SELECT STRING_AGG(CONCAT(_PeriodKey, ' ', CAST([{shared}] AS decimal(18, 2)), ' ', CAST([{january}] AS decimal(18, 2))), '; ')
                               WITHIN GROUP (ORDER BY _PeriodKey)
                          FROM rpt.[{view}] WHERE _DocumentId = {s.Document.DocumentId}
                        """));
                }

                return rows;
            }
        }
        finally
        {
            await CleanupAsync(s);
            await ExecuteAsync($"UPDATE cfg.TemplateVersion SET Status = 0 WHERE Id = {s.Document.TemplateVersionId}");
        }
    }

    /// <summary>
    /// A return that stopped half way leaves a part of the year among the live tables, and the archive stays the source: the owner
    /// is then read from the archive too, not from the part.
    /// </summary>
    [Fact]
    public async Task A_half_returned_year_takes_the_owner_from_the_archive()
    {
        var s = await ArrangeAsync();
        try
        {
            var before = await ShownAsync(s);
            await ArchiveAsync(s);

            await using (var db = sql.CreateContext())
            {
                var now = new DateTime(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
                foreach (var period in new[] { First, May })
                {
                    var (instance, row) = s.Months[period];
                    db.TableInstances.Add(new TableInstance(new PeriodKey(period), instance, s.Document.DocumentId, s.Document.TableDefId, now));
                    db.TableRows.Add(new TableRow(new PeriodKey(period), row, instance, RowKey.Create(s.RowKey), 1, now));
                    db.CellValues.Add(new CellValue(
                        new CellAddress(new PeriodKey(period), row, s.Shared), s.Document.TableDefId, new CellValueData { ValueNumeric = 777m }));
                }

                await db.SaveChangesAsync();
            }

            var half = await ShownAsync(s);
            Assert.Equal(before[$"slice {May}"], half[$"slice {May}"]);
            Assert.Equal(before[$"slices {May}"], half[$"slices {May}"]);
        }
        finally
        {
            // The part goes first, whatever the test has shown: the procedure refuses to bring a year back over rows that differ.
            await ExecuteAsync($"""
                DELETE FROM doc.CellValue WHERE PeriodKey IN ({First}, {May}) AND TableDefId = {s.Document.TableDefId};
                DELETE r FROM doc.TableRow AS r WHERE r.PeriodKey IN ({First}, {May})
                   AND r.TableInstanceId IN ({s.Months[First].Instance}, {s.Months[May].Instance});
                DELETE FROM doc.TableInstance WHERE PeriodKey IN ({First}, {May}) AND DocumentId = {s.Document.DocumentId};
                """);
            await CleanupAsync(s);
        }
    }

    /// <summary>The price of a month of an archived year: the same commands for one row and for forty; the reads are printed.</summary>
    [Fact]
    public async Task An_archived_month_is_read_with_the_same_commands_for_any_number_of_rows()
    {
        var one = await CommandsAsync(rows: 1);
        var forty = await CommandsAsync(rows: 40);

        Assert.True(one > 0, "the commands were not seen");
        Assert.Equal(one, forty);
    }

    /// <summary>A live year stays free: also a sheet copy and a project that is not monthly, which have no owner months, ask the archive nothing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_live_table_without_owner_months_does_not_ask_the_archive(bool sheetCopy)
    {
        var s = await ArrangeAsync();
        try
        {
            await using (var db = sql.CreateContext())
            {
                if (sheetCopy)
                {
                    var original = new DocumentSheet(s.Document.DocumentId, s.Document.SheetDefId);
                    db.DocumentSheets.Add(original);
                    await db.SaveChangesAsync();
                    var copy = original.CreateCopy(2);
                    db.DocumentSheets.Add(copy);
                    await db.SaveChangesAsync();
                    var instance = s.Months[May].Instance;
                    await db.TableInstances.Where(i => i.PeriodKeyValue == May && i.Id == instance)
                        .ExecuteUpdateAsync(u => u.SetProperty(i => i.SheetCopyId, copy.Id));
                }
                else
                {
                    await db.Projects.Where(p => p.Id == s.Document.ProjectId)
                        .ExecuteUpdateAsync(u => u.SetProperty(p => p.PeriodKind, PeriodKind.Quarterly));
                }
            }

            foreach (var known in new[] { false, true })
            {
                IReadOnlyList<CellRecord> cells = [];
                var sent = await SentAsync(async store => cells = known
                    ? await store.ReadSliceAsync(s.Months[May].Instance, new PeriodKey(May), CancellationToken.None)
                    : await store.ReadSliceAsync(s.Months[May].Instance, CancellationToken.None));

                // The month keeps its own numbers: nothing is taken from January.
                Assert.Equal(12m, cells.Single(c => c.Address.ColumnDefId == s.Shared).Value.ValueNumeric);
                Assert.NotEmpty(sent);
                Assert.DoesNotContain(sent, x => x.Text.Contains("arc.", StringComparison.Ordinal));
            }
        }
        finally
        {
            await CleanupAsync(s);
        }
    }

    // ───────────────────────────── helpers ─────────────────────────────

    /// <summary>The commands that a read by a new store sends.</summary>
    private async Task<List<(string Text, List<SqlParameter> Parameters)>> SentAsync(Func<MonthRoutedCellStore, Task> read)
    {
        var sent = new List<(string Text, List<SqlParameter> Parameters)>();
        await using var db = sql.CreateContext();
        var store = await StoreAsync(db);
        using var counter = new SqlClientCommandCounter(new CommandTally(), c =>
        {
            if (Measuring.Value is { Value: true })
            {
                sent.Add((c.CommandText, [.. c.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            }

            return true;
        });
        Measuring.Value = new StrongBox<bool>(true);
        try
        {
            await read(store);
        }
        finally
        {
            Measuring.Value = null;
        }

        return sent;
    }

    /// <summary>Commands of one opened month of an archived year; every row shows the numbers of January.</summary>
    private async Task<int> CommandsAsync(int rows)
    {
        var s = await ArrangeAsync(rows);
        try
        {
            await ArchiveAsync(s);
            IReadOnlyList<CellRecord> cells = [];
            var sent = await SentAsync(async store
                => cells = await store.ReadSliceAsync(s.Months[May].Instance, new PeriodKey(May), CancellationToken.None));

            Assert.Equal(rows, cells.Count(c => c.Address.ColumnDefId == s.Shared && c.Value.ValueNumeric == 11m));
            foreach (var (text, parameters) in sent.Where(x => x.Text.Contains("arc.", StringComparison.Ordinal)))
            {
                output.WriteLine($"{rows} row(s): {await ReadsAsync(text, parameters)}");
            }

            return sent.Count;
        }
        finally
        {
            await CleanupAsync(s);
        }
    }

    /// <summary>Reads per table of a recorded statement. ExecuteNonQuery: these messages do not reach an asynchronous reader.</summary>
    private async Task<string> ReadsAsync(string text, List<SqlParameter> parameters)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, args) => messages.Add(args.Message);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SET LANGUAGE us_english; SET STATISTICS IO ON;\n{text};\nSET STATISTICS IO OFF;";
        command.Parameters.AddRange([.. parameters]);
        await command.ExecuteNonQueryAsync();
        return string.Join(", ", messages
            .SelectMany(m => Regex.Matches(
                m, @"Table '(\w+)'\. Scan count \d+, logical reads (\d+).*?lob logical reads (\d+)", RegexOptions.None, TimeSpan.FromSeconds(5)))
            .Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}+{m.Groups[3].Value}"));
    }

    private sealed record Scene(
        TestDocument Document, string RowKey, int Shared, IReadOnlyDictionary<int, (long Instance, long Row)> Months, string Expected);

    /// <summary>
    /// One row in January, May and September. May holds old copies of everything it does not own: an entered and a calculated column
    /// shared by the year, the entered number of January and the calculated one of September.
    /// </summary>
    private async Task<Scene> ArrangeAsync(int rows = 1)
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, First, Last);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(
            May, columnCount: 3, rowCount: rows, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        var months = new Dictionary<int, (long Instance, long Row)> { [May] = (document.TableInstanceId, document.RowIds[0]) };
        var rowKey = "";
        IReadOnlyList<long> januaryRows = [];
        foreach (var period in new[] { First, September })
        {
            var added = await builder.AddPeriodInstanceAsync(document, new PeriodKey(period));
            months[period] = (added.TableInstanceId, added.RowIds[0]);
            rowKey = added.RowKeys[0];
            if (period == First)
            {
                januaryRows = added.RowIds;
            }
        }

        var shared = document.ColumnDefIds[1];
        var sharedCalculated = document.ColumnDefIds[2];
        var january = document.MonthColumnDefIds[0];
        var may = document.MonthColumnDefIds[4];
        var september = document.MonthColumnDefIds[8];
        await using var db = builder.CreateContext();
        await db.TemplateVersions.Where(v => v.Id == document.TemplateVersionId)
            .ExecuteUpdateAsync(u => u.SetProperty(v => v.Layout, TemplateLayout.YearWithMonthColumns));
        await db.ColumnDefs.Where(c => c.Id == sharedCalculated || c.Id == september)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.DataType, CellDataType.Calculated));

        Add(First, shared, 11m, false);
        Add(First, sharedCalculated, 21m, true);
        Add(First, january, 31m, false);
        Add(September, september, 51m, true);
        Add(May, may, 41m, false);

        // The old copies of May.
        Add(May, shared, 12m, false);
        Add(May, sharedCalculated, 22m, true);
        Add(May, january, 32m, false);
        Add(May, september, 52m, true);
        for (var i = 1; i < rows; i++)
        {
            foreach (var (period, row, value) in new[] { (First, januaryRows[i], 11m), (May, document.RowIds[i], 12m) })
            {
                db.CellValues.Add(new CellValue(
                    new CellAddress(new PeriodKey(period), row, shared), document.TableDefId, new CellValueData { ValueNumeric = value }));
            }
        }

        await db.SaveChangesAsync();

        var expected = Text([(shared, 11m, false), (sharedCalculated, 21m, true), (january, 31m, false), (may, 41m, false), (september, 51m, true)]);
        return new Scene(document, rowKey, shared, months, expected);

        void Add(int period, int column, decimal value, bool calculated) => db.CellValues.Add(
            new CellValue(
                new CellAddress(new PeriodKey(period), months[period].Row, column),
                document.TableDefId,
                new CellValueData { ValueNumeric = value, IsCalculated = calculated }));
    }

    /// <summary>What the table shows for each opened month, by each of the ways to read it. A new store every time: nothing cached.</summary>
    private async Task<Dictionary<string, string>> ShownAsync(Scene s)
    {
        var shown = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var db = sql.CreateContext();
        var store = await StoreAsync(db);
        foreach (var period in Opened)
        {
            var (instance, row) = s.Months[period];
            var key = new PeriodKey(period);
            var ct = CancellationToken.None;
            shown[$"slice {period}"] = Of(period, row, await store.ReadSliceAsync(instance, ct));
            shown[$"slice of the month {period}"] = Of(period, row, await store.ReadSliceAsync(instance, key, ct));
            shown[$"page {period}"] = Of(period, row, await store.ReadSliceOfRowsAsync(instance, key, new HashSet<long> { row }, ct));
            shown[$"slices {period}"] = Of(period, row, (await store.ReadSlicesAsync([instance], key, ct))[instance]);
        }

        // The tables of all months asked at once give, for each month, that month's own.
        long[] instances = [.. Opened.Select(p => s.Months[p].Instance)];
        foreach (var period in Opened)
        {
            var all = await store.ReadSlicesAsync(instances, new PeriodKey(period), CancellationToken.None);
            shown[$"all slices {period}"] = Of(period, s.Months[period].Row, all[s.Months[period].Instance]);
        }

        return shown;

        static string Of(int period, long row, IReadOnlyList<CellRecord> cells)
        {
            Assert.All(cells, c => Assert.Equal((period, row), (c.Address.PeriodKey.Value, c.Address.TableRowId)));
            return Text(cells.Select(c => (c.Address.ColumnDefId, c.Value.ValueNumeric, c.Value.IsCalculated)));
        }
    }

    private static string Text(IEnumerable<(int Column, decimal? Value, bool Calculated)> cells)
        => string.Join("; ", cells.OrderBy(c => c.Column).Select(c => string.Create(
            CultureInfo.InvariantCulture, $"{c.Column}={c.Value:0.##}{(c.Calculated ? " calculated" : "")}")));

    private static string Text(Dictionary<string, string> shown)
        => string.Join("\n", shown.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}: {x.Value}"));

    private async Task<MonthRoutedCellStore> StoreAsync(EcrDbContext db)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => sql.CreateContext());
        await using var provider = services.BuildServiceProvider();
        var registry = new TemplateLayoutRegistry(provider.GetRequiredService<IServiceScopeFactory>());
        await registry.RefreshAsync(CancellationToken.None);
        return new MonthRoutedCellStore(
            new NormalizedCellStore(db, new ArchiveAwareCellReader(db)),
            new MonthColumnRouter(db, new ConfigurationBuilder().Build(), registry),
            new MetadataCache(_memory, db),
            db);
    }

    /// <summary>The numbers of the long report view, a row per stored cell.</summary>
    private Task<string> ReportAsync(Scene s)
        => ScalarAsync($"""
            SELECT STRING_AGG(CAST(CONCAT(PeriodKey, ' ', ColumnCode, '=', CAST(ValueNumeric AS decimal(18, 2))) AS nvarchar(max)), '; ')
                   WITHIN GROUP (ORDER BY PeriodKey, ColumnCode)
              FROM rpt.v_DocumentCells WHERE DocumentId = {s.Document.DocumentId}
            """);

    /// <summary>The stored cells of the document: owners and copies.</summary>
    private Task<string> StoredAsync(Scene s, string schema)
        => ScalarAsync($"""
            SELECT STRING_AGG(CAST(CONCAT(PeriodKey, ' ', TableRowId, ' ', ColumnDefId, '=', CAST(ValueNumeric AS decimal(18, 2)), ' ', IsCalculated)
                   AS nvarchar(max)), '; ') WITHIN GROUP (ORDER BY PeriodKey, TableRowId, ColumnDefId)
              FROM {schema}.CellValue WHERE PeriodKey BETWEEN {First} AND {Last} AND TableDefId = {s.Document.TableDefId}
            """);

    /// <summary>The procedures move whole partitions, so every project with a period of this year is closed first.</summary>
    private Task ArchiveAsync(Scene s)
        => ExecuteAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT ProjectId FROM doc.Period WHERE PeriodKey BETWEEN {First} AND {Last});
            EXEC arc.usp_ArchiveYear @ProjectId = {s.Document.ProjectId}, @FromPeriodKey = {First}, @ToPeriodKey = {Last};
            """);

    private Task RestoreAsync(Scene s)
        => ExecuteAsync(
            $"EXEC arc.usp_RestoreYear @ProjectId = {s.Document.ProjectId}, @FromPeriodKey = {First}, @ToPeriodKey = {Last};");

    /// <summary>The archive is empty again, and the registry of year layouts of other tests does not see this version.</summary>
    private async Task CleanupAsync(Scene s)
    {
        if ((await StoredAsync(s, "arc")).Length > 0)
        {
            await RestoreAsync(s);
        }

        await ExecuteAsync($"UPDATE cfg.TemplateVersion SET Layout = 0 WHERE Id = {s.Document.TemplateVersionId}");
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        return await command.ExecuteScalarAsync() as string ?? "";
    }
}
