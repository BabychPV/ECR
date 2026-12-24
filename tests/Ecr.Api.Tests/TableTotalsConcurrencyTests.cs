using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// doc-server-paging §4, AC-D: an own edit is counted EXACTLY ONCE by <c>GET …/totals</c> plus the client's deltas, whatever
/// commits while the totals are being read. The client rule under test: a delta is added when its row version is above the
/// <c>watermark</c>, dropped when at or below it, and left out when the totals are not settled (no watermark).
/// </summary>
/// <remarks>
/// The interleaving is deterministic: the edit runs synchronously right before a chosen SQL command of the totals request
/// (the provider's "command is about to run" event), so no sleeps and no dependence on how the reader is written.
/// Both ways of summing are checked: in SQL, and through the slice pipeline (a row default sends the table there).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage2)]
[Trait(TestCategories.Category, TestCategories.Integration)]
public sealed class TableTotalsConcurrencyTests(PagingDatabase database) : IClassFixture<PagingDatabase>
{
    private const int Rows = 2100;
    private readonly SqlServerFixture sql = database.Sql;

    /// <summary>
    /// Lost edit: my edit of a row that is already read commits as V, somebody's edit of a later row as V+1 - and is read.
    /// "Highest version read" is V+1 although my edit is not in the sums.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_edit_behind_the_read_position_is_not_lost(bool pipeline)
    {
        await using var world = await World.CreateAsync(sql, pipeline).ConfigureAwait(true);
        var before = await world.TotalsAsync().ConfigureAwait(true);

        ulong own = 0;
        var cellsRead = false;
        world.BeforeCommand = text =>
        {
            if (IsCellRead(text))
            {
                cellsRead = true;
                return false;
            }

            if (!cellsRead || !text.Contains("TableRow", StringComparison.Ordinal))
            {
                return false;
            }

            own = world.Edit(rowIndex: 0, column: 1, plus: 1000);
            world.Edit(rowIndex: Rows - 1, column: 3, plus: 5);
            return true;
        };
        var during = await world.TotalsAsync().ConfigureAwait(true);

        Assert.True(own > 0, "the interleaving did not happen");
        AssertCountedOnce(before, during, own, world.Code(1));
    }

    /// <summary>Double count: my edit commits after the row versions of the page were read and before its values.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_edit_between_versions_and_values_is_not_counted_twice(bool pipeline)
    {
        await using var world = await World.CreateAsync(sql, pipeline).ConfigureAwait(true);
        var before = await world.TotalsAsync().ConfigureAwait(true);

        ulong own = 0;
        world.BeforeCommand = text =>
        {
            if (!IsCellRead(text))
            {
                return false;
            }

            own = world.Edit(rowIndex: 0, column: 1, plus: 1000);
            return true;
        };
        var during = await world.TotalsAsync().ConfigureAwait(true);

        Assert.True(own > 0, "the interleaving did not happen");
        AssertCountedOnce(before, during, own, world.Code(1));
    }

    /// <summary>
    /// An edit that is still uncommitted gets its version V before somebody's V+1 commits. Totals read then contain V+1 and
    /// not V: they must not claim V. They are not settled (no watermark, the client keeps its deltas and refetches); once
    /// the edit commits, the next totals are settled and contain it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_uncommitted_edit_is_never_claimed_by_the_watermark(bool pipeline)
    {
        await using var world = await World.CreateAsync(sql, pipeline).ConfigureAwait(true);
        var before = await world.TotalsAsync().ConfigureAwait(true);

        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(true);
        await using var open = (SqlTransaction)await connection.BeginTransactionAsync().ConfigureAwait(true);
        var own = world.Edit(rowIndex: 0, column: 1, plus: 1000, connection, open);
        world.Edit(rowIndex: Rows - 1, column: 3, plus: 5);

        var during = await world.TotalsAsync().ConfigureAwait(true);
        Assert.Equal(before.Sum(world.Code(1)), during.Sum(world.Code(1)));
        Assert.True(during.Watermark is null, "totals read next to an open edit must not be settled");

        await open.CommitAsync().ConfigureAwait(true);
        var after = await world.TotalsAsync().ConfigureAwait(true);
        Assert.True(after.Watermark >= own, "settled totals after the commit contain the edit");
        Assert.Equal(before.Sum(world.Code(1)) + 1000, after.Sum(world.Code(1)));
    }

    /// <summary>What the client shows for the column: server sum plus the delta when it is newer than the watermark.</summary>
    private static void AssertCountedOnce(Totals before, Totals during, ulong own, string code)
    {
        // Not settled totals are not shown with deltas: the client keeps the settled ones it has, plus the delta.
        var shown = during.Watermark is { } mark
            ? during.Sum(code) + (own > mark ? 1000 : 0)
            : before.Sum(code) + 1000;
        Assert.Equal(before.Sum(code) + 1000, shown);
    }

