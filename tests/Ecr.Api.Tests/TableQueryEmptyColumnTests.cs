using System.Collections.Concurrent;
using System.Reflection;
using Ecr.Application.Documents.TableQuery;
using Ecr.Application.Ports;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging PR 4: a column nobody has filled is a normal case. A server query on it must not read the whole
/// table, and «no cells in this column» must not be taken for «this year is in the archive» - nor the other way round.
/// Synthetic data only.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableQueryEmptyColumnTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private const int ArchivedPeriod = 204901;
    private readonly SqlServerFixture sql = database.Sql;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_column_or_table_answers_without_a_full_slice_read(bool wholeTableEmpty)
    {
        var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, 300, yearly: false).ConfigureAwait(true);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
        var emptyId = doc.ColumnDefIds[5];
        await ExecuteAsync(wholeTableEmpty
            ? $"DELETE FROM doc.CellValue WHERE TableDefId = {doc.TableDefId}"
            : $"DELETE FROM doc.CellValue WHERE ColumnDefId = {emptyId}").ConfigureAwait(true);

        var reads = new ConcurrentQueue<string>();
        using var app = new EcrApiFactory(sql) { ExtraServices = services => RecordingCellStore.Record(services, reads) };
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(true);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        var (columns, rows) = await TableQueryApiTests.ClientViewAsync(client, table).ConfigureAwait(true);
        var empty = await CodeAsync(emptyId).ConfigureAwait(true);
        Assert.All(rows, r => Assert.False(r.Cells.ContainsKey(empty)));

        // Control: the recorder does see the slice's own read.
        Assert.Contains(reads, r => r.StartsWith("ReadSlice", StringComparison.Ordinal));

        foreach (var query in new[]
                 {
                     new TableViewQuery([new QueryFilter(empty, "empty")], []),
                     new TableViewQuery([new QueryFilter(empty, "notEmpty")], []),
                     new TableViewQuery([], [new QuerySort(empty, "desc")]),
                 })
        {
            reads.Clear();
            var actual = await TableQueryApiTests.QueryAsync(client, table, query).ConfigureAwait(true);
            Assert.Equal(TableQueryEngine.Apply(columns, rows, query, "en").Order, actual.RowKeys);
            Assert.Empty(reads);
        }

        reads.Clear();
        using var distinct = await TableRowsPagingApiTests.GetAsync(client, $"{table}/columns/{empty}/distinct").ConfigureAwait(true);
        Assert.Equal(1, distinct.RootElement.GetProperty("totalDistinct").GetInt32());
        Assert.Equal(rows.Count, distinct.RootElement.GetProperty("values")[0].GetProperty("count").GetInt32());
        Assert.Empty(reads);
    }

    [Fact]
    public async Task Archived_year_gives_the_archived_values_for_filled_and_for_empty_columns()
    {
        await PartitionBounds.EnsureAsync(sql.ConnectionString, ArchivedPeriod, ArchivedPeriod).ConfigureAwait(true);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(ArchivedPeriod, columnCount: 4, rowCount: 6).ConfigureAwait(true);
        await builder.OpenPeriodAsync(doc).ConfigureAwait(true);
        var filledId = doc.ColumnDefIds[1];
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            SELECT r.PeriodKey, r.Id, {filledId}, {doc.TableDefId}, (r.Ordinal * 37) % 11 + 1, 0, 0
              FROM doc.TableRow AS r WHERE r.PeriodKey = {ArchivedPeriod} AND r.TableInstanceId = {doc.TableInstanceId};
            """).ConfigureAwait(true);
        var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(true);
        var filled = await CodeAsync(filledId).ConfigureAwait(true);
        var empty = await CodeAsync(doc.ColumnDefIds[2]).ConfigureAwait(true);

        var hot = await AnswersAsync(doc, user, filled, empty).ConfigureAwait(true);
        Assert.StartsWith("6 of 6", hot[0], StringComparison.Ordinal);
        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01' WHERE Id = {doc.ProjectId};
            EXEC arc.usp_ArchiveYear @ProjectId = {doc.ProjectId}, @FromPeriodKey = {ArchivedPeriod}, @ToPeriodKey = {ArchivedPeriod};
            """).ConfigureAwait(true);
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM doc.TableRow WHERE TableInstanceId = {doc.TableInstanceId}").ConfigureAwait(true));

        Assert.Equal(hot, await AnswersAsync(doc, user, filled, empty).ConfigureAwait(true));
    }

    private async Task<List<string>> AnswersAsync(TestDocument doc, string user, string filled, string empty)
    {
        using var app = new EcrApiFactory(sql);
        using var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(false);
        var table = $"/api/v1/documents/{doc.DocumentId}/tables/{doc.TableInstanceId}";
        var answers = new List<string>();
        foreach (var query in new[]
                 {
                     new TableViewQuery([new QueryFilter(filled, "notEmpty")], [new QuerySort(filled, "desc")]),
                     new TableViewQuery([new QueryFilter(filled, "ge", "5")], []),
                     new TableViewQuery([new QueryFilter(empty, "empty")], []),
                     new TableViewQuery([new QueryFilter(empty, "notEmpty")], []),
                 })
        {
            var r = await TableQueryApiTests.QueryAsync(client, table, query).ConfigureAwait(false);
            answers.Add($"{r.Matched} of {r.Total}: {string.Join(',', r.RowKeys)}");
        }

        foreach (var code in new[] { filled, empty })
        {
            using var distinct = await TableRowsPagingApiTests.GetAsync(client, $"{table}/columns/{code}/distinct").ConfigureAwait(false);
            answers.Add(distinct.RootElement.GetRawText());
        }

        return answers;
    }

    private async Task<string> CodeAsync(int columnDefId)
        => (string)await ScalarAsync($"SELECT Code FROM cfg.ColumnDef WHERE Id = {columnDefId}").ConfigureAwait(false);

    private async Task<object> ScalarAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        return (await command.ExecuteScalarAsync().ConfigureAwait(false))!;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }
}

/// <summary>Pass-through <see cref="ICellStore"/> that records the called methods.</summary>
public class RecordingCellStore : DispatchProxy
{
    /// <summary>The real store.</summary>
    public ICellStore Inner { get; set; } = null!;

    /// <summary>Names of the called methods.</summary>
    public ConcurrentQueue<string> Reads { get; set; } = null!;

    /// <summary>Wraps the registered <see cref="ICellStore"/>: a call goes through and leaves its name in <paramref name="reads"/>.</summary>
    public static void Record(IServiceCollection services, ConcurrentQueue<string> reads)
    {
        var registered = services.Last(d => d.ServiceType == typeof(ICellStore)).ImplementationFactory!;
        services.AddScoped(sp =>
        {
            var proxy = DispatchProxy.Create<ICellStore, RecordingCellStore>();
            var recorder = (RecordingCellStore)(object)proxy;
            recorder.Inner = (ICellStore)registered(sp);
            recorder.Reads = reads;
            return proxy;
        });
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        Reads.Enqueue(targetMethod!.Name);
        return targetMethod.Invoke(Inner, args);
    }
}
