// tests/Ecr.Infrastructure.Tests/Persistence/SourceDocumentCompositionYearRangeTests.cs
using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-issues-year-panel-1s, part 2: the Issues panel reads the source composition of the asked years only, by key, and the shape
/// of the source template without the month columns of other templates. The answer is the all-years answer cut to these years.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "perf-issues-year-panel-1s")]
public sealed class SourceDocumentCompositionYearRangeTests(SqlServerFixture sql)
{
    private const int Year = 2095;
    private const int Months = 3;
    private const int Rows = 2;

    /// <summary>
    /// Two years, an older source document in the first year, a sheet copy, documents with the template named and not named
    /// (the main template of the project); instances per month or one for the year.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task The_years_asked_give_the_same_rows_as_all_years(bool monthly, bool templateNamed)
    {
        var s = await ArrangeAsync(monthly, templateNamed);
        var all = await ReadAsync(s, null);
        Assert.Equal([Year, Year + 1], all.Years.Order());

        foreach (var (from, to) in new[] { (Year, Year), (Year + 1, Year + 1), (Year, Year + 1), (Year + 2, Year + 3) })
        {
            var part = await ReadAsync(s, (from, to));

            Assert.Equal(all.Rows.Where(r => r.Year >= from && r.Year <= to), part.Rows);
            Assert.Equal(all.Years.Where(y => y >= from && y <= to).Order(), part.Years.Order());
            Assert.Equal(all.EmptyMonths.Where(m => m.Year >= from && m.Year <= to), part.EmptyMonths);
        }

        Assert.Contains(all.Rows, r => r.Year == Year);
        Assert.Contains(all.Rows, r => r.Year == Year + 1);
        Assert.Equal([(Year + 1, 3)], all.EmptyMonths.Select(m => (m.Year, m.Month)));
    }

    /// <summary>
    /// An instance whose period is not in the calendar of its project - a month removed from the calendar, no calendar at all, a key
    /// after month 12 - is read as in the all-years read: nothing in the schema ties an instance to the calendar.
    /// </summary>
    [Theory]
    [InlineData("one month")]
    [InlineData("all")]
    [InlineData("month 13")]
    public async Task An_instance_outside_the_calendar_is_read(string outside)
    {
        var s = await ArrangeAsync(monthly: true, templateNamed: true);
        if (outside == "month 13")
        {
            var period = Period(Year, 13);
            await FillAsync(s.Shape, await InstanceAsync(s.Chosen, s.Shape.TableDefId, period, null), period, 6000m);

            // A value only that instance has: the month belongs to no owner, so the key after month 12 gives it.
            await ExecAsync(
                $"DELETE c FROM doc.CellValue AS c JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId "
                + $"JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {s.Chosen} AND i.PeriodKey < {period}");
        }
        else
        {
            await ExecAsync(
                $"DELETE doc.Period WHERE ProjectId = {s.Shape.ProjectId}" + (outside == "all" ? string.Empty : $" AND PeriodKey = {Period(Year, 1)}"));
        }

        var all = await ReadAsync(s, null);
        var part = await ReadAsync(s, (Year, Year));

        Assert.Contains(all.Rows, r => r.Year == Year);
        Assert.Equal(all.Rows.Where(r => r.Year == Year), part.Rows);
    }

    /// <summary>
    /// Years, all years and projects do not push each other out of the process cache, and an edit is seen by the next request of
    /// every range.
    /// </summary>
    [Fact]
    public async Task Ranges_keep_their_own_cached_state_and_see_an_edit()
    {
        var s = await ArrangeAsync(monthly: false, templateNamed: true);
        var cache = new SourceDocumentCompositionCache();
        (int, int)?[] ranges = [null, (Year, Year), (Year + 1, Year + 1), (Year, Year + 1)];
        for (var turn = 0; turn < 3; turn++)
        {
            foreach (var range in ranges)
            {
                await ReadAsync(s, range, cache);
            }
        }

        Assert.Equal((ranges.Length, 2L * ranges.Length), (cache.Misses, cache.Hits));

        await ExecAsync(
            $"UPDATE c SET ValueNumeric = 4321 FROM doc.CellValue AS c JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId "
            + $"JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {s.Next} AND i.PeriodKey = {Period(Year + 1, 1)}; "
            + $"UPDATE r SET ModifiedAt = SYSUTCDATETIME() FROM doc.TableRow AS r JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId "
            + $"WHERE i.DocumentId = {s.Next} AND i.PeriodKey = {Period(Year + 1, 1)}");
        foreach (var range in ranges.Where(r => r is not (Year, Year)))
        {
            Assert.Contains((await ReadAsync(s, range, cache)).Rows, r => r.Value == 4321m);
        }
    }

