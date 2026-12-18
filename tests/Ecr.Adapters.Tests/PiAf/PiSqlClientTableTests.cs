using System.Data;
using Ecr.Adapters.PiAf;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-2): таблиця з вʼюхи PI SQL Client — іменовані параметри → позиційні <c>?</c> ODBC, лише один
/// <c>SELECT</c>, текст запиту рядків і ID подій з іменами в дужках.
/// </summary>
public sealed class PiSqlClientTableTests
{
    /// <summary>
    /// ✎ integ-pi-sync-own-query: відбиток перевизначення запиту з налаштувань сервера — без з'єднання з PI. Немає ключа —
    /// <c>null</c>; є — відбиток тексту; інший текст — інший відбиток (синк потоку перечитує діапазон); сам текст у відбиток
    /// не потрапляє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-SYNC-OWN-QUERY-3")]
    public async Task Відбиток_перевизначення_запиту_немає_є_і_змінений_текст()
    {
        const string key = "Sql:CalcSubject:S_A";
        var store = Substitute.For<ICollectionStore>();
        store.FindDataSourceAsync(1, Arg.Any<CancellationToken>()).Returns(PiSqlClientSourceKeyTests.Rtqp("PIAF"));
        var settings = Substitute.For<ISecretProvider>();
        await using var adapter = new PiSqlClientDataSource(store, Substitute.For<ISecretProvider>(), settings);

        Assert.Null(await adapter.QueryOverrideStampAsync(1, key, CancellationToken.None));
        Assert.False(await adapter.HasQueryOverrideAsync(1, key, CancellationToken.None));

        settings.Find(key).Returns("SELECT ID FROM V WHERE T >= @PeriodStart AND T < @PeriodEnd");
        var first = await adapter.QueryOverrideStampAsync(1, key, CancellationToken.None);
        Assert.NotNull(first);
        Assert.Equal(first, await adapter.QueryOverrideStampAsync(1, key, CancellationToken.None));
        Assert.DoesNotContain("SELECT", first, StringComparison.OrdinalIgnoreCase);
        Assert.True(await adapter.HasQueryOverrideAsync(1, key, CancellationToken.None));

        settings.Find(key).Returns("SELECT ID FROM V WHERE T >= @PeriodStart AND T < @PeriodEnd AND X = 1");
        var second = await adapter.QueryOverrideStampAsync(1, key, CancellationToken.None);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);

        // Джерела немає — перевизначення не визначити.
        Assert.Null(await adapter.QueryOverrideStampAsync(2, key, CancellationToken.None));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Іменовані_параметри_стають_позиційними_в_порядку_появи()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var end = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var (text, values) = PiSqlClientDataSource.Positional(
            "SELECT * FROM [v@x] WHERE T >= @PeriodStart AND N = '@PeriodEnd' -- @Modified\n AND T < @periodend AND S >= @PeriodStart",
            new Dictionary<string, object?> { ["PeriodStart"] = start, ["PeriodEnd"] = end, ["Unused"] = 1 });