    private static bool IsCellRead(string text)
        => text.Contains("CellValue", StringComparison.Ordinal) && !text.Contains("UPDATE", StringComparison.Ordinal);

    private sealed record Totals(ulong? Watermark, IReadOnlyDictionary<string, decimal> Sums)
    {
        public decimal Sum(string code) => Sums[code];
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly SqlServerFixture _sql;
        private readonly TestDocument _doc;
        private readonly EcrApiFactory _app;
        private readonly HttpClient _client;
        private readonly SqlClientCommandCounter _hook;
        private readonly Dictionary<int, string> _codes;
        private bool _editing;

        private World(SqlServerFixture sql, TestDocument doc, EcrApiFactory app, HttpClient client, Dictionary<int, string> codes)
        {
            (_sql, _doc, _app, _client, _codes) = (sql, doc, app, client, codes);
            _hook = new SqlClientCommandCounter(new CommandTally(), command =>
            {
                if (BeforeCommand is { } before && !_editing && before(((DbCommand)command).CommandText))
                {
                    BeforeCommand = null;
                }

                return false;
            });
        }

        /// <summary>Called before every command until it returns true.</summary>
        public Func<string, bool>? BeforeCommand { get; set; }

        public static async Task<World> CreateAsync(SqlServerFixture sql, bool pipeline)
        {
            var (doc, _) = await TableRowsPagingApiTests.SeedAsync(sql, Rows, yearly: false).ConfigureAwait(false);
            var codes = await TableRowsPagingApiTests.CodesAsync(sql, doc).ConfigureAwait(false);
            if (pipeline)
            {
                await TableRowsPagingApiTests.SetRowDefaultAsync(sql, doc, rowIndex: 5, codes[doc.ColumnDefIds[1]], "7").ConfigureAwait(false);
            }

            var (user, _) = await TableRowsPagingApiTests.ReaderAsync(sql, doc, denyColumn: false).ConfigureAwait(false);
            var app = new EcrApiFactory(sql);
            var client = await TableRowsPagingApiTests.SignInAsync(app, user).ConfigureAwait(false);
            return new World(sql, doc, app, client, codes);
        }

        public string Code(int column) => _codes[_doc.ColumnDefIds[column]];

        public async Task<Totals> TotalsAsync()
        {
            using var json = await TableRowsPagingApiTests
                .GetAsync(_client, $"/api/v1/documents/{_doc.DocumentId}/tables/{_doc.TableInstanceId}/totals").ConfigureAwait(false);
            var root = json.RootElement;
            ulong? mark = root.TryGetProperty("watermark", out var w) && w.ValueKind == JsonValueKind.String
                ? BinaryPrimitives.ReadUInt64BigEndian(Convert.FromBase64String(w.GetString()!))
                : null;
            return new Totals(mark, root.GetProperty("columns").EnumerateObject()
                .ToDictionary(c => c.Name, c => TableRowsPagingApiTests.Dec(c.Value.GetProperty("sum")), StringComparer.Ordinal));
        }

        /// <summary>An edit as PATCH makes it: row version first, then the value, one transaction. Returns the version.</summary>
        public ulong Edit(int rowIndex, int column, int plus, SqlConnection? connection = null, SqlTransaction? transaction = null)
        {
            _editing = true;
            var own = connection is null ? new SqlConnection(_sql.ConnectionString) : null;
            try
            {
                own?.Open();
                using var command = (connection ?? own)!.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    """
                    SET NOCOUNT ON;
                    BEGIN TRAN;
                    DECLARE @v TABLE (V binary(8));
                    UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME() OUTPUT inserted.RowVersion INTO @v WHERE PeriodKey = @p AND Id = @r;
                    UPDATE doc.CellValue SET ValueNumeric = ValueNumeric + @plus WHERE PeriodKey = @p AND TableRowId = @r AND ColumnDefId = @c;
                    COMMIT;
                    SELECT V FROM @v;
                    """;
                command.Parameters.Add("@p", SqlDbType.Int).Value = _doc.PeriodKey.Value;
                command.Parameters.Add("@r", SqlDbType.BigInt).Value = _doc.RowIds[rowIndex];
                command.Parameters.Add("@c", SqlDbType.Int).Value = _doc.ColumnDefIds[column];
                command.Parameters.Add("@plus", SqlDbType.Int).Value = plus;
                return BinaryPrimitives.ReadUInt64BigEndian((byte[])command.ExecuteScalar()!);
            }
            finally
            {
                own?.Dispose();
                _editing = false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _hook.Dispose();
            _client.Dispose();
            await _app.DisposeAsync().ConfigureAwait(false);
        }
    }
}
