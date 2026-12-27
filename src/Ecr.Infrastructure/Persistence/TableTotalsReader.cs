using System.Data;
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Persistence;

/// <summary>doc-server-paging §4: SQL side of the table totals (<see cref="ITableTotalsReader"/>).</summary>
/// <remarks>
/// Separate statements, on purpose: under RCSI each one sees the commits made before IT starts, which is what the
/// mark - read - check order of the caller relies on. SNAPSHOT isolation is off by decision (<c>06-rcsi.sql</c>).
/// </remarks>
public sealed class TableTotalsReader(EcrDbContext db, ArchiveAwareCellReader? archive = null) : ITableTotalsReader
{
    private const string MarkSql = "SELECT CAST(MIN_ACTIVE_ROWVERSION() AS binary(8));";

    /// <summary>FORCESEEK: otherwise the plan scans the clustered partition of the period, the rows of ALL documents.</summary>
    private const string StateSql = """
        SELECT CAST(MAX(r.RowVersion) AS binary(8)), COUNT(CASE WHEN r.IsDeleted = 0 THEN 1 END), COUNT(*)
          FROM doc.TableRow r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId)))
         WHERE r.PeriodKey = @period AND r.TableInstanceId = @instance;
        """;

    /// <summary>
    /// Numbers of every column: sum and count, cells, explicitly empty cells (an empty cell holds no value,
    /// <c>CK_CellValue_Empty</c>). As little work per cell as possible: grouped by the column only, the wanted columns are
    /// picked by the caller, no predicate on a value column (the first run would wait for statistics on it). FORCESEEK: one
    /// seek per row of THIS table; a merge over the period's partition would read the cells of all documents.
    /// </summary>
    private const string NumbersSql = """
        SELECT c.ColumnDefId, SUM(c.ValueNumeric), COUNT(c.ValueNumeric), COUNT(*), SUM(CAST(c.IsEmpty AS int))
        """ + CellsOfTable + RowsPlace + " GROUP BY c.ColumnDefId" + OneThread;

    /// <summary>Where the rows are chosen: those of a filtered view, or all but the balance and group rows; removed when every row counts.</summary>
    private const string RowsPlace = "/*rows*/";

    /// <summary>PR 4: the rows of a filtered view, one parameter whatever their number.</summary>
    private const string RowsFilter = """

           AND r.Id IN (SELECT j.value FROM OPENJSON(@rows) WITH (value bigint '$') j)
        """;

    /// <summary>The rows that take no part in the sums of the whole table: a few, whatever its size.</summary>
    private const string RowsExcept = """

           AND NOT EXISTS (SELECT 1 FROM OPENJSON(@rows) WITH (value bigint '$') j WHERE j.value = r.Id)
        """;

    /// <summary>Filled cells of the given columns that hold no number (text in a formula column): rare, read as they are.</summary>
    private const string OthersSql = """
        SELECT c.ColumnDefId, c.ValueDate, c.ValueBool, c.ValueString, c.ValueRegistryEntryId, c.ValueUnitId
        """ + CellsOfTable + """
         AND c.IsEmpty = 0 AND c.ValueNumeric IS NULL
           AND c.ColumnDefId IN (SELECT j.value FROM OPENJSON(@columns) WITH (value int '$') j)
        """ + RowsPlace + OneThread;

    /// <summary>
    /// One thread for one reader. A large table got a parallel plan; 100 people opening it at once took all worker threads and
    /// the server refused some of them (error 8642).
    /// </summary>
    private const string OneThread = " OPTION (MAXDOP 1);";

    /// <summary>E06: the live rows and their place on the page.</summary>
    private const string PlaceOfRow = """
        ROW_NUMBER() OVER (ORDER BY ISNULL(d.Ordinal, 2147483647), r.Id) AS Place
                 FROM doc.TableRow r
                 LEFT JOIN cfg.RowDef d ON d.TableDefId = @table AND d.RowKey = r.RowKey AND d.IsDeleted = 0
        """;

    private const string RowsOfInstance = """

                WHERE r.PeriodKey = @period AND r.TableInstanceId = @instance AND r.IsDeleted = 0
        """ + RowsPlace;