        Assert.Equal("SELECT * FROM [v@x] WHERE T >= ? AND N = '@PeriodEnd' -- @Modified\n AND T < ? AND S >= ?", text);
        Assert.Equal([start, end, start], values);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Параметр_якого_не_передано_відмова()
    {
        var error = Assert.Throws<BusinessRuleException>(
            () => PiSqlClientDataSource.Positional("SELECT 1 WHERE A = @Missing", new Dictionary<string, object?>()));

        Assert.Equal(PiSqlClientDataSource.ParameterMissingKey, error.Details!["messageKey"]);
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("SELECT * FROM [Master].[Category].[V]")]
    [InlineData("  -- коментар\n select 1;")]
    [InlineData("/* x; y */ SELECT 'a;b' AS c")]
    [InlineData("SELECT 'DELETE INTO EXEC' AS [Into], [Update] FROM [Master].[Category].[Exec_V] -- drop table x")]
    [InlineData("SELECT UpdatedAt, Executed, Intoxication, Mergeable FROM [Master].[Category].[V] /* insert */")]
    public void Один_SELECT_дозволено(string text)
        => Assert.Equal(text, PiSqlClientDataSource.RequireSelectOnly(text));

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [InlineData("EXEC sp_who")]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM x")]
    [InlineData("SELECT 1 DELETE FROM [Master].[Category].[V]")]
    [InlineData("SELECT * INTO dbo.Copy FROM [Master].[Category].[V]")]
    [InlineData("SELECT 1 EXEC sp_who")]
    [InlineData("SELECT 1 execute('x')")]
    [InlineData("SELECT 1\nUPDATE t SET a = 1")]
    [InlineData("SELECT 1 MERGE t USING s ON 1 = 1 WHEN MATCHED THEN DELETE")]
    [InlineData("SELECT 1 GRANT SELECT ON t TO u")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI', 's', 'SELECT 1')")]
    [InlineData("SELECT 1 /* a /* b */ DELETE FROM t */")]
    [InlineData("SELECT 1 /* /* */ */")]
    [InlineData("")]
    public void Інше_відмова_до_зʼєднання(string text)
    {
        var error = Assert.Throws<BusinessRuleException>(() => PiSqlClientDataSource.RequireSelectOnly(text));

        Assert.Equal(PiSqlClientDataSource.SelectOnlyKey, error.Details!["messageKey"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Текст_рядків_вʼюхи_імена_в_дужках_водяний_знак_включно()
    {
        Assert.Equal(
            "SELECT * FROM [Master].[Category].[Flare]]View] WHERE [Start] >= @PeriodStart AND [Start] < @PeriodEnd ORDER BY [Start]",
            PiSqlClientDataSource.ViewRowsQuery("Flare]View", "Start", null));
        Assert.EndsWith(
            "AND [Modified] >= @Modified ORDER BY [StartTime]",
            PiSqlClientDataSource.ViewRowsQuery("V", "StartTime", "Modified"), StringComparison.Ordinal);
    }

    /// <summary>
    /// ✎ PERF-3 (аудит calc-perf): ID-звірка типової вʼюхи — лише колонка ID, той самий FROM і фільтр меж, що рядки без
    /// водяного знаку (інакше подія поза проєкцією вважалась би видаленою), без ORDER BY; іменами в дужках.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Текст_ID_звірки_лише_колонка_ID_з_тими_самими_межами()
    {
        Assert.Equal(
            "SELECT [E]]Id] FROM [Master].[Category].[Flare]]View] WHERE [Start] >= @PeriodStart AND [Start] < @PeriodEnd",
            PiSqlClientDataSource.ViewIdsQuery("Flare]View", "Start", "E]Id"));
        var rows = PiSqlClientDataSource.ViewRowsQuery("V", "StartTime", null);
        var ids = PiSqlClientDataSource.ViewIdsQuery("V", "StartTime", "EFID");
        Assert.Equal(rows[rows.IndexOf(" FROM ", StringComparison.Ordinal)..rows.IndexOf(" ORDER BY ", StringComparison.Ordinal)],
            ids[ids.IndexOf(" FROM ", StringComparison.Ordinal)..]);
        Assert.Equal(ids, PiSqlClientDataSource.RequireSelectOnly(ids));
    }

    /// <summary>
    /// ✎ PERF-8 (аудит calc-perf): <c>System.Data.Odbc</c> не має справжніх асинхронних методів — <c>ExecuteReaderAsync</c> і
    /// <c>ReadAsync</c> успадковано від базових <c>DbCommand</c>/<c>DbDataReader</c>, які виконують синхронний виклик і
    /// повертають готову задачу. Кожне читання PI блокує потік пулу на весь запит — тому синк потоку не множиться понад
    /// місця свого лейна (default Api). Тест фіксує факт: якщо драйвер колись отримає справжній async, він почервоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Odbc_не_перевизначає_асинхронних_методів()
    {
        const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                                                   | System.Reflection.BindingFlags.NonPublic;
        Assert.Equal(
            typeof(System.Data.Common.DbCommand),
            typeof(System.Data.Odbc.OdbcCommand).GetMethod("ExecuteDbDataReaderAsync", Any)!.DeclaringType);
        Assert.Equal(
            typeof(System.Data.Common.DbDataReader),
            typeof(System.Data.Odbc.OdbcDataReader).GetMethod("ReadAsync", Any, [typeof(CancellationToken)])!.DeclaringType);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Рядки_до_стелі_з_ознакою_обрізання()
    {
        using var data = new DataTable();
        data.Columns.Add("Id", typeof(string));
        data.Columns.Add("V", typeof(decimal));
        data.Rows.Add("a", 1m);
        data.Rows.Add("b", DBNull.Value);
        data.Rows.Add("c", 3m);

        using var reader = data.CreateDataReader();
        var table = await PiSqlClientDataSource.ReadTableRowsAsync(reader, 2, default);

        Assert.Equal(["Id", "V"], table.Columns);
        Assert.Equal(2, table.Rows.Count);
        Assert.Null(table.Rows[1][1]);
        Assert.True(table.Truncated);
    }

    /// <summary>
    /// ✎ integ-pi-sync-live-load (огляд #1149 LOW, hardening AC-4): тайм-аут команди чи з'єднання (HYT00/HYT01) — для читання
    /// таблиці не транзитивна відмова, а «шматок не прочитано вчасно» (SourceReadTimeoutException, без повторів); обрив зв'язку — ні.
    /// </summary>
    /// <remarks>Мутація: лише HYT00 — HYT01 червоне; будь-який SQLSTATE — 08S01 червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Тайм_аут_команди_розпізнається()
    {
        Assert.True(PiSqlClientDataSource.IsQueryTimeout(["HYT00"]));
        Assert.True(PiSqlClientDataSource.IsQueryTimeout(["01000", "hyt01"]));
        Assert.False(PiSqlClientDataSource.IsQueryTimeout(["08S01"]));
        Assert.False(PiSqlClientDataSource.IsQueryTimeout(["HY008"]));
        Assert.False(PiSqlClientDataSource.IsQueryTimeout([]));
    }

    /// <summary>
    /// ✎ integ-pi-sync-timeout (live b65/b67, 12–13.12: FLERT_INT_FG_PI, FLERT_CONT_SG_PI): PI SQL Client віддає тайм-аут команди
    /// не як HYT00, а як <c>ERROR [42000] Command timeout has expired.</c> (і <c>The operation has timed out.</c>). Це той самий
    /// тайм-аут читання: без повторів адаптера, далі — поділ місяця синком; синтаксична чи інша 42000 — ні.
    /// </summary>
    /// <remarks>Мутація: класифікація лише за SQLSTATE — 42000 з текстом тайм-ауту червоне; будь-яка 42000 — «Syntax error» червоне.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Тайм_аут_PI_SQL_Client_зі_станом_42000_розпізнається()
    {
        Assert.True(PiSqlClientDataSource.IsQueryTimeoutOf([("42000", "[PI SQL Client] Command timeout has expired.")]));
        Assert.True(PiSqlClientDataSource.IsQueryTimeoutOf([("01000", "warning"), ("42000", "The operation has timed out.")]));
        Assert.True(PiSqlClientDataSource.IsQueryTimeoutOf([("HYT00", "Query timeout expired")]));
        Assert.False(PiSqlClientDataSource.IsQueryTimeoutOf([("42000", "Syntax error: unexpected token 'FROM'.")]));
        Assert.False(PiSqlClientDataSource.IsQueryTimeoutOf([("08S01", "Communication link failure")]));
        Assert.False(PiSqlClientDataSource.IsQueryTimeoutOf(Array.Empty<(string, string)>()));
    }

    /// <summary>
    /// ✎ integ-pi-read-architecture: проба змін і одне читання вʼюхи для гілок — імена в дужках, лише межі діапазону з параметрів
    /// синку (жодних інших умов, щоб AF не будував план з фільтром атрибутів).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Requirement", "PI-READ-ARCH-3")]
    public void Проба_і_читання_вʼюхи_лише_з_межами_діапазону()
    {
        Assert.Equal(
            "SELECT [ID], [Modified] FROM [Master].[Category].[V] WHERE [StartTime] >= @PeriodStart AND [StartTime] < @PeriodEnd",
            PiSqlClientDataSource.ViewProbeQuery("[Master].[Category].[V]", "StartTime", "ID", "Modified"));
        Assert.Equal(
            "SELECT [A], [Odd]]Name] FROM [Master].[Category].[V] WHERE [Time] >= @PeriodStart AND [Time] < @PeriodEnd",
            PiSqlClientDataSource.ViewTableQuery("[Master].[Category].[V]", "Time", ["A", "Odd]Name"]));
        Assert.Throws<ArgumentException>(() => PiSqlClientDataSource.ViewTableQuery("[V]", "Time", []));
    }
}
