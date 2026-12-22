// tests/Ecr.Infrastructure.Tests/Persistence/Hse400CompositionYearRangeTests.cs
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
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
public sealed class Hse400CompositionYearRangeTests(SqlServerFixture sql)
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
    /// Years, all years and projects do not push each other out of the process cache, and an edit is seen by the next request of
    /// every range.
    /// </summary>
    [Fact]
    public async Task Ranges_keep_their_own_cached_state_and_see_an_edit()
    {
        var s = await ArrangeAsync(monthly: false, templateNamed: true);
        var cache = new Hse400CompositionCache();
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

    /// <summary>Ceiling: logical reads with 1 and 10 other documents of the project (each 20 tables x 12 months) and other templates.</summary>
    [Fact]
    public async Task Reads_do_not_grow_with_other_documents_and_templates()
    {
        var database = SqlServerFixture.WithOwnDatabase("_srcyear");
        await database.InitializeAsync();
        try
        {
            var world = new Hse400CompositionYearRangeTests(database);
            var s = await world.ArrangeAsync(monthly: true, templateNamed: true);
            var other = await new TestDocumentBuilder(database.ConnectionString).BuildAsync(
                Period(Year, 1), columnCount: 1, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
            var tables = new List<int> { other.TableDefId };
            for (var i = 1; i < 20; i++)
            {
                tables.Add((await new TestDocumentBuilder(database.ConnectionString)
                    .AddTableAsync(other, TableLayoutKind.MonthsInColumns, 12)).TableDefId);
            }

            await world.AddConsumersAsync(s, other, tables, 1);
            var one = await world.ReadsAsync(s);
            await world.AddConsumersAsync(s, other, tables, 9);
            var ten = await world.ReadsAsync(s);

            Assert.True(
                ten.Values.Sum() <= one.Values.Sum() * 1.1,
                $"Reads with 1 -> 10 other documents and templates: {one.Values.Sum()} -> {ten.Values.Sum()}. "
                + string.Join("; ", ten.Keys.Union(one.Keys).Order()
                    .Select(t => $"{t} {one.GetValueOrDefault(t)} -> {ten.GetValueOrDefault(t)}")));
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

    /// <summary>Documents of another template in the project of the source, and as many new templates with month columns.</summary>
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
            var template = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(
                Period(Year, 1), columnCount: 1, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
            for (var t = 0; t < 10; t++)
            {
                await new TestDocumentBuilder(sql.ConnectionString).AddTableAsync(template, TableLayoutKind.MonthsInColumns, 12);
            }
        }
    }

    private async Task<Hse400Composition> ReadAsync(Scene s, (int From, int To)? years, Hse400CompositionCache? cache = null)
    {
        await using var db = sql.CreateContext();
        return await ReadAsync(db, s, years, cache);
    }

    private static Task<Hse400Composition> ReadAsync(
        EcrDbContext db, Scene s, (int From, int To)? years, Hse400CompositionCache? cache)
        => new Hse400CompositionReader(db, EmptyResults(), s.TemplateCode, cache)
            .ReadCompositionAsync(approvedOnly: false, CancellationToken.None, s.Shape.ProjectId, years);

    /// <summary>
    /// Logical reads of a warm read of one year by "statement/table" (<c>SET STATISTICS IO</c>), with plans compiled for the present
    /// size of the tables.
    /// </summary>
    private async Task<Dictionary<string, long>> ReadsAsync(Scene s)
    {
        await ExecAsync("ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE");
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connection).Options);
        var cache = new Hse400CompositionCache();
        Assert.NotEmpty((await ReadAsync(db, s, (Year, Year), cache)).Rows);

        var reads = new Dictionary<string, long>(StringComparer.Ordinal);
        var statement = 0;
        connection.InfoMessage += (_, e) =>
        {
            var found = Regex.Matches(e.Message, @"Table '([^']+)'\. Scan count \d+, logical reads (\d+)");
            statement += found.Count > 0 ? 1 : 0;
            foreach (Match match in found)
            {
                var key = $"{statement:00}/{match.Groups[1].Value}";
                reads[key] = reads.GetValueOrDefault(key) + long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            }
        };
        await db.Database.ExecuteSqlRawAsync("SET STATISTICS IO ON");
        await ReadAsync(db, s, (Year, Year), cache);
        Assert.Equal(1, cache.Hits);
        Assert.NotEmpty(reads);
        return reads;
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