    /// <summary>
    /// F11: the server doesn't know how many columns the parameter names and would set aside ten to fifty times the memory it uses (up to
    /// 402 MB measured, 10 MB used); many people open a table at once. A new plan for each question (11-114 ms measured): one made for a table of
    /// five rows took 24.6 s instead of 2.4 s for 14,400 rows, because it had the memory of five.
    /// </summary>
    private const string OneThreadLittleMemory = " OPTION (RECOMPILE, MAXDOP 1, MAX_GRANT_PERCENT = 3);";

    /// <summary>
    /// E06: numbers by column and unit where all columns take their unit from one place. The unit is looked up below the numbering of the rows,
    /// so once for each row, whatever the number of columns. One line for each column and unit comes back.
    /// </summary>
    private const string NumbersOfOnePlaceSql = """
        SELECT c.ColumnDefId, x.UnitId, SUM(c.ValueNumeric), COUNT(c.ValueNumeric), COUNT(*), SUM(CAST(c.IsEmpty AS int))
          FROM (
               SELECT r.Id, COALESCE(u.ValueUnitId, CASE WHEN u.TableRowId IS NULL THEN @defaultUnit END, d.UnitId) AS UnitId,

        """ + PlaceOfRow + """

                 LEFT JOIN doc.CellValue u WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId, ColumnDefId)))
                   ON u.PeriodKey = r.PeriodKey AND u.PeriodKey = @period AND u.TableRowId = r.Id AND u.ColumnDefId = @unitColumn
        """ + RowsOfInstance + """
        ) x
          JOIN doc.CellValue c WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId))) ON c.PeriodKey = @period AND c.TableRowId = x.Id
         WHERE c.ColumnDefId IN (SELECT j.ColumnDefId FROM OPENJSON(@columns) WITH (ColumnDefId int '$.c') j)
         GROUP BY c.ColumnDefId, x.UnitId
         ORDER BY c.ColumnDefId, MIN(CASE WHEN c.ValueNumeric IS NOT NULL THEN x.Place END)
        """ + OneThreadLittleMemory;

    /// <summary>
    /// F11: the same for columns with different places of the unit, in two passes over the cells of the table: the unit cells, then the numbers.
    /// A look-up of the unit for each number would cost a seek for each cell.
    /// </summary>
    private const string NumbersOfPlacesSql = """
        WITH x AS (
               SELECT r.Id, d.UnitId,

        """ + PlaceOfRow + RowsOfInstance + """
        ),
        p AS (
               SELECT j.ColumnDefId, j.UnitColumn, j.DefaultUnit
                 FROM OPENJSON(@columns) WITH (ColumnDefId int '$.c', UnitColumn int '$.u', DefaultUnit int '$.d') j),
        u AS (
               SELECT c.TableRowId, c.ColumnDefId, c.ValueUnitId
                 FROM x
                 JOIN doc.CellValue c WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId))) ON c.PeriodKey = @period AND c.TableRowId = x.Id
                WHERE c.ColumnDefId IN (SELECT p.UnitColumn FROM p))
        SELECT c.ColumnDefId, v.UnitId, SUM(c.ValueNumeric), COUNT(c.ValueNumeric), COUNT(*), SUM(CAST(c.IsEmpty AS int))
          FROM x
          JOIN doc.CellValue c WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId))) ON c.PeriodKey = @period AND c.TableRowId = x.Id
          JOIN p ON p.ColumnDefId = c.ColumnDefId
          LEFT JOIN u ON u.TableRowId = x.Id AND u.ColumnDefId = p.UnitColumn
         CROSS APPLY (SELECT COALESCE(u.ValueUnitId, CASE WHEN u.TableRowId IS NULL THEN p.DefaultUnit END, x.UnitId) AS UnitId) v
         GROUP BY c.ColumnDefId, v.UnitId
         ORDER BY c.ColumnDefId, MIN(CASE WHEN c.ValueNumeric IS NOT NULL THEN x.Place END)
        """ + OneThreadLittleMemory;

