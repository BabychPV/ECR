// tests/Ecr.Infrastructure.Tests/Persistence/DatabaseGrowthTrackerTests.cs
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Діагностика росту спільної тестової бази (D-375): назвати тест, після якого виріс файл, і показати вміст бази.
/// </summary>
/// <remarks>
/// ⚠ Предмет — приладдя, а не продукт. Один тест, що виростив файл понад два кроки, і тест, з яким файл перетнув стелю, червоніють самі. Але без нього клас, що росте після
/// <c>TestDatabaseSizeTests</c>, лишається невідомим (стеля наприкінці колекції піднята до 192 МБ).
/// Мутації: <c>Observe</c> не оновлює <c>_last</c> → другий приріст дублює перший; не відрізає початкову точку →
/// перший тест «виростив» усе, що розгорнула схема; <c>BuildReportAsync</c> не бере <c>TOP (10)</c> → червоний
/// перелік таблиць.
/// </remarks>
[Collection("SqlServer")]
public sealed class DatabaseGrowthTrackerTests(SqlServerFixture sql)
{
    private static Dictionary<string, int> Sizes(int dataMb, int logMb)
        => new Dictionary<string, int> { ["data"] = dataMb, ["data_log"] = logMb };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Початкова_точка_не_є_ростом_а_приріст_називає_тест_файл_і_розміри()
    {
        var tracker = new DatabaseGrowthTracker("Server=unused");

        Assert.False(tracker.Observe("<розгортання схеми>", Sizes(72, 72)));
        Assert.Empty(tracker.Events);

        Assert.False(tracker.Observe("ATests.Перший", Sizes(72, 72)));

        Assert.True(tracker.Observe("BTests.Другий", Sizes(72, 136)));
        var single = Assert.Single(tracker.Events);
        Assert.Equal(new DatabaseGrowthEvent("BTests.Другий", "data_log", 72, 136), single);

        // Той самий розмір далі — не ріст: подія не дублюється.
        Assert.False(tracker.Observe("CTests.Третій", Sizes(72, 136)));
        Assert.Single(tracker.Events);

        // Ще один приріст іншого файла — окрема подія з правильним «з».
        Assert.True(tracker.Observe("DTests.Четвертий", Sizes(136, 136)));
        Assert.Equal(new DatabaseGrowthEvent("DTests.Четвертий", "data", 72, 136), tracker.Events[1]);
    }

    /// <summary>Two steps of a file may come from what was there before, a third is the data of the test: it is told, with the name of the file.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [InlineData(32, false)]
    [InlineData(48, true)]
    public void A_test_that_lets_a_shared_file_grow_by_more_than_two_steps_is_told_by_name(int growthMb, bool told)
    {
        var grown = new DatabaseGrowthEvent("FillTests.Large", "Ecr_hot", 64, 64 + growthMb);

        var fault = DatabaseGrowthTracker.Judge([grown], "BeforeTests.It", maxGrowthMb: 32, maxFileMb: 192, [grown]);

        Assert.Equal(told, fault is not null);
        if (told)
        {
            Assert.Contains("FillTests.Large let Ecr_hot", fault, StringComparison.Ordinal);
            Assert.Contains("BeforeTests.It", fault, StringComparison.Ordinal);
        }

        // In a database of its own the class may fill what it needs, up to the ceiling of a file.
        Assert.Null(DatabaseGrowthTracker.Judge([grown], "BeforeTests.It", maxGrowthMb: null, maxFileMb: 192, [grown]));
    }

