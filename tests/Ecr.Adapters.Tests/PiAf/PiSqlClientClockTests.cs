using System.Data;
using System.Data.Odbc;
using Ecr.Adapters.PiAf;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// ✎ pi-sql-local-time: драйвер PI SQL Client віддає й приймає <see cref="DateTime"/> у місцевому часі КЛІЄНТА (виміряно
/// 11.12 на живому AF: добові події 00:00–00:00 часу об'єкта, UTC+5, приходили 21:00 у листопаді й 22:00 до 25.10 на
/// клієнті FLE). Межа ODBC адаптера переводить час у UTC і назад — з DST.
/// </summary>
/// <remarks>Мутація: <see cref="PiSqlClientClock.FromClient(DateTime)"/> / <see cref="PiSqlClientClock.ToClient"/> без переведення — червоні.</remarks>
public sealed class PiSqlClientClockTests
{
    /// <summary>Пояс клієнта як FLE: +2, літній час +3 з останньої неділі березня 03:00 до останньої неділі жовтня 04:00.</summary>
    private static readonly TimeZoneInfo Kyiv = TimeZoneInfo.CreateCustomTimeZone(
        "Test FLE", TimeSpan.FromHours(2), "Test FLE", "Test FLE", "Test FLE Summer",
        [
            TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 3, 5, DayOfWeek.Sunday),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 4, 0, 0), 10, 5, DayOfWeek.Sunday)),
        ]);

    /// <summary>Пояс об'єкта: UTC+5 без DST.</summary>
    private static readonly TimeZoneInfo Site = TimeZoneInfo.CreateCustomTimeZone("Test +5", TimeSpan.FromHours(5), "Test +5", "Test +5");

    /// <summary>Запасний режим ClientLocal (сесія без <c>Time Zone</c>): переведення поясом клієнта.</summary>
    private static PiSqlClientClock Clock(TimeZoneInfo zone)
        => new(new PiSqlClientOptions(null, null, PiSqlClientTimestampZone.ClientLocal) { ClientZone = zone });

    private static DateTime Utc(int month, int day, int hour) => new(2026, month, day, hour, 0, 0, DateTimeKind.Utc);

    private static DateTime Raw(int month, int day, int hour) => new(2026, month, day, hour, 0, 0, DateTimeKind.Unspecified);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Листопад_21_00_клієнта_це_19_00Z_і_північ_на_обʼєкті()
    {
        var utc = Clock(Kyiv).FromClient(Raw(11, 9, 21));

        Assert.Equal((Utc(11, 9, 19), DateTimeKind.Utc), (utc, utc.Kind));
        Assert.Equal(new DateTime(2026, 11, 10, 0, 0, 0), TimeZoneInfo.ConvertTimeFromUtc(utc, Site));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData(10, 24, 22)] // до переходу: клієнт +3, доба 25.10 об'єкта приходить 22:00 24.10
    [InlineData(10, 25, 21)] // після переходу 25.10 04:00: клієнт +2, доба 26.10 — 21:00 25.10
    public void Межа_DST_25_жовтня_дає_ту_саму_північ_обʼєкта(int month, int day, int hour)
    {
        var utc = Clock(Kyiv).FromClient(Raw(month, day, hour));

        Assert.Equal(Utc(month, day, 19), utc);
        Assert.Equal(new DateTime(2026, month, day + 1), TimeZoneInfo.ConvertTimeFromUtc(utc, Site));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Параметр_часу_йде_місцевим_часом_клієнта_без_поясу()
    {
        var clock = Clock(Kyiv);

        var november = clock.Parameter("from", Utc(11, 9, 19));
        var october = clock.Parameter("to", Utc(10, 24, 19));

        Assert.Equal((OdbcType.DateTime, (object)Raw(11, 9, 21)), (november.OdbcType, november.Value));
        Assert.Equal(DateTimeKind.Unspecified, ((DateTime)november.Value!).Kind);
        Assert.Equal(Raw(10, 24, 22), october.Value);

        // Межа без поясу — UTC (як і до виправлення), місцевий час процесу — переводиться.
        Assert.Equal(Raw(11, 9, 21), clock.ToClient(DateTime.SpecifyKind(Utc(11, 9, 19), DateTimeKind.Unspecified)));
        Assert.Equal(Raw(11, 9, 21), clock.ToClient(Utc(11, 9, 19).ToLocalTime()));
    }

    /// <summary>Огляд #1126 LOW: дата параметром — північ дати в поясі клієнта, без зсуву на пояс.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Дата_параметром_лишається_північчю_дати_клієнта()
    {
        var date = PiSqlClientClock.DateParameter("d", new DateOnly(2026, 11, 9));

        Assert.Equal((OdbcType.DateTime, (object)Raw(11, 9, 0)), (date.OdbcType, date.Value));
        Assert.Equal(DateTimeKind.Unspecified, ((DateTime)date.Value!).Kind);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Параметр_і_читання_взаємно_обернені_через_межу_DST()
    {
        var clock = Clock(Kyiv);
        for (var at = Utc(10, 24, 0); at < Utc(10, 26, 0); at = at.AddMinutes(30))
        {
            // 25.10 00:00Z–01:00Z — місцеві 03:00–04:00 літнього часу; та сама місцева година повторюється вже за
            // стандартним (01:00Z–02:00Z), і драйвер її не розрізняє — читання бере стандартний час.
            var ambiguous = at >= Utc(10, 25, 0) && at < Utc(10, 25, 1);
            Assert.Equal(ambiguous ? at.AddHours(1) : at, clock.FromClient(clock.ToClient(at)));
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Результат_ODBC_віддає_кожен_час_у_UTC_а_решту_як_є()
    {
        using var data = new DataTable();
        data.Columns.Add("Ts", typeof(DateTime));
        data.Columns.Add("Any", typeof(object));
        data.Columns.Add("Val", typeof(double));
        data.Columns.Add("Name", typeof(string));
        var zoned = new DateTimeOffset(2026, 11, 9, 21, 0, 0, TimeSpan.FromHours(5));
        data.Rows.Add(Raw(11, 9, 21), zoned, 1.5, "a");
        data.Rows.Add(DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);

        using var reader = Clock(Kyiv).Reader(data.CreateDataReader());
        Assert.True(await reader.ReadAsync());
        var values = new object[4];
        reader.GetValues(values);

        Assert.Equal([Utc(11, 9, 19), zoned, 1.5, "a"], values);
        Assert.Equal(Utc(11, 9, 19), reader.GetValue(0));
        Assert.Equal(Utc(11, 9, 19), reader[0]);
        Assert.Equal(Utc(11, 9, 19), reader["Ts"]);
        Assert.Equal(Utc(11, 9, 19), reader.GetDateTime(0));
        Assert.Equal(Utc(11, 9, 19), reader.GetFieldValue<DateTime>(0));
        Assert.Equal(DateTimeKind.Utc, reader.GetDateTime(0).Kind);

        Assert.True(await reader.ReadAsync());
        reader.GetValues(values);
        Assert.All(values, v => Assert.Equal(DBNull.Value, v));
        Assert.False(await reader.ReadAsync());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Подія_з_драйвера_лягає_в_UTC_початок_і_кінець()
    {
        using var data = new DataTable();
        data.Columns.Add("EventId", typeof(string));
        data.Columns.Add("Template", typeof(string));
        data.Columns.Add("StartTime", typeof(object));
        data.Columns.Add("EndTime", typeof(object));
        data.Rows.Add("E1", "T", Raw(10, 24, 22), Raw(10, 25, 21));

        using var reader = Clock(Kyiv).Reader(data.CreateDataReader());
        var result = await PiSqlClientDataSource.ReadEventRowsAsync(reader, "AF", "T", 10, [], CancellationToken.None);

        var e = Assert.Single(result.Events);
        Assert.Equal((Utc(10, 24, 19), (DateTime?)Utc(10, 25, 19)), (e.StartUtc, e.EndUtc));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Таблиця_потоку_з_драйвера_віддає_час_у_UTC()
    {
        using var data = new DataTable();
        data.Columns.Add("EventId", typeof(string));
        data.Columns.Add("StartTime", typeof(DateTime));
        data.Rows.Add("E1", Raw(11, 9, 21));

        using var reader = Clock(Kyiv).Reader(data.CreateDataReader());
        var table = await PiSqlClientDataSource.ReadTableRowsAsync(reader, 10, default);

        var start = Assert.IsType<DateTime>(table.Rows[0][1]);
        Assert.Equal((Utc(11, 9, 19), DateTimeKind.Utc), (start, start.Kind));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Режим_Utc_типовий_ставить_ключ_а_ClientLocal_бере_пояс_машини_без_ключа()
    {
        var utc = new PiSqlClientClock(new PiSqlClientOptions(null, null, PiSqlClientTimestampZone.Utc) { ClientZone = Kyiv });

        Assert.Same(TimeZoneInfo.Utc, utc.Zone);
        Assert.Equal("UTC", utc.DriverTimeZone);
        Assert.Same(Kyiv, utc.LegacyZone);
        Assert.Equal(Utc(11, 9, 21), utc.FromClient(Raw(11, 9, 21)));
        Assert.Equal(Raw(11, 9, 19), utc.ToClient(Utc(11, 9, 19)));
        Assert.Same(TimeZoneInfo.Utc, new PiSqlClientClock(null).Zone);
        Assert.Same(TimeZoneInfo.Local, new PiSqlClientClock(null).LegacyZone);
        Assert.Equal(PiSqlClientTimestampZone.Utc, new PiSqlClientOptions(null).TimestampZone);

        var local = new PiSqlClientClock(new PiSqlClientOptions(null, null, PiSqlClientTimestampZone.ClientLocal));
        Assert.Same(TimeZoneInfo.Local, local.Zone);
        Assert.Null(local.DriverTimeZone);
    }

    /// <summary>
    /// ✎ fx-pisql-timezone-utc AC-2: типово сесія драйвера в UTC (<c>Time Zone=UTC</c> у рядку з'єднання), тож параметр
    /// <c>?</c> іде UTC, а час результату — UTC без переведення поясом машини, хоч би який пояс у клієнта (тут FLE з DST).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Типово_параметр_і_результат_UTC_без_зсуву_поясом_машини()
    {
        var clock = new PiSqlClientClock(new PiSqlClientOptions(null) { ClientZone = Kyiv });

        Assert.Equal(Raw(11, 9, 19), clock.Parameter("from", Utc(11, 9, 19)).Value);
        Assert.Equal(Raw(7, 1, 19), clock.ToClient(Utc(7, 1, 19)));
        Assert.Equal((Utc(11, 9, 19), DateTimeKind.Utc), (clock.FromClient(Raw(11, 9, 19)), clock.FromClient(Raw(11, 9, 19)).Kind));
        Assert.Equal(Utc(10, 25, 1), clock.FromClient(Raw(10, 25, 1))); // осіння неоднозначна година FLE — без вгадування
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Неіснуюча_година_весни_не_ламає_читання()
    {
        // 29.03.2026 03:00–04:00 на клієнті FLE не існує; драйвер її не віддає, але відмова зламала б усе читання.
        Assert.Equal(Utc(3, 29, 1).AddMinutes(30), Clock(Kyiv).FromClient(new DateTime(2026, 3, 29, 3, 30, 0)));
    }

    /// <summary>
    /// Межа одна: кожна команда ODBC адаптера виконується через <c>ExecuteAsync</c> (результат — через годинник), а параметр
    /// часу створює лише <see cref="PiSqlClientClock"/>. Новий шлях повз них повернув би зсув на пояс клієнта.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Кожне_виконання_й_параметр_часу_адаптера_йдуть_через_годинник()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var files = Directory.GetFiles(Path.Combine(directory!.FullName, "src", "Ecr.Adapters.PiAf"), "PiSqlClient*.cs")
            .ToDictionary(f => Path.GetFileName(f)!, File.ReadAllText);
        Assert.True(files.Count >= 6, $"файлів адаптера: {files.Count}");

        var execute = files.Sum(f => Count(f.Value, ".ExecuteReaderAsync("));
        var dateParameters = files.Where(f => f.Key != "PiSqlClientClock.cs").Sum(f => Count(f.Value, "OdbcType.DateTime"));

        Assert.Equal(1, execute); // лише в ExecuteAsync
        Assert.Contains("clock.Reader(await command.ExecuteReaderAsync(", files["PiSqlClientDataSource.cs"], StringComparison.Ordinal);
        Assert.Equal(0, dateParameters);
        Assert.Contains("DateOnly d => PiSqlClientClock.DateParameter(name, d)", files["PiSqlClientTable.cs"], StringComparison.Ordinal);
    }

    private static int Count(string text, string needle)
    {
        var count = 0;
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