    /// <summary>How many rows there are of each unit, for each place of the unit.</summary>
    private const string UnitRowsSql = """
        SELECT p.UnitColumn, v.UnitId, COUNT(*)
          FROM (
               SELECT r.Id, d.UnitId,

        """ + PlaceOfRow + RowsOfInstance + """
        ) x
         CROSS JOIN OPENJSON(@places) WITH (UnitColumn int '$.u', DefaultUnit int '$.d') p
          LEFT JOIN doc.CellValue u WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId, ColumnDefId)))
            ON u.PeriodKey = @period AND u.TableRowId = x.Id AND u.ColumnDefId = p.UnitColumn
         CROSS APPLY (SELECT COALESCE(u.ValueUnitId, CASE WHEN u.TableRowId IS NULL THEN p.DefaultUnit END, x.UnitId) AS UnitId) v
         GROUP BY p.UnitColumn, v.UnitId
         ORDER BY p.UnitColumn, MIN(x.Place)
        """ + OneThreadLittleMemory;

    private const string CellsOfTable = """

          FROM doc.TableRow r
          JOIN doc.CellValue c WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId)))
            ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
         WHERE r.PeriodKey = @period AND c.PeriodKey = @period AND r.TableInstanceId = @instance AND r.IsDeleted = 0
        """;

