using System.Collections.Concurrent;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging §8: the contract of <see cref="ITableQueryCellReader"/> - an empty list means «nobody has filled these
/// columns», <c>null</c> means «ask <see cref="ICellStore"/>, the archive holds this instance», and stored cells plus
/// <see cref="ITableQueryCellReader.OverlayOwnersAsync"/> are the logical slice of the asked columns. Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableQueryCellReaderTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private const int ArchivedPeriod = 204902;
    private readonly SqlServerFixture sql = database.Sql;

    [Fact]
    public async Task Empty_column_and_instance_without_rows_give_an_empty_list_and_a_filled_column_its_cells()
    {
        var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, 20, yearly: false).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM doc.CellValue WHERE ColumnDefId = {doc.ColumnDefIds[5]}").ConfigureAwait(true);
            Assert.Empty((await ReadAsync(app, doc, [doc.ColumnDefIds[5]]).ConfigureAwait(true))!);
            Assert.Equal(20, (await ReadAsync(app, doc, [doc.ColumnDefIds[5], doc.ColumnDefIds[6]]).ConfigureAwait(true))!.Count);

            // No live rows at all: still a hot instance, not an archived one.
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE doc.TableRow SET IsDeleted = 1 WHERE TableInstanceId = {doc.TableInstanceId}").ConfigureAwait(true);
            Assert.Empty((await ReadAsync(app, doc, [doc.ColumnDefIds[6]]).ConfigureAwait(true))!);
        }
    }

    [Fact]
    public async Task Archived_instance_gives_null_and_the_store_has_the_values()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, ArchivedPeriod, ArchivedPeriod).ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(ArchivedPeriod, columnCount: 3, rowCount: 4).ConfigureAwait(true);
        await builder.OpenPeriodAsync(doc).ConfigureAwait(true);
        await using (var db = builder.CreateContext())
        {
            db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                SELECT r.PeriodKey, r.Id, {doc.ColumnDefIds[1]}, {doc.TableDefId}, r.Ordinal + 10, 0, 0
                  FROM doc.TableRow AS r WHERE r.PeriodKey = {ArchivedPeriod} AND r.TableInstanceId = {doc.TableInstanceId};
                UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id = {doc.ProjectId};
                EXEC arc.usp_ArchiveYear @ProjectId = {doc.ProjectId}, @FromPeriodKey = {ArchivedPeriod}, @ToPeriodKey = {ArchivedPeriod};
                """).ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        Assert.Null(await ReadAsync(app, doc, [doc.ColumnDefIds[1]]).ConfigureAwait(true));
        Assert.Null(await ReadAsync(app, doc, [doc.ColumnDefIds[2]]).ConfigureAwait(true)); // empty there too: the archive decides
        using var scope = app.Services.CreateScope();
        var cells = await scope.ServiceProvider.GetRequiredService<ICellStore>()
            .ReadSliceAsync(doc.TableInstanceId, doc.PeriodKey, CancellationToken.None).ConfigureAwait(true);
        Assert.Equal(4, cells.Count(c => c.Address.ColumnDefId == doc.ColumnDefIds[1] && c.Value.ValueNumeric >= 10));
    }

    [Fact]
    public async Task Stored_cells_with_the_owner_overlay_are_the_logical_slice_of_the_asked_columns_and_nothing_else()
    {
        var doc = await TableQueryYearLayoutTests.ArrangeAsync(sql).ConfigureAwait(true);
        List<int> columns;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == doc.TableDefId).Select(c => c.Id).ToListAsync().ConfigureAwait(true);
        }

        using var app = new EcrApiFactory(sql);
        using var scope = app.Services.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<ITableQueryCellReader>();
        var slice = await scope.ServiceProvider.GetRequiredService<ICellStore>()
            .ReadSliceAsync(doc.TableInstanceId, doc.PeriodKey, CancellationToken.None).ConfigureAwait(true);
        var november = doc.MonthColumnDefIds[10];
        var fromOwner = 0;
        foreach (var asked in columns.Select(c => new[] { c }).Append([columns[0], november]).Append([.. columns]))
        {
            var stored = await reader.ReadColumnsAsync(doc.TableInstanceId, doc.PeriodKey, asked, CancellationToken.None).ConfigureAwait(true);
            var logical = await reader.OverlayOwnersAsync(doc.TableInstanceId, doc.PeriodKey, stored!, asked, CancellationToken.None).ConfigureAwait(true);
            Assert.Equal(Texts(slice.Where(c => asked.Contains(c.Address.ColumnDefId))), Texts(logical));
            fromOwner += logical.Count(c => c.Address.ColumnDefId == november && c.Value.ValueNumeric >= 11_000);
        }

        Assert.True(fromOwner > 0, "no November value came from its owner: the equality proves nothing");
    }

    /// <summary>
    /// The column filter of the owner overlay is off for every other caller: a whole slice sends exactly the text of the
    /// public owner queries (which this change does not touch), a filtered read sends another one.
    /// </summary>
    [Fact]
    public async Task Owner_overlay_without_a_column_filter_sends_the_same_sql_as_before()
    {
        var doc = await TableQueryYearLayoutTests.ArrangeAsync(sql).ConfigureAwait(true);
        using var app = new EcrApiFactory(sql);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EcrDbContext>();

        // The March view: plain columns and M1 belong to January (the anchor), M2, M4..M12 to their months, F11 and C11 to November.
        int[] months = [202601, 202602, 202604, 202605, 202606, 202607, 202608, 202609, 202610, 202611, 202612];
        using var inputs = MonthRoutedCellStore.OwnerCellsQuery(db, doc.DocumentId, months.ToList(), new List<int> { doc.TableDefId }, new List<int> { 202601 })
            .CreateDbCommand();
        using var computed = MonthRoutedCellStore
            .OwnerComputedCellsQuery(db, doc.DocumentId, new List<int> { 202611 }, new List<int> { doc.TableDefId }, new List<int>())
            .CreateDbCommand();

        var sent = new ConcurrentQueue<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            sent.Enqueue(command.CommandText);
            return true;
        });
        await scope.ServiceProvider.GetRequiredService<ICellStore>()
            .ReadSliceAsync(doc.TableInstanceId, doc.PeriodKey, CancellationToken.None).ConfigureAwait(true);
        Assert.Contains(inputs.CommandText, sent);
        Assert.Contains(computed.CommandText, sent);

        sent.Clear();
        await scope.ServiceProvider.GetRequiredService<ITableQueryCellReader>()
            .OverlayOwnersAsync(doc.TableInstanceId, doc.PeriodKey, [], [doc.MonthColumnDefIds[10]], CancellationToken.None).ConfigureAwait(true);
        Assert.DoesNotContain(inputs.CommandText, sent);
        Assert.Contains(sent, text => text.Contains("[OwnerPeriodKey]", StringComparison.Ordinal) && text.Contains("ColumnDefId] =", StringComparison.Ordinal));
    }

    private static List<string> Texts(IEnumerable<CellRecord> cells)
        => [.. cells.Select(c => $"{c.Address} {c.Value}").Order(StringComparer.Ordinal)];

    private static async Task<IReadOnlyList<CellRecord>?> ReadAsync(EcrApiFactory app, TestDocument doc, int[] columns)
    {
        using var scope = app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ITableQueryCellReader>()
            .ReadColumnsAsync(doc.TableInstanceId, doc.PeriodKey, columns, CancellationToken.None).ConfigureAwait(false);
    }
}
