using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Startup;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Startup;

/// <summary>
/// Перевірки при старті. Мета — **впасти зрозуміло**, а не працювати на
/// несумісному середовищі й з'ясувати це на першому записі (ФВ-7.9).
/// </summary>
[Collection("SqlServer")]
public sealed class SchemaValidatorTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Незастосована_міграція_у_режимі_Validate_зупиняє_старт()
    {
        // Прибираємо запис про міграцію — база стає «старішою» за збірку.
        await using var db = CreateContext();
        var applied = await db.Database.GetAppliedMigrationsAsync();
        var victim = applied.Last();

        await ExecuteAsync($"DELETE FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'{victim}'");
        try
        {
            var validator = new SchemaValidator(db, Capabilities(), Clock);

            var error = await Assert.ThrowsAsync<SchemaIncompatibleException>(
                () => validator.ValidateAsync("Validate", CancellationToken.None));

            // Повідомлення має називати, ЩО саме не застосовано: «схема не
            // збігається» без переліку не дає адміністратору нічого.
            Assert.Contains(victim, error.Message, StringComparison.Ordinal);
            Assert.Contains("Validate", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync(
                "INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion) " +
                $"VALUES (N'{victim}', N'10.0.11')");
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Міграція_у_БД_якої_немає_у_збірці_зупиняє_старт()
    {
        // ⚠ Це відкат версії застосунку на новішу базу. Фатально в БУДЬ-ЯКОМУ
        // режимі, зокрема Migrate: старший код міг змінити схему так, як
        // молодший не розуміє, і «спробувати попрацювати» означає псувати дані.
        const string Ghost = "29991231235959_FromTheFuture";
        await ExecuteAsync(
            "INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion) " +
            $"VALUES (N'{Ghost}', N'99.0.0')");
        try
        {
            await using var db = CreateContext();
            var validator = new SchemaValidator(db, Capabilities(), Clock);

            var error = await Assert.ThrowsAsync<SchemaIncompatibleException>(
                () => validator.ValidateAsync("Migrate", CancellationToken.None));

            Assert.Contains(Ghost, error.Message, StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'{Ghost}'");
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Відсутність_схеми_партиціонування_зупиняє_старт_із_інструкцією()
    {
        // Саме той сценарій, що буває в житті: розгортання зробили міграціями
        // і забули скрипти. Тому режим Migrate — валідатор спершу накотить
        // таблиці (вони лягають на PRIMARY), а потім упреться у відсутні
        // файлові групи і схеми партиціонування.
        await using var db = CreateContext(await CreateBareDatabaseAsync());
        var validator = new SchemaValidator(db, Capabilities(), Clock);

        var error = await Assert.ThrowsAsync<SchemaIncompatibleException>(
            () => validator.ValidateAsync("Migrate", CancellationToken.None));

        // ⚠ Повідомлення мусить називати СКРИПТ. Інакше адміністратор знає, що
        // зламано, і не знає, що виконати.
        Assert.Contains(".sql", error.Message, StringComparison.Ordinal);

        // Код зупинки старту — і у властивості, і першим у тексті журналу.
        Assert.Equal(Ecr.Domain.Errors.ErrorCodes.StartupSchemaIncompatible, error.ErrorCode);
        Assert.StartsWith("ECR-SYS-5031: ", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Вимкнений_RCSI_дає_критичний_стан_здоровя_але_не_зупиняє_старт()
    {
        await using var db = CreateContext();
        var validator = new SchemaValidator(db, Capabilities(rcsi: false), Clock);

        // Не виняток: вмикання RCSI — операція DBA і потребує вікна
        // обслуговування. Зупиняти старт через те, чого застосунок не має права
        // виправити, означало б зробити його незапускним без DBA.
        await validator.ValidateAsync("Validate", CancellationToken.None);

        // D-102: критична знахідка з посиланням на скрипт, а не рядовий warning.
        var finding = Assert.Single(validator.Critical);
        Assert.Contains("RCSI", finding, StringComparison.Ordinal);
        Assert.Contains("06-rcsi.sql", finding, StringComparison.Ordinal);
        Assert.DoesNotContain(validator.Warnings, w => w.Contains("RCSI", StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Standard_старший_за_2016_SP1_приймається()
    {
        await using var db = CreateContext();
        var validator = new SchemaValidator(db, Capabilities(mode: SqlEditionMode.Standard, major: 15), Clock);

        // ⚠ Твердження явне: тест без жодного `Assert` не каже, ЩО перевіряє,
        // і мовчки перестане щось означати, якщо метод почне повертати
        // результат замість кидати.
        var exception = await Record.ExceptionAsync(
            () => validator.ValidateAsync("Validate", CancellationToken.None));

        Assert.Null(exception);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Standard_до_2016_SP1_зупиняє_старт_бо_модель_архівації_не_працює()
    {
        await using var db = CreateContext();
        var validator = new SchemaValidator(db, Capabilities(mode: SqlEditionMode.Standard, major: 12), Clock);

        var error = await Assert.ThrowsAsync<SchemaIncompatibleException>(
            () => validator.ValidateAsync("Validate", CancellationToken.None));

        // ⛔ До 2016 SP1 партиціонування, columnstore і компресія — лише
        // Enterprise. Це не «повільніше», а «неможливо».
        Assert.Contains("партиціонування", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Developer_Edition_розпізнається_як_Enterprise()
    {
        var probe = new SqlCapabilitiesProbe();
        await probe.ProbeAsync(sql.ConnectionString, SqlEditionMode.Auto, CancellationToken.None);

        // ⚠ Developer і Evaluation повідомляють EngineEdition = 3 і зовні
        // невідрізнювані від Enterprise. Тест фіксує саме це правило, а не
        // редакцію конкретного сервера: на Express він теж має бути істинним,
        // бо перевіряє відображення 3 → Enterprise.
        var engineEdition = await ScalarAsync<int>("SELECT CAST(SERVERPROPERTY('EngineEdition') AS int)");
        var expected = engineEdition == 3 ? SqlEditionMode.Enterprise : SqlEditionMode.Standard;

        Assert.Equal(expected, probe.EffectiveMode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Явний_режим_Standard_перекриває_автовизначення()
    {
        var probe = new SqlCapabilitiesProbe();
        await probe.ProbeAsync(sql.ConnectionString, SqlEditionMode.Standard, CancellationToken.None);

        // Саме заради цього режим фіксують у проді явно: Developer виглядає як
        // Enterprise, і автовизначення обрало б стратегії, яких ліцензія не дає.
        Assert.Equal(SqlEditionMode.Standard, probe.EffectiveMode);
        Assert.False(probe.SupportsOnlineIndexRebuild);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-101")]
    public async Task Рівень_сумісності_нижче_130_зупиняє_старт_до_міграцій()
    {
        // ⛔ OPENJSON існує лише за COMPATIBILITY_LEVEL ≥ 130 — навіть на
        // сервері 2019+. База зі старого бекапу чи з `model` на 120 інакше
        // стартувала б і падала на першому пошуку чи зборі.
        var connectionString = await CreateBareDatabaseAsync("_Compat120", compatibilityLevel: 120);
        await using var db = CreateContext(connectionString);
        var validator = new SchemaValidator(db, Capabilities(), Clock);

        // Migrate, а не Validate: без перевірки саме тут валідатор пішов би
        // накочувати міграції на непридатну базу.
        var error = await Assert.ThrowsAsync<SchemaIncompatibleException>(
            () => validator.ValidateAsync("Migrate", CancellationToken.None));

        Assert.Contains("COMPATIBILITY_LEVEL = 130", error.Message, StringComparison.Ordinal);
        Assert.Contains("120", error.Message, StringComparison.Ordinal);
        Assert.StartsWith("ECR-SYS-5031: ", error.Message, StringComparison.Ordinal);

        // Зупинка ДО міграцій: історії міграцій на базі не з'явилось.
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys.tables WHERE name = N'__EFMigrationsHistory'";
        Assert.Equal(0, (int)(await command.ExecuteScalarAsync())!);
    }

    /// <remarks>
    /// ⛔ R6-X4/X4-02: дочірній воркер черги звіряє міграції тим самим методом і не бере задач на схемі
    /// іншої версії в будь-який бік. Мутації (CI): повертати <c>null</c> завжди → червоні «майбутня» і
    /// «бракує»; перевіряти лише один напрям → червоний інший.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Звірка_міграцій_для_воркера_бачить_обидва_напрями()
    {
        await using var db = CreateContext();
        Assert.Null(await SchemaValidator.MigrationMismatchAsync(db, CancellationToken.None));

        const string Ghost = "29991231235958_WorkerFromTheFuture";
        await ExecuteAsync(
            "INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion) " +
            $"VALUES (N'{Ghost}', N'99.0.0')");
        try
        {
            var newer = await SchemaValidator.MigrationMismatchAsync(db, CancellationToken.None);
            Assert.NotNull(newer);
            Assert.StartsWith("ECR-SYS-5031: ", newer, StringComparison.Ordinal);
            Assert.Contains(Ghost, newer, StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'{Ghost}'");
        }

        var victim = (await db.Database.GetAppliedMigrationsAsync()).Last();
        await ExecuteAsync($"DELETE FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'{victim}'");
        try
        {
            var older = await SchemaValidator.MigrationMismatchAsync(db, CancellationToken.None);
            Assert.NotNull(older);
            Assert.StartsWith("ECR-SYS-5031: The database schema is out of date", older, StringComparison.Ordinal);
            Assert.All(older, c => Assert.True(char.IsAscii(c), older)); // F346: the child worker prints it to a console
            Assert.Contains(victim, older, StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync(
                "INSERT INTO dbo.__EFMigrationsHistory (MigrationId, ProductVersion) " +
                $"VALUES (N'{victim}', N'10.0.11')");
        }
    }

    /// <remarks>
    /// ⛔ R6-X4/X4-03: штамп релізу схеми (<c>ECR.SchemaRelease</c>, пише крок 2 <c>deploy-ecr.ps1</c>) новіший
    /// за збірку — старий код на SQL-схемі новішого релізу (зміни лише в <c>Sql/*.sql</c> міграції EF не бачать).
    /// Без штампа, старіший чи рівний — не відмова. Мутації (CI): повертати <c>null</c> завжди → червоні
    /// «новіший» і ValidateAsync; порівнювати «≠» замість «&gt;» → червоний «старіший».
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Штамп_релізу_схеми_новіший_за_збірку_зупиняє_старт()
    {
        await using var db = CreateContext();
        var code = new Version(0, 0, 600, 0);

        // Фікстура штампа не ставить — звіряти нема з чим.
        Assert.Null(await SchemaValidator.SchemaReleaseMismatchAsync(db, code, CancellationToken.None));

        await ExecuteAsync(
            "EXEC sys.sp_addextendedproperty @name = N'" + SchemaValidator.SchemaReleaseProperty + "', @value = N'0.0.601';");
        try
        {
            var newer = await SchemaValidator.SchemaReleaseMismatchAsync(db, code, CancellationToken.None);
            Assert.NotNull(newer);
            Assert.StartsWith("ECR-SYS-5031: ", newer, StringComparison.Ordinal);
            Assert.Contains("0.0.601", newer, StringComparison.Ordinal);
            Assert.Contains("0.0.600", newer, StringComparison.Ordinal);

            Assert.Null(await SchemaValidator.SchemaReleaseMismatchAsync(db, new Version(0, 0, 601), CancellationToken.None));
            Assert.Null(await SchemaValidator.SchemaReleaseMismatchAsync(db, new Version(0, 0, 602), CancellationToken.None));

            await ExecuteAsync(
                "EXEC sys.sp_updateextendedproperty @name = N'" + SchemaValidator.SchemaReleaseProperty + "', @value = N'99.0.0';");
            var validator = new SchemaValidator(db, Capabilities(), Clock);
            var error = await Assert.ThrowsAsync<SchemaIncompatibleException>(
                () => validator.ValidateAsync("Migrate", CancellationToken.None));
            Assert.Contains("99.0.0", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync(
                "IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'" +
                SchemaValidator.SchemaReleaseProperty + "') EXEC sys.sp_dropextendedproperty @name = N'" +
                SchemaValidator.SchemaReleaseProperty + "';");
        }
    }

    /// <remarks>
    /// ⛔ R7-Y3/Y3-02: штамп <c>incomplete:&lt;версія&gt;</c> ставить крок 2 <c>deploy-ecr.ps1</c> ДО першого скрипта —
    /// крок 2 упав посередині (частину <c>Sql/*.sql</c> не накочено). Старт зупиняється за будь-якої версії
    /// збірки, зокрема тієї самої. Мутація (CI): прибрати гілку <c>incomplete:</c> → червоний (штамп не
    /// розбирається як версія і пропускався).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Незавершене_оновлення_схеми_зупиняє_старт()
    {
        await using var db = CreateContext();

        await ExecuteAsync(
            "EXEC sys.sp_addextendedproperty @name = N'" + SchemaValidator.SchemaReleaseProperty + "', @value = N'incomplete:0.0.600';");
        try
        {
            var same = await SchemaValidator.SchemaReleaseMismatchAsync(db, new Version(0, 0, 600, 0), CancellationToken.None);
            Assert.NotNull(same);
            Assert.StartsWith("ECR-SYS-5031: ", same, StringComparison.Ordinal);
            Assert.Contains("0.0.600", same, StringComparison.Ordinal);
            Assert.Contains("-SkipSchema", same, StringComparison.Ordinal);

            Assert.NotNull(await SchemaValidator.SchemaReleaseMismatchAsync(db, new Version(0, 0, 599), CancellationToken.None));
            Assert.NotNull(await SchemaValidator.SchemaReleaseMismatchAsync(db, new Version(0, 0, 601), CancellationToken.None));

            var validator = new SchemaValidator(db, Capabilities(), Clock);
            var error = await Assert.ThrowsAsync<SchemaIncompatibleException>(
                () => validator.ValidateAsync("Migrate", CancellationToken.None));
            Assert.Contains("not finished", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            await ExecuteAsync(
                "IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'" +
                SchemaValidator.SchemaReleaseProperty + "') EXEC sys.sp_dropextendedproperty @name = N'" +
                SchemaValidator.SchemaReleaseProperty + "';");
        }
    }

    /// <summary>Порожня база: є, але без файлових груп і схем партиціонування.</summary>
    /// <param name="suffix">Суфікс імені: різні тести — різні бази.</param>
    /// <param name="compatibilityLevel">Рівень сумісності; <see langword="null"/> — типовий інстансу.</param>
    private async Task<string> CreateBareDatabaseAsync(string suffix = "_Bare", int? compatibilityLevel = null)
    {
        var builder = new SqlConnectionStringBuilder(sql.ConnectionString);
        var bare = builder.InitialCatalog + suffix;

        await using var connection = new SqlConnection(
            new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" }.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            IF DB_ID(N'{bare}') IS NOT NULL
            BEGIN
                ALTER DATABASE [{bare}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE [{bare}];
            END
            CREATE DATABASE [{bare}]{TestDatabaseFiles.Clause(bare)};
            """;
        if (compatibilityLevel is { } level)
        {
            command.CommandText += $"\nALTER DATABASE [{bare}] SET COMPATIBILITY_LEVEL = {level};";
        }

        await command.ExecuteNonQueryAsync();

        builder.InitialCatalog = bare;
        return builder.ConnectionString;
    }

    /// <summary>
    /// Sql-only procedures (created by deploy-ecr step 2, not by EF): missing => non-fatal warning with names (server log only);
    /// present => none; metadata not visible (canary absent) => none; full startup validation still passes.
    /// Mutation: drop the entry from <c>SqlOnlyProcedures</c> - the missing case is red.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Відсутня_Sql_only_процедура_дає_нефатальне_попередження_присутня_і_невизначена_ні()
    {
        await using (var db = CreateContext())
        {
            var present = new SchemaValidator(db, Capabilities(), Clock);
            await present.ValidateSqlOnlyProceduresAsync(CancellationToken.None);
            Assert.DoesNotContain(present.Warnings, w => w.Contains("deploy-ecr", StringComparison.Ordinal));
        }

        // Indeterminate: a database without the canary table (metadata not visible) - no warning, no exception.
        await using (var bare = CreateContext(await CreateBareDatabaseAsync()))
        {
            var unknown = new SchemaValidator(bare, Capabilities(), Clock);
            await unknown.ValidateSqlOnlyProceduresAsync(CancellationToken.None);
            Assert.Empty(unknown.Warnings);
        }

        try
        {
            await ExecuteAsync("DROP PROCEDURE rpt.usp_GenerateStableViews");
            await using var db = CreateContext();
            var missing = new SchemaValidator(db, Capabilities(), Clock);
            await missing.ValidateAsync("Validate", CancellationToken.None);   // startup is not stopped
            var warning = Assert.Single(missing.Warnings, w => w.Contains("deploy-ecr", StringComparison.Ordinal));
            Assert.Contains("usp_GenerateStableViews", warning, StringComparison.Ordinal);
            Assert.DoesNotContain("usp_GenerateTemplateViews", warning, StringComparison.Ordinal);
        }
        finally
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Persistence", "Sql", "05-rpt-views.sql");
            await using var connection = new SqlConnection(sql.ConnectionString);
            await connection.OpenAsync();
            foreach (var batch in SqlBatches.Split(await File.ReadAllTextAsync(path)))
            {
                await using var command = connection.CreateCommand();
                command.CommandText = batch;
                command.CommandTimeout = 300;
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    /// <summary>
    /// Without a procedure that a page needs the program does not start, and says which one and what to run. A database whose tables cannot
    /// be seen says nothing. Mutation: drop the call from <c>ValidateAsync</c> - red.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Start_is_stopped_without_a_required_procedure()
    {
        await using (var bare = CreateContext(await CreateBareDatabaseAsync()))
        {
            await new SchemaValidator(bare, Capabilities(), Clock).ValidateRequiredProceduresAsync(CancellationToken.None);
        }

        try
        {
            await ExecuteAsync("DROP PROCEDURE doc.usp_DocumentIssueCounts");
            await using var db = CreateContext();
            var error = await Assert.ThrowsAsync<SchemaIncompatibleException>(
                () => new SchemaValidator(db, Capabilities(), Clock).ValidateAsync("Validate", CancellationToken.None));
            Assert.Contains("ECR-SYS-5031", error.Message, StringComparison.Ordinal);
            Assert.Contains("doc.usp_DocumentIssueCounts", error.Message, StringComparison.Ordinal);
            Assert.Contains("deploy-ecr.ps1", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            await DocumentIssueProcedureTests.RunScriptAsync(sql.ConnectionString);
        }

        await using var again = CreateContext();
        await new SchemaValidator(again, Capabilities(), Clock).ValidateRequiredProceduresAsync(CancellationToken.None);
    }

    private EcrDbContext CreateContext(string? connectionString = null)
        => new(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(connectionString ?? sql.ConnectionString)
            .Options);

    /// <summary>Керований годинник: запас партицій рахується від «зараз».</summary>
    private static readonly TestClock Clock = new(new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc));

    private static FakeCapabilities Capabilities(
        SqlEditionMode mode = SqlEditionMode.Standard, int major = 15, bool rcsi = true)
        => new FakeCapabilities(mode, major, rcsi);

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return (T)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// Y2-05 (аудит R11): блокування міграції, яке інший вузол тримає довше за очікування, — відмова старту з
    /// причиною, а не мовчазне продовження (паралельні DDL). Код повернення <c>sp_getapplock</c> тепер перевіряється.
    /// </summary>
    /// <remarks>Мутація: прибрати перевірку `code &lt; 0` в `AcquireMigrationLockAsync` — виняток не кидається, червоніє.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "Y2-05")]
    public async Task Зайняте_блокування_міграції_зупиняє_старт_із_причиною()
    {
        await using var holder = new SqlConnection(sql.ConnectionString);
        await holder.OpenAsync();
        await SchemaValidator.AcquireMigrationLockAsync(holder, 1_000, CancellationToken.None);

        await using var waiter = new SqlConnection(sql.ConnectionString);
        await waiter.OpenAsync();

        var error = await Assert.ThrowsAsync<SchemaIncompatibleException>(
            () => SchemaValidator.AcquireMigrationLockAsync(waiter, 300, CancellationToken.None));

        Assert.Contains("Ecr.Migrate", error.Message, StringComparison.Ordinal);
        Assert.Contains("migration lock", error.Message, StringComparison.Ordinal);

        // Вільне блокування беруть без відмови (контроль: тест не доводить «завжди кидає»).
        await using var release = holder.CreateCommand();
        release.CommandText = "EXEC sp_releaseapplock @Resource = N'Ecr.Migrate', @LockOwner = 'Session';";
        await release.ExecuteNonQueryAsync();

        await SchemaValidator.AcquireMigrationLockAsync(waiter, 300, CancellationToken.None);
        await using var release2 = waiter.CreateCommand();
        release2.CommandText = "EXEC sp_releaseapplock @Resource = N'Ecr.Migrate', @LockOwner = 'Session';";
        await release2.ExecuteNonQueryAsync();
    }

    /// <summary>Можливості СУБД без звернення до сервера.</summary>
    /// <remarks>
    /// Підміняються саме вони, а не база: підняти SQL Server 2014 Standard
    /// заради одного тесту неможливо, а перевіряється тут рішення валідатора,
    /// а не вміння сервера.
    /// </remarks>
    private sealed record FakeCapabilities(SqlEditionMode Mode, int Major, bool Rcsi) : ISqlCapabilities
    {
        public SqlEditionMode EffectiveMode => Mode;

        public string EditionName => Mode.ToString();

        public int ProductMajorVersion => Major;

        public bool IsReadCommittedSnapshotOn => Rcsi;

        public bool SupportsOnlineIndexRebuild => Mode == SqlEditionMode.Enterprise;

        public bool SupportsResourceGovernor => Mode == SqlEditionMode.Enterprise;

        public int ArchiveBatchSize => Mode == SqlEditionMode.Enterprise ? 2_000_000 : 500_000;
    }
}
