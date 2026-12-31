using System.Data;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

public sealed partial class OtherPeoplesDataCostTests
{
    /// <summary>A document of two years is deleted: its window values are listed, the former ones too, and those of other documents are not read.</summary>
    /// <remarks>Mutation: without <c>IX_RowWindowValue_Instance</c> the values of the month are read.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Finding", "F401")]
    public async Task The_window_values_of_a_deleted_document_do_not_cost_those_of_others(bool freshStatistics)
    {
        var (w, months) = await TwoYearsAsync();
        await using var world = w;
        foreach (var (period, table) in months)
        {
            await FormerValuesAsync(w.Db, 3, table, period);
        }

        SqlParameter[] Parameters() => [new("@documentId", SqlDbType.BigInt) { Value = w.Doc.DocumentId }];
        await CompareAsync(
            w, "ext.RowWindowValue", 100, 19_900, freshStatistics,
            n => OthersAsync(w, months, n),
            async () =>
            {
                var own = await w.Db.Database.SqlQueryRaw<DocumentDeletionStore.OwnKey>(DocumentDeletionStore.OwnWindowValuesSql, [.. Parameters()]).ToListAsync();
                Assert.Equal(await OwnAsync(), own.Select(k => k.Id).Order());
            },
            count: () => PagesOfTableAsync(w.Db, "RowWindowValue", DocumentDeletionStore.OwnWindowValuesSql, Parameters()),
            plan: () => PlanAsync(w.Db, DocumentDeletionStore.OwnWindowValuesSql, Parameters()));

        async Task<List<long>> OwnAsync()
        {
            var tables = months.Select(m => m.Table).ToList();
            var ids = await w.Db.RowWindowValues.Where(v => tables.Contains(v.TableInstanceId)).Select(v => v.Id).ToListAsync();
            Assert.Equal(6, ids.Count);
            return [.. ids.Order()];
        }
    }

    /// <summary>Whether a document has data, asked before its deletion: one without any window value costs no reading of the others.</summary>
    /// <remarks>Mutation: "any value of the month whose table is one of the document" instead of the first value of each table.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Finding", "F401")]
    public async Task A_document_without_window_values_does_not_cost_those_of_others(bool freshStatistics)
    {
        var (w, months) = await TwoYearsAsync();
        await using var world = w;
        var store = new DocumentDeletionStore(w.Db);
        await CompareAsync(
            w, "ext.RowWindowValue", 100, 19_900, freshStatistics,
            n => OthersAsync(w, months, n),
            async () => Assert.Empty((await store.LockFreezeFactsAsync(w.Doc.DocumentId, CancellationToken.None)).PeriodsWithData));

        // One former value of the later year: that month has data, the other has none.
        await FormerValuesAsync(w.Db, 1, months[1].Table, months[1].Period);
        var with = await store.LockFreezeFactsAsync(w.Doc.DocumentId, CancellationToken.None);
        Assert.Equal([months[1].Period], with.PeriodsWithData.Select(p => p.PeriodKeyValue));
    }

    /// <summary>What the index costs who writes: a thousand values, with it and without.</summary>
    /// <remarks>Each value goes down the index once, three pages, and now and then splits one. Measured on SQL Server 2025: 8,314 pages without the index, 19,199 with it, 5.4 a value.</remarks>
    [Fact]
    [Trait("Finding", "F401")]
    public async Task A_window_value_is_written_for_a_few_pages_more_with_the_index()
    {
        const int Written = 1_000;
        const int Most = 7;
        var (w, months) = await TwoYearsAsync();
        await using var world = w;
        await OthersAsync(w, months, 20_000);
        var with = await PagesAsync(w.Db, () => OthersAsync(w, months, Written));
        await w.Db.Database.ExecuteSqlRawAsync("DROP INDEX IX_RowWindowValue_Instance ON ext.RowWindowValue;");
        var without = await PagesAsync(w.Db, () => OthersAsync(w, months, Written));
        output.WriteLine($"{Written} values in each of two months: {without} pages without the index, {with} with it");
        Assert.True(with - without <= 2 * Written * Most, $"{without} -> {with} pages");
    }

    /// <summary>A document with a table in the same month of two years; each call makes another project.</summary>
    private async Task<(World World, (int Period, long Table)[] Months)> TwoYearsAsync()
    {
        var w = await WorldAsync();
        var period = w.Doc.PeriodKey.Value;
        var later = await new TestDocumentBuilder(sql.ConnectionString).AddPeriodInstanceAsync(w.Doc, new PeriodKey(period + 100));
        await w.Db.Database.ExecuteSqlRawAsync("ALTER TABLE ext.RowWindowValue NOCHECK CONSTRAINT ALL;");
        return (w, [(period, w.Doc.TableInstanceId), (period + 100, later.TableInstanceId)]);
    }

    /// <summary>Former values of fifty tables of others in each month, their numbers on both sides of the own one.</summary>
    private static async Task OthersAsync(World w, (int Period, long Table)[] months, int count)
    {
        foreach (var (period, table) in months)
        {
            await FormerValuesAsync(w.Db, count, table, period, others: 50);
        }
    }

    private static Task<int> FormerValuesAsync(EcrDbContext db, int count, long table, int period, int others = 0)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO ext.RowWindowValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, RowWindowMapId, SourceEntityId, SourceField, FromUtc, ToUtc,
                                            Summary, ComputedBy, TargetUnitId, PointCount, Status, RetrievedAt, IsCurrent)
            SELECT {period}, {table} + IIF({others} = 0, 0, IIF(n.N % 2 = 0, 1, -1) * (1000000000 + n.N % ({others} + 1))), NEWID(), 1, 1000003, 1, N'tag', {At}, {At},
                   0, 0, 1, 1, N'Fetched', {At}, 0
              FROM (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS N FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b) AS n;
            """);
}
