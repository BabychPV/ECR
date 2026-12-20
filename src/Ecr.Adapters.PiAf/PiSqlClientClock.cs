using System.Collections;
using System.Data;
using System.Data.Common;
using System.Data.Odbc;

namespace Ecr.Adapters.PiAf;

/// <summary>Шкала часу, у якій драйвер PI SQL Client віддає й приймає <see cref="DateTime"/> без поясу.</summary>
public enum PiSqlClientTimestampZone
{
    /// <summary>
    /// Місцевий час машини-клієнта (запасний режим): так поводиться драйвер PI SQL Client без ключа <c>Time Zone</c> —
    /// виміряно 11.12 на живому AF (добові події 00:00–00:00 часу об'єкта приходили 21:00 у листопаді й 22:00 до 25.10 на
    /// клієнті FLE, з переходом DST). Ключ у рядок з'єднання не додається; переведення — через пояс клієнта.
    /// </summary>
    ClientLocal,

    /// <summary>
    /// ✎ fx-pisql-timezone-utc: UTC (типово) — адаптер ставить у рядок з'єднання <c>Time Zone=UTC</c>
    /// (<see cref="PiSqlClientClock.DriverTimeZone"/>), і драйвер віддає й приймає час (і текстом теж) в UTC — без
    /// вгадування осінньої години DST. Виміряно 20.12: EF у AF 20:02:30Z без ключа — 23:02:30, з ключем — 20:02:30.
    /// </summary>
    Utc,
}

/// <summary>
/// ✎ pi-sql-local-time: межа ODBC адаптера PI SQL Client — ЄДИНЕ місце переведення часу. Усе, що прочитано з драйвера
/// (<see cref="DateTime"/> без поясу), — місцевий час клієнта → UTC (<see cref="DateTimeKind.Utc"/>); усе, що йде
/// параметром, — UTC → місцевий час клієнта (<see cref="DateTimeKind.Unspecified"/>). Далі за адаптером час — лише UTC.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Раніше адаптер вважав <see cref="DateTime"/> без поясу UTC, і кожна мітка й межа вікна зсувалась на пояс клієнта
/// (на клієнті FLE — 2–3 год, на сервері UTC+5 — 5 год): події лягали в чужий день і місяць.
/// </para>
/// <para>
/// ⚠ Перехід через <see cref="TimeZoneInfo"/>, не сталим зсувом: пояс клієнта має DST. Неоднозначна година осіннього
/// переходу (вона двічі в місцевому часі) — за стандартним часом: розрізнити її драйвер не дає. Неіснуюча година
/// весняного переходу — базовим зсувом поясу (драйвер її не повертає, але відмова тут зламала б усе читання).
/// </para>
/// </remarks>
public sealed class PiSqlClientClock
{
    /// <summary>Годинник за налаштуваннями: <see cref="PiSqlClientTimestampZone.Utc"/> (типово) — UTC; інакше пояс клієнта.</summary>
    /// <param name="options">Налаштування; <c>null</c> — типові (сесія драйвера в UTC).</param>
    public PiSqlClientClock(PiSqlClientOptions? options)
    {
        var client = options?.ClientZone ?? TimeZoneInfo.Local;
        var utc = (options?.TimestampZone ?? PiSqlClientTimestampZone.Utc) == PiSqlClientTimestampZone.Utc;
        Zone = utc ? TimeZoneInfo.Utc : client;
        DriverTimeZone = utc ? DriverTimeZoneUtc : null;
        LegacyZone = client;
    }

    /// <summary>Значення ключа ODBC <c>Time Zone</c> для сесії в UTC.</summary>
    public const string DriverTimeZoneUtc = "UTC";

    /// <summary>Пояс, у якому драйвер віддає й приймає час.</summary>
    public TimeZoneInfo Zone { get; }

    /// <summary>
    /// ✎ fx-pisql-timezone-utc: значення ключа <c>Time Zone</c> рядка з'єднання (<c>UTC</c>); <c>null</c> — ключ не
    /// ставиться (<see cref="PiSqlClientTimestampZone.ClientLocal"/>).
    /// </summary>
    public string? DriverTimeZone { get; }

    /// <summary>
    /// Пояс машини-клієнта, у якому записані форми часу до переведення (до 12.12): лише для їх розпізнавання синком потоків
    /// (<c>LegacyHashes</c>), не для читання.
    /// </summary>
    public TimeZoneInfo LegacyZone { get; }

    /// <summary>Значення з драйвера → UTC: <see cref="DateTime"/> — з поясу клієнта; решта — як є.</summary>
    /// <param name="raw">Значення колонки.</param>
    public object? FromClient(object? raw) => raw is DateTime t ? FromClient(t) : raw;

    /// <summary>Час з драйвера (місцевий час клієнта) → UTC.</summary>
    /// <param name="value">Час з драйвера.</param>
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
    /// Межа запиту (UTC; <see cref="DateTimeKind.Local"/> — переводиться, без поясу — вважається UTC) → місцевий час
    /// клієнта без поясу, як його розуміє драйвер.
    /// </summary>
    /// <param name="utc">Межа в UTC.</param>
    public DateTime ToClient(DateTime utc)
    {
        var value = utc.Kind == DateTimeKind.Local ? utc.ToUniversalTime() : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(value, Zone), DateTimeKind.Unspecified);
    }

    /// <summary>Параметр часу ODBC: значення — <see cref="ToClient"/>.</summary>
    /// <param name="name">Ім'я параметра.</param>
    /// <param name="utc">Межа в UTC.</param>
    public OdbcParameter Parameter(string name, DateTime utc)
        => new(name, OdbcType.DateTime) { Value = ToClient(utc) };

    /// <summary>Параметр дати ODBC: північ дати в поясі клієнта — дата не зсувається (огляд #1126 LOW).</summary>
    /// <param name="name">Ім'я параметра.</param>
    /// <param name="date">Дата.</param>
    public static OdbcParameter DateParameter(string name, DateOnly date)
        => new(name, OdbcType.DateTime) { Value = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified) };

    /// <summary>Результат драйвера, що віддає кожен <see cref="DateTime"/> уже в UTC.</summary>
    /// <param name="reader">Результат команди ODBC.</param>
    public DbDataReader Reader(DbDataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return new UtcReader(reader, this);
    }

    /// <summary>Обгортка результату: кожне читання значення — через <see cref="FromClient(object?)"/>.</summary>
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