    /// <summary>The ceiling is told once, by the test that passes it, together with all that led there.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Only_the_test_that_passes_the_ceiling_is_told_and_all_growth_is_listed()
    {
        var earlier = new DatabaseGrowthEvent("FirstTests.Fill", "Ecr_hot", 176, 192);
        var passing = new DatabaseGrowthEvent("SecondTests.Fill", "Ecr_hot", 192, 208);
        var later = new DatabaseGrowthEvent("ThirdTests.Fill", "Ecr_hot", 208, 224);

        Assert.Null(DatabaseGrowthTracker.Judge([earlier], string.Empty, 32, 192, [earlier]));
        Assert.Null(DatabaseGrowthTracker.Judge([later], string.Empty, 32, 192, [earlier, passing, later]));

        var fault = DatabaseGrowthTracker.Judge([passing], string.Empty, 32, 192, [earlier, passing]);
        Assert.NotNull(fault);
        Assert.Contains("passed 192 MB with SecondTests.Fill", fault, StringComparison.Ordinal);
        Assert.Contains("- FirstTests.Fill: Ecr_hot 176 -> 192 MB", fault, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Звіт_називає_тест_винуватець_файли_журнал_і_топ_таблиць()
    {
        var report = DatabaseGrowthTracker.FormatReport(
            "EcrTest_Infrastructure_ABCDEF",
            [("EcrTest_log", 136), ("EcrTest", 72)],
            [new DatabaseGrowthEvent("CollectionStoreFooTests.Заливка", "EcrTest_log", 72, 136)],
            [("coll.RawPoint", 41.5m, 100_001), ("aud.CellChange", 12.0m, 5000)],
            (136, 96, "ACTIVE_TRANSACTION"));

        Assert.Contains("EcrTest_Infrastructure_ABCDEF", report, StringComparison.Ordinal);
        Assert.Contains("EcrTest_log = 136 МБ", report, StringComparison.Ordinal);
        Assert.Contains("`CollectionStoreFooTests.Заливка`: EcrTest_log 72 → 136 МБ", report, StringComparison.Ordinal);
        Assert.Contains("log_reuse_wait = ACTIVE_TRANSACTION", report, StringComparison.Ordinal);
        Assert.Contains("- coll.RawPoint: 41.5 МБ, 100001 рядків", report, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Без_подій_звіт_каже_чому_їх_немає_а_не_мовчить()
    {
        var report = DatabaseGrowthTracker.FormatReport("Db", [("Db", 8)], [], [], null);

        Assert.Contains("TrackDatabaseGrowth", report, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Звіт_живої_бази_має_файли_і_не_більше_десяти_таблиць_а_без_перевищення_мовчить()
    {
        var tracker = new DatabaseGrowthTracker(sql.ConnectionString);

        Assert.Null(await tracker.BuildReportAsync(sql.DatabaseName, reportAboveMb: int.MaxValue));

        var report = await tracker.BuildReportAsync(sql.DatabaseName, reportAboveMb: int.MaxValue, always: true);

        Assert.NotNull(report);
        Assert.Contains(sql.DatabaseName, report, StringComparison.Ordinal);
        Assert.Contains("Файли: ", report, StringComparison.Ordinal);

        var tableLines = report!
            .Split('\n')
            .SkipWhile(line => !line.StartsWith("Топ-10 таблиць", StringComparison.Ordinal))
            .Skip(1)
            .Count(line => line.StartsWith("- ", StringComparison.Ordinal));
        Assert.InRange(tableLines, 1, 10);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Справжній_приріст_файла_бази_ловиться_заміром_sys_database_files()
    {
        var name = $"EcrTest_GrowthProbe_{Guid.NewGuid():N}";
        var master = new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" };
        var probe = new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = name, Pooling = false };

        await using var admin = new SqlConnection(master.ConnectionString);
        await admin.OpenAsync();
        try
        {
            // ⚠ Файли — малі (3 + 2 МБ) і в каталозі, де вже лежить спільна база фікстури (на Windows це H:\EcrData,
            // у контейнері — каталог даних SQL Server): типовий каталог інстансу тут може бути повільним диском.
            var sharedFile = await ScalarAsync(
                admin,
                $"SELECT physical_name FROM sys.master_files WHERE database_id = DB_ID(N'{sql.DatabaseName}') AND file_id = 1");
            var separator = sharedFile.LastIndexOfAny(['\\', '/']);
            var dir = sharedFile[..(separator + 1)];
            await ExecuteAsync(
                admin,
                $"""
                CREATE DATABASE [{name}]
                ON PRIMARY (NAME = N'{name}', FILENAME = N'{dir}{name}.mdf', SIZE = 3MB, FILEGROWTH = 1MB)
                LOG ON (NAME = N'{name}_log', FILENAME = N'{dir}{name}_log.ldf', SIZE = 2MB, FILEGROWTH = 1MB);
                """);

            var tracker = new DatabaseGrowthTracker(probe.ConnectionString);
            tracker.Sample("<розгортання схеми>");
            Assert.Empty(tracker.Events);

            await ExecuteAsync(admin, $"ALTER DATABASE [{name}] MODIFY FILE (NAME = N'{name}', SIZE = 20MB);");
            tracker.Sample("ProbeTests.Виросла_база");

            var grown = Assert.Single(tracker.Events);
            Assert.Equal("ProbeTests.Виросла_база", grown.Test);
            Assert.Equal(name, grown.File);
            Assert.Equal(20, grown.ToMb);
            Assert.True(grown.FromMb < 20, $"початковий розмір {grown.FromMb} МБ");

            // What tests that nobody measured let the file grow is not the growth of the first measured test after them; its own is.
            await ExecuteAsync(admin, $"ALTER DATABASE [{name}] MODIFY FILE (NAME = N'{name}', SIZE = 40MB);");
            tracker.StartWith("ProbeTests.First", percent: 100);
            Assert.Null(tracker.SampleAndJudge("ProbeTests.First", maxGrowthMb: 10, maxFileMb: 192));
            Assert.Equal((20, 40), (tracker.Events[^1].FromMb, tracker.Events[^1].ToMb));
            Assert.DoesNotContain(tracker.Events, e => e.Test == "ProbeTests.First");

            tracker.StartWith("ProbeTests.Second", percent: 100);
            await ExecuteAsync(admin, $"ALTER DATABASE [{name}] MODIFY FILE (NAME = N'{name}', SIZE = 60MB);");
            Assert.Contains("ProbeTests.Second let", tracker.SampleAndJudge("ProbeTests.Second", maxGrowthMb: 10, maxFileMb: 192), StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync(
                admin,
                $"""
                IF DB_ID(N'{name}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{name}];
                END
                """);
        }
    }

    /// <summary>
    /// D16: після тесту журнал спільної бази звільняється CHECKPOINT-ом, коли заповнений понад поріг.
    /// Мутація: прибрати <c>CHECKPOINT;</c> із <c>CheckpointIfLogAbove</c> → журнал після виклику не менший, червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Журнал_понад_поріг_звільняється_CHECKPOINT_ом_а_нижче_порогу_ні()
    {
        var name = $"EcrTest_LogProbe_{Guid.NewGuid():N}";
        var master = new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" };
        var probe = new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = name, Pooling = false };

        await using var admin = new SqlConnection(master.ConnectionString);
        await admin.OpenAsync();
        try
        {
            var sharedFile = await ScalarAsync(
                admin,
                $"SELECT physical_name FROM sys.master_files WHERE database_id = DB_ID(N'{sql.DatabaseName}') AND file_id = 1");
            var dir = sharedFile[..(sharedFile.LastIndexOfAny(['\\', '/']) + 1)];
            await ExecuteAsync(
                admin,
                $"""
                CREATE DATABASE [{name}]
                ON PRIMARY (NAME = N'{name}', FILENAME = N'{dir}{name}.mdf', SIZE = 8MB, FILEGROWTH = 8MB)
                LOG ON (NAME = N'{name}_log', FILENAME = N'{dir}{name}_log.ldf', SIZE = 8MB, FILEGROWTH = 8MB);
                """);

            await using (var fill = new SqlConnection(probe.ConnectionString))
            {
                await fill.OpenAsync();
                await ExecuteAsync(fill, "CREATE TABLE dbo.Filler (Id int IDENTITY PRIMARY KEY, Pad char(1000) NOT NULL);");
                await ExecuteAsync(fill, "CHECKPOINT;");
                await ExecuteAsync(
                    fill,
                    "INSERT dbo.Filler (Pad) SELECT TOP (2000) 'x' FROM sys.all_objects a CROSS JOIN sys.all_objects b;");
            }

            var tracker = new DatabaseGrowthTracker(probe.ConnectionString);
            var before = await LogUsedPercentAsync(probe.ConnectionString);
            Assert.True(before > 10, $"заливка мала заповнити журнал: {before:0.0} %");

            Assert.False(tracker.CheckpointIfLogAbove(100), "журнал не буває заповнений понад 100 %");
            Assert.True(tracker.CheckpointIfLogAbove(0));

            var after = await LogUsedPercentAsync(probe.ConnectionString);
            Assert.True(after < before / 2, $"після CHECKPOINT журнал {after:0.0} % — не звільнений (до {before:0.0} %)");
        }
        finally
        {
            await ExecuteAsync(
                admin,
                $"""
                IF DB_ID(N'{name}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{name}];
                END
                """);
        }
    }

    private static async Task<double> LogUsedPercentAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CAST(used_log_space_in_percent AS float) FROM sys.dm_db_log_space_usage;";

        return (double)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<string> ScalarAsync(SqlConnection connection, string sqlText)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sqlText;

        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sqlText)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sqlText;
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }
}