    /// <inheritdoc />
    public Task<ulong> MarkAsync(CancellationToken ct)
        => RunAsync(MarkSql, _ => { }, async reader =>
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            return SheetChangeStore.ToVersion((byte[])reader.GetValue(0)) - 1;
        }, ct);

    /// <inheritdoc />
    public Task<TableVersionState> StateAsync(long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
        => RunAsync(StateSql, p => Bind(p, tableInstanceId, periodKey), async reader =>
        {
            await reader.ReadAsync(ct).ConfigureAwait(false);
            return new TableVersionState(
                reader.IsDBNull(0) ? 0 : SheetChangeStore.ToVersion((byte[])reader.GetValue(0)), reader.GetInt32(1), reader.GetInt32(2));
        }, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ColumnCellGroup>?> GroupsAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<int> columnDefIds, IReadOnlyCollection<long>? rowIds,
        IReadOnlyCollection<long> exceptRowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columnDefIds);
        ArgumentNullException.ThrowIfNull(exceptRowIds);

        if (await IsArchivedAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false))
        {
            return null;
        }

        var wanted = columnDefIds.ToHashSet();
        var (of, bindRows) = Chosen(tableInstanceId, periodKey, rowIds, exceptRowIds);

        var groups = new List<ColumnCellGroup>();
        var others = new List<int>();
        await RunAsync(of(NumbersSql), bindRows, async reader =>
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var (column, numbers) = (reader.GetInt32(0), reader.GetInt32(2));
                if (!wanted.Contains(column))
                {
                    continue;
                }

                if (numbers > 0)
                {
                    groups.Add(new ColumnCellGroup(column, new CellValueData { ValueNumeric = ToDecimal(reader.GetSqlDecimal(1)) }, numbers));
                }

                if (reader.GetInt32(4) is > 0 and var empty)
                {
                    groups.Add(new ColumnCellGroup(column, new CellValueData { IsEmpty = true }, empty));
                }

                if (reader.GetInt32(3) > numbers + reader.GetInt32(4))
                {
                    others.Add(column);
                }
            }

            return true;
        }, ct).ConfigureAwait(false);
        if (others.Count == 0)
        {
            return groups;
        }

        return await RunAsync(
            of(OthersSql),
            p =>
            {
                bindRows(p);
                p.Add("@columns", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(others);
            },
            async reader =>
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    groups.Add(new ColumnCellGroup(
                        reader.GetInt32(0),
                        new CellValueData
                        {
                            ValueDate = reader.IsDBNull(1) ? null : reader.GetDateTime(1),
                            ValueBool = reader.IsDBNull(2) ? null : reader.GetBoolean(2),
                            ValueString = reader.IsDBNull(3) ? null : reader.GetString(3),
                            ValueRegistryEntryId = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                            ValueUnitId = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                        },
                        Cells: 1));
                }

                return groups;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UnitCellGroup>?> UnitGroupsAsync(
        long tableInstanceId, PeriodKey periodKey, int tableDefId, IReadOnlyCollection<UnitOfColumn> columns,
        IReadOnlyCollection<long>? rowIds, IReadOnlyCollection<long> exceptRowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(exceptRowIds);

        if (await IsArchivedAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false))
        {
            return null;
        }

        var (of, bindRows) = Chosen(tableInstanceId, periodKey, rowIds, exceptRowIds);
        void BindJson(SqlParameterCollection p, string name, string value)
        {
            bindRows(p);
            p.Add("@table", SqlDbType.Int).Value = tableDefId;
            p.Add(name, SqlDbType.NVarChar, -1).Value = value;
        }

        var groups = new List<UnitCellGroup>();
        var named = JsonSerializer.Serialize(columns.Select(c => new { c = c.ColumnDefId, u = c.UnitColumnDefId, d = c.DefaultUnitId }));
        var onePlace = columns.DistinctBy(c => c.UnitColumnDefId).Count() == 1;
        await RunAsync(of(onePlace ? NumbersOfOnePlaceSql : NumbersOfPlacesSql), p =>
        {
            BindJson(p, "@columns", named);
            if (onePlace)
            {
                p.Add("@unitColumn", SqlDbType.Int).Value = (object?)columns.First().UnitColumnDefId ?? DBNull.Value;
                p.Add("@defaultUnit", SqlDbType.Int).Value = (object?)columns.First().DefaultUnitId ?? DBNull.Value;
            }
        }, async reader =>
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                groups.Add(new UnitCellGroup(
                    reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetInt32(1),
                    reader.IsDBNull(2) ? 0 : ToDecimal(reader.GetSqlDecimal(2)), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5)));
            }

            return true;
        }, ct).ConfigureAwait(false);
        if (columns.Any(c => c.WithRows))
        {
            var places = JsonSerializer.Serialize(
                columns.Where(c => c.WithRows).DistinctBy(c => c.UnitColumnDefId).Select(c => new { u = c.UnitColumnDefId, d = c.DefaultUnitId }));
            await RunAsync(of(UnitRowsSql), p => BindJson(p, "@places", places), async reader =>
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    groups.Add(new UnitCellGroup(
                        null, reader.IsDBNull(1) ? null : reader.GetInt32(1), 0, 0, reader.GetInt32(2), 0,
                        reader.IsDBNull(0) ? null : reader.GetInt32(0)));
                }

                return true;
            }, ct).ConfigureAwait(false);
        }

        return groups;
    }

    /// <summary>V8-02: an interrupted restore leaves a part of the year in doc.*; the archive is the source then (as in the slice).</summary>
    private async Task<bool> IsArchivedAsync(long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
        => archive is not null
           && (await archive.ArchivedOfHotInstancesAsync([tableInstanceId], [periodKey.Value], ct).ConfigureAwait(false)).Count > 0;

    /// <summary>The rows of a statement: its text and its parameters.</summary>
    private static (Func<string, string> Text, Action<SqlParameterCollection> Bind) Chosen(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<long>? rowIds, IReadOnlyCollection<long> exceptRowIds)
    {
        var rows = rowIds is null && exceptRowIds.Count == 0 ? null : JsonSerializer.Serialize(rowIds ?? exceptRowIds);
        var choice = rows is null ? string.Empty : rowIds is null ? RowsExcept : RowsFilter;
        return (
            sql => sql.Replace(RowsPlace, choice, StringComparison.Ordinal),
            p =>
            {
                Bind(p, tableInstanceId, periodKey);
                if (rows is not null)
                {
                    p.Add("@rows", SqlDbType.NVarChar, -1).Value = rows;
                }
            });
    }

    /// <summary>
    /// <c>decimal(38,16)</c> of SUM as <c>decimal</c>: <c>GetDecimal</c> throws above 28 digits even when the tail is zeros;
    /// parsing rounds the tail, as adding the values one by one in C# does.
    /// </summary>
    private static decimal ToDecimal(System.Data.SqlTypes.SqlDecimal value)
        => decimal.Parse(value.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture);

    private static void Bind(SqlParameterCollection parameters, long tableInstanceId, PeriodKey periodKey)
    {
        parameters.Add("@period", SqlDbType.Int).Value = periodKey.Value;
        parameters.Add("@instance", SqlDbType.BigInt).Value = tableInstanceId;
    }

    private async Task<T> RunAsync<T>(
        string sql, Action<SqlParameterCollection> bind, Func<SqlDataReader, Task<T>> read, CancellationToken ct)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = db.Database.GetCommandTimeout() ?? command.CommandTimeout;
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction() as SqlTransaction;
            bind(command.Parameters);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await read(reader).ConfigureAwait(false);
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }
}
