using System.Data;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Bulk load through <see cref="SqlBulkCopy"/> (D-05).
/// </summary>
/// <remarks>
/// <c>Id</c> for <c>TableRow</c> comes from a <c>SEQUENCE</c>, not
/// <c>IDENTITY</c>: the values are needed **before** the insert, so rows and
/// cells load in a single pass. With <c>IDENTITY</c> it would take two steps with
/// <c>OUTPUT</c>, and <c>OUTPUT</c> conflicts with triggers (B02 §2.3).
/// </remarks>
public sealed class BulkCellLoader(string connectionString, int batchSize)
{
    /// <summary>
    /// The <c>doc.CellValue</c> columns in the order in which it returns them.
    /// <see cref="CellRecordReader"/>.
    /// </summary>
    /// <remarks>
    /// The mapping is explicit, by name. The default ordinal mapping silently
    /// drifts on the first change to the column order in the table, and <c>SqlBulkCopy</c>
    /// does not complain - it just writes the wrong thing.
    /// </remarks>
    private static readonly string[] Columns =
    [
        "PeriodKey",
        "TableRowId",
        "ColumnDefId",
        "TableDefId",
        "ValueString",
        "ValueNumeric",
        "ValueDate",
        "ValueBool",
        "ValueRegistryEntryId",
        "ValueUnitId",
        "IsCalculated",
        "IsEmpty",
    ];

    /// <summary>Loads the cells.</summary>
    public async Task LoadAsync(IReadOnlyList<CellRecord> records, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return;
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        // TableLock: without it SqlBulkCopy takes row locks and loses
        // minimal logging - on millions of rows that is a difference of several times.
        //
        // ⛔ CheckConstraints is MANDATORY. By default SqlBulkCopy
        // performs no checks and leaves foreign keys UNTRUSTED - i.e.
        // a cell with a column of another table would slip past `FK_CellValue_Column`
        // (`A7-27`), and the optimizer would then ignore the key on the hottest
        // table of the system. Observed when, after volume generation, two
        // `doc.CellValue` keys became untrusted although deployment left them
        // trusted.
        //
        // ⚠ There is a cost: the check slows the load down. But the speed here
        // is needed precisely to measure the system - and a system with
        // constraints disabled is a different system.
        using var copy = new SqlBulkCopy(
            connection,
            SqlBulkCopyOptions.TableLock | SqlBulkCopyOptions.CheckConstraints,
            externalTransaction: null)
        {
            DestinationTableName = "doc.CellValue",
            BatchSize = batchSize,
            BulkCopyTimeout = 0,
        };

        foreach (var column in Columns)
        {
            copy.ColumnMappings.Add(column, column);
        }

        // IDataReader, not DataTable: 108 million rows do not fit into
        // memory as a DataTable, and even one million costs gigabytes.
        using var reader = new CellRecordReader(records);
        await copy.WriteToServerAsync(reader, ct).ConfigureAwait(false);
    }

