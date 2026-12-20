using System.Collections;
using System.Data;
using System.Data.Common;
using System.Data.Odbc;

namespace Ecr.Adapters.PiAf;

/// <summary>Time scale in which the PI SQL Client driver returns and accepts a zone-less <see cref="DateTime"/>.</summary>
public enum PiSqlClientTimestampZone
{
    /// <summary>
    /// The client machine's local time (default): this is how the PI SQL Client driver behaves - measured 11.12 on a live AF
    /// (daily events 00:00-00:00 of the object's time arrived as 21:00 in November and 22:00 before 25.10 on the FLE client, with a DST transition).
    /// </summary>
    ClientLocal,

    /// <summary>UTC - for a driver or client already running in UTC (switching without a rebuild).</summary>
    Utc,
}

/// <summary>
/// ✎ pi-sql-local-time: the ODBC boundary of the PI SQL Client adapter is the ONLY place of time conversion. Everything read from the driver
/// (a zone-less <see cref="DateTime"/>) is client local time → UTC (<see cref="DateTimeKind.Utc"/>); everything passed
/// as a parameter is UTC → client local time (<see cref="DateTimeKind.Unspecified"/>). Beyond the adapter, time is UTC only.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Previously the adapter treated a zone-less <see cref="DateTime"/> as UTC, and every timestamp and window bound was shifted by the client zone
/// (on the FLE client - 2-3 h, on a UTC+5 server - 5 h): events fell on the wrong day and month.
/// </para>
/// <para>
/// ⚠ Conversion via <see cref="TimeZoneInfo"/>, not a fixed offset: the client zone has DST. The ambiguous hour of the autumn
/// transition (it occurs twice in local time) - taken as standard time: the driver does not let us distinguish it. The nonexistent hour
/// of the spring transition - by the zone base offset (the driver does not return it, but a rejection here would break the whole read).
/// </para>
/// </remarks>
public sealed class PiSqlClientClock
{
    /// <summary>Clock by settings: <see cref="PiSqlClientTimestampZone.Utc"/> - UTC; otherwise the client zone.</summary>
    /// <param name="options">Settings; <c>null</c> - defaults (client local time).</param>
    public PiSqlClientClock(PiSqlClientOptions? options)
        => Zone = options?.TimestampZone == PiSqlClientTimestampZone.Utc
            ? TimeZoneInfo.Utc
            : options?.ClientZone ?? TimeZoneInfo.Local;

    /// <summary>The zone in which the driver returns and accepts time.</summary>
    public TimeZoneInfo Zone { get; }

    /// <summary>Value from the driver → UTC: <see cref="DateTime"/> - from the client zone; the rest - as is.</summary>
    /// <param name="raw">Column value.</param>
    public object? FromClient(object? raw) => raw is DateTime t ? FromClient(t) : raw;

    /// <summary>Driver time (client local time) → UTC.</summary>
    /// <param name="value">Driver time.</param>
    public DateTime FromClient(DateTime value)
    {
        if (value.Kind == DateTimeKind.Utc)
        {
            return value;
        }

        var local = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
        return Zone.IsInvalidTime(local)
            ? DateTime.SpecifyKind(local - Zone.BaseUtcOffset, DateTimeKind.Utc)
            : TimeZoneInfo.ConvertTimeToUtc(local, Zone);
    }

    /// <summary>
    /// Query bound (UTC; <see cref="DateTimeKind.Local"/> - converted, zone-less - treated as UTC) → client local time
    /// without zone, as the driver understands it.
    /// </summary>
    /// <param name="utc">Bound in UTC.</param>
    public DateTime ToClient(DateTime utc)
    {
        var value = utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(value, Zone), DateTimeKind.Unspecified);
    }

    /// <summary>ODBC time parameter: value - <see cref="ToClient"/>.</summary>
    /// <param name="name">Parameter name.</param>
    /// <param name="utc">Bound in UTC.</param>
    public OdbcParameter Parameter(string name, DateTime utc)
        => new(name, OdbcType.DateTime) { Value = ToClient(utc) };

    /// <summary>ODBC date parameter: midnight of the date in the client zone - the date does not shift (review #1126 LOW).</summary>
    /// <param name="name">Parameter name.</param>
    /// <param name="date">Date.</param>
    public static OdbcParameter DateParameter(string name, DateOnly date)
        => new(name, OdbcType.DateTime) { Value = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified) };

    /// <summary>Result of a driver that returns every <see cref="DateTime"/> already in UTC.</summary>
    /// <param name="reader">ODBC command result.</param>
    public DbDataReader Reader(DbDataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return new UtcReader(reader, this);
    }

    /// <summary>Result wrapper: every value read goes through <see cref="FromClient(object?)"/>.</summary>
    private sealed class UtcReader(DbDataReader inner, PiSqlClientClock clock) : DbDataReader
    {
        public override object this[int ordinal] => GetValue(ordinal);

        public override object this[string name] => GetValue(GetOrdinal(name));

        public override int Depth => inner.Depth;

        public override int FieldCount => inner.FieldCount;

        public override bool HasRows => inner.HasRows;

        public override bool IsClosed => inner.IsClosed;

        public override int RecordsAffected => inner.RecordsAffected;

        public override int VisibleFieldCount => inner.VisibleFieldCount;

        public override object GetValue(int ordinal) => clock.FromClient(inner.GetValue(ordinal))!;

        public override int GetValues(object[] values)
        {
            var count = inner.GetValues(values);
            for (var i = 0; i < count; i++)
            {
                values[i] = clock.FromClient(values[i])!;
            }

            return count;
        }

        public override DateTime GetDateTime(int ordinal) => clock.FromClient(inner.GetDateTime(ordinal));

        public override T GetFieldValue<T>(int ordinal)
            => typeof(T) == typeof(DateTime) || typeof(T) == typeof(DateTime?) || typeof(T) == typeof(object)
                ? (T)GetValue(ordinal)
                : inner.GetFieldValue<T>(ordinal);

        public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken)
            => Task.FromResult(GetFieldValue<T>(ordinal));

        public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);

        public override byte GetByte(int ordinal) => inner.GetByte(ordinal);

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
            => inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);

        public override char GetChar(int ordinal) => inner.GetChar(ordinal);

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
            => inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);

        public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);

        public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);

        public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);

        public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);

        public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);

        public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);

        public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);

        public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);

        public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);

        public override string GetName(int ordinal) => inner.GetName(ordinal);

        public override int GetOrdinal(string name) => inner.GetOrdinal(name);

        public override string GetString(int ordinal) => inner.GetString(ordinal);

        public override DataTable? GetSchemaTable() => inner.GetSchemaTable();

        public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);

        public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken)
            => inner.IsDBNullAsync(ordinal, cancellationToken);

        public override bool NextResult() => inner.NextResult();

        public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => inner.NextResultAsync(cancellationToken);

        public override bool Read() => inner.Read();

        public override Task<bool> ReadAsync(CancellationToken cancellationToken) => inner.ReadAsync(cancellationToken);

        public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);

        public override void Close() => inner.Close();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