    /// <summary>
    /// The shape statement applies the rule of <see cref="SourceLinks.ReadableTableIds"/>: a deleted sheet, a deleted table, a table with
    /// no month column, with a deleted one or with one without a number give nothing.
    /// </summary>
    [Theory]
    [InlineData("none", true)]
    [InlineData("UPDATE cfg.SheetDef SET IsDeleted = 1 WHERE Id = {1}", false)]
    [InlineData("UPDATE cfg.TableDef SET IsDeleted = 1 WHERE Id = {0}", false)]
    [InlineData("UPDATE cfg.ColumnDef SET IsMonthColumn = 0 WHERE TableDefId = {0}", false)]
    [InlineData("UPDATE cfg.ColumnDef SET IsDeleted = 1 WHERE TableDefId = {0}", false)]
    [InlineData("UPDATE cfg.ColumnDef SET MonthNumber = NULL WHERE TableDefId = {0}", false)]
    public async Task The_shape_follows_the_rule_of_readable_tables(string change, bool readable)
    {
        var s = await ArrangeAsync(monthly: false, templateNamed: true);
        if (change != "none")
        {
            await ExecAsync(string.Format(CultureInfo.InvariantCulture, change, s.Shape.TableDefId, s.Shape.SheetDefId));
        }

        await using var db = sql.CreateContext();
        Assert.Equal(readable, (await SourceLinks.TableIdsAsync(db, s.Shape.TemplateId, CancellationToken.None)).Contains(s.Shape.TableDefId));
        Assert.Equal(readable, (await ReadAsync(s, null)).Rows.Count > 0);
        Assert.Equal(readable, (await ReadAsync(s, (Year, Year))).Rows.Count > 0);
    }