    /// <summary>Reserves a range of identifiers from the sequence.</summary>
    /// <returns>The first value of the range; <paramref name="count"/> consecutive values follow.</returns>
    /// <remarks>
    /// One call for the whole batch, not per row: <c>NEXT VALUE FOR</c> in a loop over
    /// 100 thousand rows is 100 thousand round trips to the system structures.
    /// </remarks>
    public async Task<long> ReserveIdsAsync(string sequenceName, int count, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sequenceName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = "sys.sp_sequence_get_range";
        command.CommandType = CommandType.StoredProcedure;
        command.Parameters.AddWithValue("@sequence_name", sequenceName);
        command.Parameters.AddWithValue("@range_size", count);

        var first = command.Parameters.Add("@range_first_value", SqlDbType.Variant);
        first.Direction = ParameterDirection.Output;

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return Convert.ToInt64(first.Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Streaming wrapper of <see cref="CellRecord"/> as an <see cref="IDataReader"/>.
    /// </summary>
    /// <remarks>
    /// Only the members that <see cref="SqlBulkCopy"/> actually calls are implemented:
    /// <c>FieldCount</c>, <c>Read</c>, <c>GetValue</c>, <c>GetOrdinal</c>,
    /// <c>GetName</c>. The rest throw <see cref="NotSupportedException"/> - this is
    /// more honest than a silent <c>null</c>, which would turn a call error into
    /// corrupted data.
    /// </remarks>
    private sealed class CellRecordReader(IReadOnlyList<CellRecord> records) : IDataReader
    {
        private int _index = -1;

        private CellRecord Current => records[_index];

        public int FieldCount => Columns.Length;

        public bool Read()
        {
            _index++;
            return _index < records.Count;
        }

        public object GetValue(int i)
        {
            var record = Current;
            // ✎ fx-issues-counters-1215: a whitespace-only text is written as an explicit empty value (`CellValueData.Normalized`).
            var value = record.Value.Normalized();

            return i switch
            {
                0 => record.Address.PeriodKey.Value,
                1 => record.Address.TableRowId,
                2 => record.Address.ColumnDefId,
                3 => record.TableDefId,
                4 => (object?)value.ValueString ?? DBNull.Value,
                5 => (object?)value.ValueNumeric ?? DBNull.Value,
                6 => (object?)value.ValueDate ?? DBNull.Value,
                7 => (object?)value.ValueBool ?? DBNull.Value,
                // ⛔ Narrowed to int on purpose: the physical column `doc.CellValue
                // .ValueRegistryEntryId` stays `int` (RegistryEntry.Id is
                // long in the CLR, converted to int only for storage,
                // RegistryEntryConfiguration.cs:41). EF hides this with a
                // conversion (`HasConversion<int?>()`), but this `IDataReader`
                // feeds `SqlBulkCopy` directly, bypassing the EF pipeline - without an explicit
                // narrowing SqlBulkCopy would receive a `boxed long` against the
                // `int` destination column (`InvalidOperationException` on
                // millions of rows/year, the hottest path of the system).
                8 => (object?)(int?)value.ValueRegistryEntryId ?? DBNull.Value,
                9 => (object?)value.ValueUnitId ?? DBNull.Value,
                10 => value.IsCalculated,
                11 => value.IsEmpty,
                _ => throw new ArgumentOutOfRangeException(nameof(i), i, "No such column."),
            };
        }

        public string GetName(int i) => Columns[i];

        public int GetOrdinal(string name)
        {
            var ordinal = Array.IndexOf(Columns, name);
            return ordinal >= 0
                ? ordinal
                : throw new ArgumentOutOfRangeException(nameof(name), name, "No such column.");
        }

        public bool IsDBNull(int i) => GetValue(i) is DBNull;

        public void Close() { }

        public void Dispose() { }

        public int Depth => 0;

        public bool IsClosed => _index >= records.Count;

        public int RecordsAffected => -1;

        public object this[int i] => GetValue(i);

        public object this[string name] => GetValue(GetOrdinal(name));

        public bool NextResult() => false;

        public DataTable? GetSchemaTable() => null;

        public bool GetBoolean(int i) => (bool)GetValue(i);

        public byte GetByte(int i) => (byte)GetValue(i);

        public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferoffset, int length)
            => throw new NotSupportedException();

        public char GetChar(int i) => (char)GetValue(i);

        public long GetChars(int i, long fieldoffset, char[]? buffer, int bufferoffset, int length)
            => throw new NotSupportedException();

        public IDataReader GetData(int i) => throw new NotSupportedException();

        public string GetDataTypeName(int i) => throw new NotSupportedException();

        public DateTime GetDateTime(int i) => (DateTime)GetValue(i);

        public decimal GetDecimal(int i) => (decimal)GetValue(i);

        public double GetDouble(int i) => throw new NotSupportedException("float is forbidden (D-30).");

        public Type GetFieldType(int i) => throw new NotSupportedException();

        public float GetFloat(int i) => throw new NotSupportedException("float is forbidden (D-30).");

        public Guid GetGuid(int i) => (Guid)GetValue(i);

        public short GetInt16(int i) => (short)GetValue(i);

        public int GetInt32(int i) => (int)GetValue(i);

        public long GetInt64(int i) => (long)GetValue(i);

        public string GetString(int i) => (string)GetValue(i);

        public int GetValues(object[] values)
        {
            ArgumentNullException.ThrowIfNull(values);
            var count = Math.Min(values.Length, FieldCount);
            for (var i = 0; i < count; i++)
            {
                values[i] = GetValue(i);
            }

            return count;
        }
    }
}
