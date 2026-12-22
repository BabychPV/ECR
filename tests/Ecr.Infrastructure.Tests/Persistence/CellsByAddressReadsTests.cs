// tests/Ecr.Infrastructure.Tests/Persistence/CellsByAddressReadsTests.cs
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Xml.Linq;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-cells-by-address-scan: <c>ReadCellsAsync</c> and <c>ReadCellsOfPeriodsAsync</c> cost as much as the rows they are asked for.
/// Before, three IN lists (periods, rows, columns) left the access to the server, and it scanned the whole of
/// <c>doc.CellValue</c>: 973 ms CPU for 50 cells on live, growing with every document.
/// </summary>
/// <remarks>Measured are the rows read by the actual plan of the store's own command, not the time.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-cells-by-address-scan")]
public sealed class CellsByAddressReadsTests(SqlServerFixture sql)
{
    private const int Year = 2026;
    private const int Rows = 40;

    private static int _tag;

    /// <summary>AC-P: ten other documents of the same tables do not change what is read.</summary>
    /// <param name="ofPeriods">The method for several periods, otherwise the one for one period.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Other_documents_do_not_change_the_rows_read(bool ofPeriods)
    {
        var s = await ArrangeAsync();
        await AddOthersAsync(s, 1);
        // As the issues panel asks: a few rows of every period and all their columns.
        CellAddress[] addresses =
        [
            .. from month in ofPeriods ? Enumerable.Range(1, 12) : [6]
               from row in s.Rows[month].Take(3)
               from column in s.Document.ColumnDefIds
               select new CellAddress(new PeriodKey(Period(month)), row, column),
        ];
        var command = await CommandAsync(ofPeriods, addresses);
        var one = await CellRowsReadAsync(command);

        await AddOthersAsync(s, 9);
        var ten = await CellRowsReadAsync(command);

        var rowsAsked = addresses.Select(a => (a.PeriodKey, a.TableRowId)).Distinct().Count();
        var ownCells = rowsAsked * (long)s.Document.ColumnDefIds.Count;
        Assert.True(one > 0 && one <= ownCells, $"1 other document: {one} cells read, {ownCells} in the asked rows");
        Assert.True(ten <= one * 1.1, $"1 other document: {one} cells read, 10 others: {ten}");
    }

    /// <summary>AC-P: one command for any number of addresses and periods, by either method.</summary>
    /// <param name="ofPeriods">The method for several periods, otherwise the common one.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_command_reads_any_number_of_addresses(bool ofPeriods)
    {
        var s = await ArrangeAsync();
        CellAddress[] all = [.. AllAddresses(s)];
        await using var db = sql.CreateContext();
        var store = new NormalizedCellStore(db);
        using var counter = new SqlClientCommandCounter(new CommandTally());

        foreach (var addresses in new[] { all[..1], all })
        {
            counter.Tally.Reset();
            _ = ofPeriods
                ? await store.ReadCellsOfPeriodsAsync(addresses, CancellationToken.None)
                : await store.ReadCellsAsync(addresses, CancellationToken.None);

            counter.AssertObserved();
            Assert.Equal(1, counter.Tally.Snapshot().Total);
        }
    }

