// tests/Ecr.Infrastructure.Tests/Persistence/CellReadJoinOrderTests.cs
using System.Data.Common;
using System.Text.RegularExpressions;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-owner-prefetch-plan, perf-cells-by-address-scan: the statements themselves fix the order of the reads. Counting the rows read
/// (<c>MonthOwnerPrefetchReadsTests</c>, <c>CellsByAddressReadsTests</c>) shows only the plan this server happened to
/// choose, and a small test database usually gets the good one also for a statement that leaves the choice open.
/// </summary>
/// <remarks>The commands are recorded from the stores, so the test does not depend on how the statements are kept in the code.</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-owner-prefetch-plan")]
public sealed class CellReadJoinOrderTests(SqlServerFixture sql)
{
    private const string Loop = @"INNER LOOP JOIN ";

    /// <summary>
    /// The year of one document: its table instances by the document, then the rows of each instance, then the cells of each row. No
    /// <c>ORDER BY</c>: together with <c>TOP</c> it is what made the server walk the rows of every document in key order.
    /// </summary>
    [Fact]
    public async Task Owner_prefetch_goes_from_the_document_to_its_rows_to_their_cells()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(
            202601, columnCount: 2, rowCount: 1, layoutKind: TableLayoutKind.MonthsInColumns, monthColumns: 12);
        var february = await builder.AddPeriodInstanceAsync(document, new PeriodKey(202602));

        var recorder = new Recorder("[OwnerPeriodKey]");
        await using var db = sql.CreateContext(recorder);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var routing = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Collection:MonthColumnRouting"] = "true" })
            .Build();
        var store = new MonthRoutedCellStore(
            new NormalizedCellStore(db), new MonthColumnRouter(db, routing), new MetadataCache(memory, db), db);
        using (store.BeginOwnerReadSession(prefetchYear: true))
        {
            await store.ReadSliceAsync(february.TableInstanceId, february.PeriodKey, CancellationToken.None);
        }

        var text = Assert.Single(recorder.Texts);
        Assert.Matches(Loop + @"doc\.TableInstance AS (\w+) ON \1\.PeriodKey = \w+\.\w+ AND \1\.DocumentId = @documentId\b", text);
        Assert.Matches(Loop + @"doc\.TableRow AS (\w+) ON \1\.PeriodKey = (\w+)\.PeriodKey AND \1\.TableInstanceId = \2\.Id\b", text);
        Assert.Matches(Loop + @"doc\.CellValue AS (\w+) ON \1\.PeriodKey = (\w+)\.PeriodKey AND \1\.TableRowId = \2\.Id\b", text);
        Assert.DoesNotContain("ORDER BY", text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Cells by address: from the asked rows to their cells, not three lists that leave the access to the server.</summary>
    /// <param name="ofPeriods">The method for several periods, otherwise the common one.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_by_address_goes_from_the_asked_rows_to_their_cells(bool ofPeriods)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1);
        var february = await builder.AddPeriodInstanceAsync(document, new PeriodKey(202602));
        CellAddress[] addresses =
        [
            new(document.PeriodKey, document.RowIds[0], document.ColumnDefIds[1]),
            new(february.PeriodKey, february.RowIds[0], document.ColumnDefIds[1]),
        ];

        var recorder = new Recorder("CellValue");
        await using var db = sql.CreateContext(recorder);
        var store = new NormalizedCellStore(db);
        _ = ofPeriods
            ? await store.ReadCellsOfPeriodsAsync(addresses, CancellationToken.None)
            : await store.ReadCellsAsync(addresses, CancellationToken.None);

        var text = Assert.Single(recorder.Texts);
        Assert.Matches(Loop + @"doc\.CellValue AS (\w+) ON \1\.PeriodKey = (\w+)\.\w+ AND \1\.TableRowId = \2\.\w+", text);
        Assert.DoesNotContain(" IN (", text, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Records the commands with the mark, without brackets of names and with single spaces.</summary>
    private sealed class Recorder(string mark) : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (command.CommandText.Contains(mark, StringComparison.Ordinal))
            {
                var plain = Regex.Replace(command.CommandText, @"[\[\]]", string.Empty);
                Texts.Add(Regex.Replace(plain, @"\s+", " "));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