    /// <summary>
    /// Every statement looks up and reads exactly as many rows with 1, 10 and 100 other documents of the project (each 20 tables x 12 months)
    /// and with 3 000 and 6 000 tables of other templates.
    /// </summary>
    /// <remarks>
    /// The catalogue starts large on purpose (39 000 columns; a live copy has about 150 000): in a nearly empty one a scan is cheaper
    /// than a seek, and the reads would show the size of the test database, not the shape of the statement.
    /// Rows and lookups are compared, not pages: an index that gets one more level, or a range that crosses a page, costs a page more for the same rows.
    /// One row of another document is already red.
    /// </remarks>
    [Fact]
    public async Task Reads_do_not_grow_with_other_documents_and_templates()
    {
        var database = SqlServerFixture.WithOwnDatabase("_srcyear");
        await database.InitializeAsync();
        try
        {
            var world = new SourceDocumentCompositionYearRangeTests(database);
            var s = await world.ArrangeAsync(monthly: true, templateNamed: true);
            var other = await new TestDocumentBuilder(database.ConnectionString).BuildAsync(
                Period(Year, 1), columnCount: 1, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
            var tables = new List<int> { other.TableDefId };
            for (var i = 1; i < 20; i++)
            {
                tables.Add((await new TestDocumentBuilder(database.ConnectionString)
                    .AddTableAsync(other, TableLayoutKind.MonthsInColumns, 12)).TableDefId);
            }

            await world.CloneTablesAsync(other, 3000);
            await world.AddConsumersAsync(s, other, tables, 1);
            var one = await world.ReadsAsync(s);
            await world.CloneTablesAsync(other, 3000);
            await world.AddConsumersAsync(s, other, tables, 9);
            var ten = await world.ReadsAsync(s);
            await world.AddConsumersAsync(s, other, tables, 90);
            var hundred = await world.ReadsAsync(s);

            var report = string.Join('\n', one.Zip(ten, hundred).Select(x =>
                $"{x.First.Statement}: rows {x.First.Rows} -> {x.Second.Rows} -> {x.Third.Rows}, lookups {x.First.Lookups} -> {x.Second.Lookups} -> {x.Third.Lookups}, "
                + $"pages {x.First.Reads} -> {x.Second.Reads} -> {x.Third.Reads}, scans [{x.First.Scans}] -> [{x.Second.Scans}] -> [{x.Third.Scans}]"));
            Assert.Contains(one, x => x.Rows > 0);
            foreach (var more in new[] { ten, hundred })
            {
                Assert.True(
                    one.Select(x => (x.Statement, x.Rows, x.Lookups)).SequenceEqual(more.Select(x => (x.Statement, x.Rows, x.Lookups))),
                    "With 1 -> 10 -> 100 other documents:\n" + report);
            }
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    /// <summary>The documents of the same template in other projects are not looked up when one project is asked for.</summary>
    [Fact]
    [Trait("Finding", "b23-template-index")]
    public async Task Reads_do_not_grow_with_documents_of_the_template_in_other_projects()
    {
        var database = SqlServerFixture.WithOwnDatabase("_srctemplate");
        await database.InitializeAsync();
        try
        {
            var world = new SourceDocumentCompositionYearRangeTests(database);
            var s = await world.ArrangeAsync(monthly: true, templateNamed: true);
            var other = await new TestDocumentBuilder(database.ConnectionString).BuildAsync(Period(Year, 1), columnCount: 1, rowCount: 1);
            await AddAsync(10);
            var ten = await world.ReadsAsync(s);
            await AddAsync(990);
            var thousand = await world.ReadsAsync(s);

            var report = string.Join('\n', ten.Zip(thousand, (x, y) => $"{x.Reads} -> {y.Reads}  {x.Statement}"));
            Assert.Equal(ten.Select(x => x.Statement), thousand.Select(y => y.Statement));
            Assert.True(ten.Zip(thousand).All(x => x.Second.Reads <= x.First.Reads + 20), "Reads with 10 -> 1000 documents in other projects:\n" + report);

            Task AddAsync(int count) => world.ExecAsync($"""
                INSERT INTO doc.Document (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
                SELECT {other.ProjectId}, LEFT(CONVERT(nvarchar(36), NEWID()), 30), d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, {s.Shape.TemplateId}
                  FROM doc.Document AS d
                 CROSS JOIN (SELECT TOP ({count}) 1 AS One FROM sys.all_columns) AS n
                 WHERE d.Id = {other.DocumentId}
                """);
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    // ───────────────────────────── helpers ─────────────────────────────

    /// <summary>The source template; <c>Next</c> is the source document of the second year.</summary>
    private sealed record Scene(TestDocument Shape, string TemplateCode, long Chosen, long Next);

    private static int Period(int year, int month) => (year * 100) + month;

    private async Task<Scene> ArrangeAsync(bool monthly, bool templateNamed)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var shape = await builder.BuildAsync(
            Period(Year, 1), columnCount: 1, rowCount: Rows, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: Months);
        await ExecAsync($"UPDATE cfg.TableDef SET ZeroInputMonthGivesZeroResults = 1 WHERE Id = {shape.TableDefId}");
        if (monthly)
        {
            // Months have owners (an instance per month) only in the year layout.
            await ExecAsync($"UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {shape.TemplateVersionId}");
        }

        foreach (var year in new[] { Year, Year + 1 })
        {
            for (var month = 1; month <= 12; month++)
            {
                await builder.AddPeriodAsync(shape, new PeriodKey(Period(year, month)));
            }
        }

        // The document of the builder is the older one of the first year: its value must never be read.
        await FillAsync(shape, shape.TableInstanceId, Period(Year, 1), 9000m);
        await using var db = sql.CreateContext();
        var ids = new long[2];
        for (var y = 0; y < 2; y++)
        {
            var document = new Document(
                shape.ProjectId, $"SRC{y}{Guid.NewGuid().ToString("N")[..8]}", 1, DateTime.UtcNow, templateNamed ? shape.TemplateId : null);
            db.Documents.Add(document);
            await db.SaveChangesAsync();
            ids[y] = document.Id;
            for (var month = 1; month <= (monthly ? Months : 1); month++)
            {
                var period = Period(Year + y, month);
                await FillAsync(shape, await InstanceAsync(document.Id, shape.TableDefId, period, null), period, (1000m * (y + 1)) + (100 * month));
            }

            var original = new DocumentSheet(document.Id, shape.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
            var copy = original.CreateCopy(2);
            db.DocumentSheets.Add(copy);
            await db.SaveChangesAsync();
            await FillAsync(
                shape, await InstanceAsync(document.Id, shape.TableDefId, Period(Year + y, 1), copy.Id), Period(Year + y, 1), 7000m);
        }

        return new Scene(shape, await db.Templates.Where(t => t.Id == shape.TemplateId).Select(t => t.Code).SingleAsync(), ids[0], ids[1]);
    }

    private async Task<long> InstanceAsync(long documentId, int tableDefId, int period, long? copyId)
    {
        var id = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        await using var db = sql.CreateContext();
        db.TableInstances.Add(new TableInstance(new PeriodKey(period), id, documentId, tableDefId, DateTime.UtcNow, copyId));
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>
    /// Rows x months of input: <paramref name="first"/>, first + 1, ... (month 3 of the second year is all zeros); adds the rows an
    /// instance does not have.
    /// </summary>
    private async Task FillAsync(TestDocument shape, long instanceId, int period, decimal first)
    {
        await using var db = sql.CreateContext();
        var key = new PeriodKey(period);
        var rowIds = await db.TableRows.Where(r => r.TableInstanceId == instanceId).OrderBy(r => r.Ordinal).Select(r => r.Id).ToListAsync();
        if (rowIds.Count == 0)
        {
            var keys = await db.TableRows.AsNoTracking().Where(r => r.TableInstanceId == shape.TableInstanceId)
                .OrderBy(r => r.Ordinal).Select(r => r.RowKeyValue).ToListAsync();
            var from = await new BulkCellLoader(sql.ConnectionString, 1000).ReserveIdsAsync("doc.TableRowSeq", Rows, CancellationToken.None);
            for (var row = 0; row < Rows; row++)
            {
                rowIds.Add(from + row);
                db.TableRows.Add(new TableRow(key, from + row, instanceId, RowKey.Create(keys[row]), row + 1, DateTime.UtcNow));
            }

            await db.SaveChangesAsync();
        }

        for (var n = 0; n < Rows * Months; n++)
        {
            db.CellValues.Add(new CellValue(
                new CellAddress(key, rowIds[n / Months], shape.MonthColumnDefIds[n % Months]), shape.TableDefId,
                new CellValueData { ValueNumeric = first is >= 2000m and < 3000m && n % Months == 2 ? 0m : first + n }));
        }

        await db.SaveChangesAsync();
    }

    /// <summary>Documents of another template in the project of the source, with instances of its tables in every month.</summary>
    private async Task AddConsumersAsync(Scene s, TestDocument other, List<int> tables, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await using var db = sql.CreateContext();
            var document = new Document(
                s.Shape.ProjectId, $"CONS{Guid.NewGuid().ToString("N")[..8]}", 1, DateTime.UtcNow, other.TemplateId);
            db.Documents.Add(document);
            await db.SaveChangesAsync();
            await ExecAsync(
                $"""
                 INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                 SELECT {Year * 100} + m.value, NEXT VALUE FOR doc.TableInstanceSeq, {document.Id}, t.Id, SYSUTCDATETIME(), SYSUTCDATETIME()
                   FROM cfg.TableDef AS t
                  CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS m(value)
                  WHERE t.Id IN ({string.Join(',', tables)});
                 """);
        }
    }

    /// <summary>Copies of a table of the other template with all its columns.</summary>
    private Task CloneTablesAsync(TestDocument other, int count)
        => ExecAsync(
            $"""
             DECLARE @table nvarchar(max), @column nvarchar(max), @columnSource nvarchar(max), @from int = ISNULL((SELECT COUNT(*) FROM cfg.TableDef WHERE Code LIKE N'CLONE%'), 0);
             SELECT @table = STRING_AGG(CAST(QUOTENAME(name) AS nvarchar(max)), N',') FROM sys.columns
              WHERE object_id = OBJECT_ID(N'cfg.TableDef') AND is_identity = 0 AND is_computed = 0 AND system_type_id <> 189 AND name <> N'Code';
             SELECT @column = STRING_AGG(CAST(QUOTENAME(name) AS nvarchar(max)), N',') FROM sys.columns
              WHERE object_id = OBJECT_ID(N'cfg.ColumnDef') AND is_identity = 0 AND is_computed = 0 AND system_type_id <> 189 AND name <> N'TableDefId';
             DECLARE @sql nvarchar(max) = N'
             INSERT cfg.TableDef (Code, ' + @table + N')
             SELECT CONCAT(N''CLONE'', n.n), ' + @table + N' FROM cfg.TableDef
              CROSS JOIN (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) + @from AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS n
              WHERE Id = {other.TableDefId};
             INSERT cfg.ColumnDef (TableDefId, ' + @column + N')
             SELECT t.Id, c.* FROM (SELECT ' + @column + N' FROM cfg.ColumnDef WHERE TableDefId = {other.TableDefId}) AS c
              CROSS JOIN cfg.TableDef AS t WHERE t.Code LIKE N''CLONE%'' AND NOT EXISTS (SELECT 1 FROM cfg.ColumnDef AS x WHERE x.TableDefId = t.Id);';
             EXEC sys.sp_executesql @sql, N'@from int', @from;
             """);

    private async Task<SourceDocumentComposition> ReadAsync(Scene s, (int From, int To)? years, SourceDocumentCompositionCache? cache = null)
    {
        await using var db = sql.CreateContext();
        return await ReadAsync(db, s, years, cache);
    }

    private static Task<SourceDocumentComposition> ReadAsync(
        EcrDbContext db, Scene s, (int From, int To)? years, SourceDocumentCompositionCache? cache)
        => new SourceDocumentCompositionReader(db, EmptyResults(), s.TemplateCode, cache)
            .ReadCompositionAsync(approvedOnly: false, CancellationToken.None, s.Shape.ProjectId, years);

    /// <summary>A statement of the warm read, its logical reads, the tables its plan scans, the rows it read there and how often it looked.</summary>
    private sealed record StatementReads(string Statement, long Reads, string Scans, long Rows, long Lookups);

    /// <summary>
    /// The statements of a warm read of one year, replayed with their parameters on plans compiled for the present size of the tables
    /// (<c>STATISTICS IO</c> with <c>ExecuteNonQuery</c>: its messages do not reach an asynchronous reader).
    /// </summary>
    private async Task<List<StatementReads>> ReadsAsync(Scene s)
    {
        // Row-by-row inserts leave half-empty pages: the same 36 seeks then read 96 to 127 pages by where a page was split, 72 when packed
        // (measured with 1, 10 and 10 documents of 11 times the size).
        await ExecAsync("ALTER INDEX ALL ON doc.TableInstance REBUILD");
        await ExecAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE");
        var cache = new SourceDocumentCompositionCache();
        Assert.NotEmpty((await ReadAsync(s, (Year, Year), cache)).Rows);
        var recorder = new Recorder();
        await using (var db = sql.CreateContext(recorder))
        {
            await ReadAsync(db, s, (Year, Year), cache);
        }

        Assert.Equal(1, cache.Hits);
        Assert.NotEmpty(recorder.Commands);

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        var messages = new List<string>();
        connection.InfoMessage += (_, e) => messages.Add(e.Message);
        var found = new List<StatementReads>();
        foreach (var (text, parameters) in recorder.Commands)
        {
            await using var command = connection.CreateCommand();
            command.Parameters.AddRange(parameters);
            command.CommandText = "SET STATISTICS XML ON;\n" + text + "\nSET STATISTICS XML OFF;";
            var (scans, rows, lookups) = await AccessAsync(command);

            command.CommandText = "SET STATISTICS IO ON;\n" + text + "\nSET STATISTICS IO OFF;";
            await command.ExecuteNonQueryAsync();
            messages.Clear();
            await command.ExecuteNonQueryAsync();
            var reads = messages
                .SelectMany(m => Regex.Matches(m, @"Table '[^']+'\. Scan count \d+, logical reads (\d+)", RegexOptions.None, TimeSpan.FromSeconds(5)))
                .Select(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
                .ToList();
            Assert.NotEmpty(reads);
            var tables = Regex.Matches(text, @"(?:FROM|JOIN) \[?(?:doc|cfg|calc|wf)\]?\.\[?(\w+)", RegexOptions.None, TimeSpan.FromSeconds(5))
                .Select(m => m.Groups[1].Value).Distinct();
            found.Add(new StatementReads(string.Join('+', tables), reads.Sum(), scans, rows, lookups));
        }

        return found;
    }

    private static async Task<(string Scans, long Rows, long Lookups)> AccessAsync(SqlCommand command)
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var scans = new SortedSet<string>(StringComparer.Ordinal);
        var (rows, lookups) = (0L, 0L);
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount != 1 || reader.GetValue(0) is not string xml || !xml.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var step in XDocument.Parse(xml).Descendants(ns + "RelOp"))
                {
                    var kind = step.Attribute("PhysicalOp")!.Value;
                    if (kind.EndsWith("Index Scan", StringComparison.Ordinal))
                    {
                        scans.Add(step.Descendants(ns + "Object").First().Attribute("Table")!.Value);
                    }
                    else if (!kind.EndsWith("Index Seek", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var threads = step.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread").ToList();
                    rows += threads.Sum(t => Math.Max((long?)t.Attribute("ActualRowsRead") ?? 0, (long?)t.Attribute("ActualRows") ?? 0));
                    lookups += threads.Sum(t => (long?)t.Attribute("ActualExecutions") ?? 0);
                }
            }
        }
        while (await reader.NextResultAsync());
        return (string.Join(',', scans), rows, lookups);
    }

    private sealed class Recorder : DbCommandInterceptor
    {
        public List<(string Text, SqlParameter[] Parameters)> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            Commands.Add((command.CommandText, [.. command.Parameters.OfType<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static ICalculationResultStore EmptyResults()
    {
        var results = Substitute.For<ICalculationResultStore>();
        results.ReadCurrentAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<CalculationResultRow>>([]));
        return results;
    }

    private async Task ExecAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }
}