    /// <summary>
    /// AC-U, AC-D: exactly the stored cells of the asked addresses: 1 address and thousands, asked twice, an address without a
    /// cell (absent), an empty cell (present and empty), a calculated one, a period without this row. Nothing that was not asked.
    /// </summary>
    /// <param name="take">Number of addresses.</param>
    /// <param name="ofPeriods">The method for several periods, otherwise the common one.</param>
    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(int.MaxValue, true)]
    [InlineData(int.MaxValue, false)]
    public async Task Returns_the_stored_cells_of_the_asked_addresses_and_nothing_else(int take, bool ofPeriods)
    {
        var s = await ArrangeAsync();
        // A diagonal is left out: the read must not return the rest of the product "rows x columns".
        // The first column has no cells: a single address is taken from the second one.
        List<CellAddress> asked =
        [
            .. AllAddresses(s)
                .Where((_, i) => i % 7 != 3)
                .Where(a => take > 1 || a.ColumnDefId == s.Document.ColumnDefIds[1])
                .Take(take),
        ];
        asked.Add(asked[0]);
        // A row of January asked for in December: there is no such row.
        asked.Add(new CellAddress(new PeriodKey(Period(12)), s.Rows[1][0], s.Document.ColumnDefIds[1]));

        await using var db = sql.CreateContext();
        var store = new NormalizedCellStore(db);
        var read = ofPeriods
            ? await store.ReadCellsOfPeriodsAsync(asked, CancellationToken.None)
            : await store.ReadCellsAsync(asked, CancellationToken.None);

        var wanted = asked.ToHashSet();
        var tableDefId = s.Document.TableDefId;
        var stored = await db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue >= Period(1) && c.PeriodKeyValue <= Period(12) && c.TableDefId == tableDefId)
            .Select(c => new { c.PeriodKeyValue, c.TableRowId, c.ColumnDefId, c.ValueNumeric, c.IsCalculated, c.IsEmpty })
            .ToListAsync();
        var expected = stored
            .Select(c => (Address: new CellAddress(new PeriodKey(c.PeriodKeyValue), c.TableRowId, c.ColumnDefId), c.ValueNumeric, c.IsCalculated, c.IsEmpty))
            .Where(c => wanted.Contains(c.Address))
            .ToDictionary(c => c.Address, c => (c.ValueNumeric, c.IsCalculated, c.IsEmpty));

        Assert.NotEmpty(expected);
        Assert.Equal(expected.Count, read.Count);
        Assert.All(expected, e => Assert.Equal(e.Value, (read[e.Key].ValueNumeric, read[e.Key].IsCalculated, read[e.Key].IsEmpty)));
        if (take > 1)
        {
            Assert.True(asked.Count > 1_000, $"{asked.Count} addresses");
            Assert.Contains(read, c => c.Value.IsEmpty);
            Assert.Contains(read, c => c.Value.IsCalculated);
            Assert.Contains(wanted, a => !read.ContainsKey(a));
        }
    }

    // ───────────────────────────── helpers ─────────────────────────────

    /// <summary>Document and its row ids by month.</summary>
    private sealed record Scene(TestDocumentBuilder Builder, TestDocument Document, IReadOnlyDictionary<int, IReadOnlyList<long>> Rows);

    private sealed record Recorded(string Text, IReadOnlyList<(string Name, object? Value, SqlDbType Type, int Size)> Parameters);

    private static int Period(int month) => (Year * 100) + month;

    private static IEnumerable<CellAddress> AllAddresses(Scene s)
        => from month in Enumerable.Range(1, 12)
           from row in s.Rows[month]
           from column in s.Document.ColumnDefIds
           select new CellAddress(new PeriodKey(Period(month)), row, column);

    /// <summary>
    /// 12 periods x 40 rows x 8 columns: the first column has no cells, the third holds empty cells, the fourth calculated ones.
    /// </summary>
    private async Task<Scene> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(Period(1), columnCount: 8, rowCount: Rows);
        var rows = new Dictionary<int, IReadOnlyList<long>> { [1] = document.RowIds };
        for (var m = 2; m <= 12; m++)
        {
            rows[m] = (await builder.AddPeriodInstanceAsync(document, new PeriodKey(Period(m)))).RowIds;
        }

        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, c.Id, c.TableDefId, CASE WHEN c.Ordinal = 3 THEN NULL ELSE r.Ordinal * 100 + c.Ordinal END,
                   CASE WHEN c.Ordinal = 4 THEN 1 ELSE 0 END, CASE WHEN c.Ordinal = 3 THEN 1 ELSE 0 END
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
              JOIN cfg.ColumnDef AS c ON c.TableDefId = i.TableDefId
             WHERE i.DocumentId = {document.DocumentId} AND i.PeriodKey BETWEEN {Period(1)} AND {Period(12)} AND c.Ordinal > 1
            """);
        return new Scene(builder, document, rows);
    }

    /// <summary>Copies of the document (same template version, tables, rows and cells) in projects of their own.</summary>
    private static async Task AddOthersAsync(Scene s, int count)
    {
        var now = DateTime.UtcNow;
        await using var db = s.Builder.CreateContext();
        db.Database.SetCommandTimeout(180);
        var policyId = await db.PeriodPolicies.Select(p => p.Id).FirstAsync();
        for (var i = 0; i < count; i++)
        {
            var tag = Interlocked.Increment(ref _tag).ToString(CultureInfo.InvariantCulture);
            var project = new Project(
                EcrCode.Create($"ADDR{tag}_{Guid.NewGuid():N}"[..30]), Name($"Other {tag}"),
                new DateOnly(Year, 1, 1), new DateOnly(Year, 12, 31),
                s.Document.TemplateVersionId, PeriodKind.Monthly, policyId, "Asia/Atyrau");
            db.Projects.Add(project);
            await db.SaveChangesAsync();
            var document = new Document(project.Id, $"ADDR{tag}", 1, now);
            db.Documents.Add(document);
            await db.SaveChangesAsync();

            await db.Database.ExecuteSqlAsync($"""
                INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
                SELECT PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, {document.Id}, TableDefId, CreatedAt, ModifiedAt
                  FROM doc.TableInstance
                 WHERE DocumentId = {s.Document.DocumentId} AND PeriodKey BETWEEN {Period(1)} AND {Period(12)};

                INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
                SELECT r.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, n.Id, r.RowKey, r.RowDefId, r.Ordinal, 0, 0, r.ModifiedAt
                  FROM doc.TableInstance AS o
                  JOIN doc.TableRow AS r ON r.PeriodKey = o.PeriodKey AND r.TableInstanceId = o.Id
                  JOIN doc.TableInstance AS n
                    ON n.PeriodKey = o.PeriodKey AND n.TableDefId = o.TableDefId AND n.DocumentId = {document.Id}
                 WHERE o.DocumentId = {s.Document.DocumentId} AND o.PeriodKey BETWEEN {Period(1)} AND {Period(12)};

                INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                SELECT c.PeriodKey, x.Id, c.ColumnDefId, c.TableDefId, c.ValueNumeric, c.IsCalculated, c.IsEmpty
                  FROM doc.TableInstance AS o
                  JOIN doc.TableRow AS r ON r.PeriodKey = o.PeriodKey AND r.TableInstanceId = o.Id
                  JOIN doc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                  JOIN doc.TableInstance AS n
                    ON n.PeriodKey = o.PeriodKey AND n.TableDefId = o.TableDefId AND n.DocumentId = {document.Id}
                  JOIN doc.TableRow AS x ON x.PeriodKey = n.PeriodKey AND x.TableInstanceId = n.Id AND x.RowKey = r.RowKey
                 WHERE o.DocumentId = {s.Document.DocumentId} AND o.PeriodKey BETWEEN {Period(1)} AND {Period(12)};
                """);
        }

        await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS doc.CellValue;");
    }

    private async Task<Recorded> CommandAsync(bool ofPeriods, CellAddress[] addresses)
    {
        var recorder = new Recorder();
        await using var db = sql.CreateContext(recorder);
        var store = new NormalizedCellStore(db);
        var read = ofPeriods
            ? await store.ReadCellsOfPeriodsAsync(addresses, CancellationToken.None)
            : await store.ReadCellsAsync(addresses, CancellationToken.None);

        Assert.NotEmpty(read);
        return Assert.Single(recorder.Commands);
    }

    /// <summary>Rows of <c>doc.CellValue</c> read by the replayed command, compiled anew.</summary>
    private async Task<long> CellRowsReadAsync(Recorded recorded)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using (var clear = connection.CreateCommand())
        {
            clear.CommandText = "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE; SET STATISTICS XML ON;";
            await clear.ExecuteNonQueryAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = recorded.Text;
        command.CommandTimeout = 120;
        foreach (var (name, value, type, size) in recorded.Parameters)
        {
            command.Parameters.Add(name, type, size).Value = value ?? DBNull.Value;
        }

        long cells = 0;
        var plans = 0;
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            var isPlan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.Ordinal);
            while (await reader.ReadAsync())
            {
                if (!isPlan)
                {
                    continue;
                }

                plans++;
                var plan = XDocument.Parse(reader.GetString(0));
                var ns = plan.Root!.Name.Namespace;
                cells += plan.Descendants(ns + "RelOp")
                    // The table of this access itself, not of the operators below it.
                    .Where(o => (string?)o.Elements().Elements(ns + "Object").FirstOrDefault()?.Attribute("Table") == "[CellValue]")
                    .Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread")
                    .Sum(t => (long?)t.Attribute("ActualRowsRead") ?? 0);
            }
        }
        while (await reader.NextResultAsync());

        Assert.True(plans > 0, "no actual plan returned");
        return cells;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private sealed class Recorder : DbCommandInterceptor
    {
        public List<Recorded> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (command.CommandText.Contains("[CellValue]", StringComparison.Ordinal))
            {
                Commands.Add(new Recorded(
                    command.CommandText,
                    [.. command.Parameters.OfType<SqlParameter>().Select(p => (p.ParameterName, p.Value, p.SqlDbType, p.Size))]));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
