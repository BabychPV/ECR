using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Ecr.TestKit;

/// <summary>
/// Тести міграцій: порожня база доводиться до потрібної міграції не з нуля, а з найближчої копії, і ідемпотентний
/// скрипт генерується раз на процес.
/// </summary>
/// <remarks>
/// ✎ 2026-12-07 (план оптимізації тестів, docs/build/TEST-OPTIMIZATION-PLAN-2026-12-07.md, C11). Замір: ~60 тестів
/// міграцій (24 класи) створюють порожню базу й проганяють УСІ міграції до «останньої перед своєю» — 8 с на робочій
/// машині, а потім ще раз генерують той самий ідемпотентний скрипт (4,2 с чистого CPU, 428 КБ тексту). У частинах
/// `core-persistence-*` це близько третини часу тестів.
///
/// Як працює: перший прогін з нуля зупиняється на кожній <see cref="CheckpointEvery"/>-й міграції й знімає копію
/// (`BACKUP … COPY_ONLY`, ~0,2 с); копія знімається й на цільовій міграції. Наступна порожня база відновлюється з
/// найближчої копії не пізніше цілі (`RESTORE … WITH REPLACE`) і доганяє решту міграцій звичайним мігратором. Вміст
/// той самий, що дав би прогін з нуля тим самим кодом: копія — це база, яку щойно побудував мігратор.
///
/// ⚠ Швидкий шлях — лише для ПОРОЖНЬОЇ бази (жодного обʼєкта користувача) і цілі, що є точним ідентифікатором
/// міграції. Усе інше (Up/Down під тестом, ціль `0`, база з даними) іде звичайним мігратором без змін.
/// ⚠ Відмова BACKUP/RESTORE — не помилка тесту: кеш вимикається до кінця процесу, база будується з нуля.
/// Вимкнути цілком: <c>ECR_TEST_DB_TEMPLATE=0</c>.
/// </remarks>
public static class MigratedDatabaseCache
{
    /// <summary>Крок контрольних копій під час прогону з нуля.</summary>
    public const int CheckpointEvery = 30;

    private const string TemplateVariable = "ECR_TEST_DB_TEMPLATE";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Dictionary<string, SortedDictionary<int, Copy>> Copies = new(StringComparer.Ordinal);
    private static readonly Dictionary<Type, string> Scripts = [];
    private static readonly Lock ScriptGate = new();

    private static int restored;
    private static bool broken;
    private static string? failure;

    /// <summary>Скільки баз цього процесу піднято з копії (для тестів).</summary>
    public static int Restored => Volatile.Read(ref restored);

    /// <summary>Причина, з якої кеш вимкнувся до кінця процесу; <c>null</c> — працює.</summary>
    public static string? Failure => Volatile.Read(ref failure);

    private static bool Enabled =>
        !Volatile.Read(ref broken)
        && !string.Equals(Environment.GetEnvironmentVariable(TemplateVariable), "0", StringComparison.Ordinal);

    /// <summary>
    /// Міграція, наступна за <paramref name="before"/>, — та, яку перевіряє клас тестів з «останньою перед своєю».
    /// </summary>
    /// <remarks>
    /// ⚠ Up під тестом іде ДО НЕЇ, а не до останньої міграції. Замір 07.12: тест, написаний, коли його міграція була
    /// останньою, з кожною новою міграцією накочував і відкочував дедалі більше сторонніх кроків (вже ~70, по 4–5 с за
    /// виклик) — час усіх таких тестів ріс разом із кількістю міграцій.
    /// </remarks>
    /// <typeparam name="TContext">Контекст, чия збірка містить міграції.</typeparam>
    /// <param name="before">Ідентифікатор міграції перед шуканою.</param>
    public static string After<TContext>(string before)
        where TContext : DbContext
    {
        var ids = typeof(TContext).Assembly.GetTypes()
            .Select(type => type.GetCustomAttributes(typeof(MigrationAttribute), false).OfType<MigrationAttribute>().FirstOrDefault()?.Id)
            .Where(id => id is not null)
            .Select(id => id!)
            .Order(StringComparer.Ordinal)
            .ToList();
        var index = ids.FindIndex(id => string.Equals(id, before, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < ids.Count
            ? ids[index + 1]
            : throw new InvalidOperationException($"Немає міграції після «{before}».");
    }

    /// <summary>Ідемпотентний скрипт усіх міграцій (той самий <c>migration.sql</c>), згенерований раз на процес.</summary>
    /// <param name="db">Контекст.</param>
    public static string IdempotentScript(DbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        lock (ScriptGate)
        {
            if (!Scripts.TryGetValue(db.GetType(), out var script))
            {
                script = db.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent);
                Scripts[db.GetType()] = script;
            }

            return script;
        }
    }

    /// <summary>
    /// Те саме, що <c>IMigrator.MigrateAsync(target)</c>; порожню базу доводить до цілі з найближчої копії.
    /// </summary>
    /// <param name="db">Контекст бази, яку мігрують.</param>
    /// <param name="target">Цільова міграція; <c>null</c> — остання.</param>
    public static async Task MigrateAsync(DbContext db, string? target = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        var migrator = db.GetService<IMigrator>();
        var all = db.Database.GetMigrations().ToList();
        var goal = target is null
            ? all.Count - 1
            : all.FindIndex(m => string.Equals(m, target, StringComparison.OrdinalIgnoreCase));
        var connectionString = db.Database.GetConnectionString();

        if (!Enabled || goal < 0 || string.IsNullOrEmpty(connectionString))
        {
            await migrator.MigrateAsync(target).ConfigureAwait(false);
            return;
        }

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            var database = builder.InitialCatalog;
            var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" }.ConnectionString;

            var shape = await DescribeEmptyAsync(connectionString).ConfigureAwait(false);
            if (shape is null)
            {
                await migrator.MigrateAsync(target).ConfigureAwait(false);
                return;
            }

            var key = builder.DataSource + "|" + shape;
            if (!Copies.TryGetValue(key, out var copies))
            {
                Copies[key] = copies = [];
            }

            var at = -1;
            var nearest = copies.Keys.Where(k => k <= goal).Select(k => (int?)k).LastOrDefault();
            if (nearest is { } index)
            {
                // Пул цієї бази: відновлення рве її зʼєднання, старі з пулу не мають дістатися тестові.
                using (var pooled = new SqlConnection(connectionString))
                {
                    SqlConnection.ClearPool(pooled);
                }

                if (await TryRestoreAsync(master, database, copies[index]).ConfigureAwait(false))
                {
                    Interlocked.Increment(ref restored);
                    at = index;
                }
            }

            while (at < goal)
            {
                var next = Math.Min(goal, ((at + 1) / CheckpointEvery * CheckpointEvery) + CheckpointEvery - 1);
                await migrator.MigrateAsync(all[next]).ConfigureAwait(false);
                at = next;
                if (Enabled && !copies.ContainsKey(at)
                    && await TryBackupAsync(master, database, at).ConfigureAwait(false) is { } copy)
                {
                    copies[at] = copy;
                }
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Параметри порожньої бази (ключ копії); <c>null</c> — база не порожня.</summary>
    private static async Task<string?> DescribeEmptyAsync(string connectionString)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CASE WHEN EXISTS (SELECT 1 FROM sys.objects WHERE is_ms_shipped = 0) THEN NULL
                        ELSE CONCAT(d.collation_name COLLATE DATABASE_DEFAULT, N'|', d.is_read_committed_snapshot_on, N'|',
                                    d.recovery_model_desc COLLATE DATABASE_DEFAULT, N'|', d.compatibility_level) END
              FROM sys.databases AS d WHERE d.database_id = DB_ID();
            """;
        return await command.ExecuteScalarAsync().ConfigureAwait(false) as string;
    }

    private static async Task<Copy?> TryBackupAsync(string master, string database, int index)
    {
        try
        {
            await using var connection = new SqlConnection(master);
            await connection.OpenAsync().ConfigureAwait(false);

            var directory = await ScalarAsync(
                connection, "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(400));")
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(directory))
            {
                Break("BACKUP: сервер не має типового каталогу копій");
                return null;
            }

            // Імʼя стале для робочої копії й проєкту: кожен прогін перезаписує свої файли, а не накопичує нові.
            var separator = directory.Contains('/', StringComparison.Ordinal) ? '/' : Path.DirectorySeparatorChar;
            var path = directory.TrimEnd('/', Path.DirectorySeparatorChar) + separator
                       + SqlServerFixture.DefaultDatabaseName() + ".mig"
                       + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bak";

            var files = new List<CopyFile>();
            await using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    "SELECT name, physical_name FROM sys.master_files WHERE database_id = DB_ID(@db) ORDER BY file_id;";
                command.Parameters.Add(new SqlParameter("@db", database));
                await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    files.Add(new CopyFile(reader.GetString(0), reader.GetString(1)));
                }
            }

            // ⛔ COPY_ONLY: звичайна повна копія починає ланцюжок журналу бази-джерела (див. SqlServerFixture.Template).
            await ExecuteAsync(
                connection,
                $"BACKUP DATABASE [{database}] TO DISK = N'{Quote(path)}' WITH INIT, FORMAT, COPY_ONLY;")
                .ConfigureAwait(false);
            return new Copy(database, path, files);
        }
        catch (SqlException error)
        {
            Break($"BACKUP [{database}]: {error.Number} {error.Message}");
            return null;
        }
    }

    private static async Task<bool> TryRestoreAsync(string master, string database, Copy copy)
    {
        await using var connection = new SqlConnection(master);
        await connection.OpenAsync().ConfigureAwait(false);

        var collation = await ScalarAsync(
            connection, $"SELECT CAST(collation_name AS nvarchar(128)) FROM sys.databases WHERE name = N'{Quote(database)}';")
            .ConfigureAwait(false);
        try
        {
            var moves = copy.Files.Select(f =>
                $"MOVE N'{Quote(f.LogicalName)}' TO N'{Quote(Retarget(f.PhysicalName, copy.DatabaseName, database))}'");
            await ExecuteAsync(connection, $"""
                ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                RESTORE DATABASE [{database}] FROM DISK = N'{Quote(copy.BackupPath)}'
                    WITH REPLACE, {string.Join(", ", moves)};
                ALTER DATABASE [{database}] SET MULTI_USER;
                """).ConfigureAwait(false);

            // Відновлена база має ланцюжок журналу; SIMPLE → назад рве його (як у щойно створеної).
            var recovery = await ScalarAsync(
                connection,
                $"SELECT CAST(recovery_model_desc AS nvarchar(20)) FROM sys.databases WHERE name = N'{Quote(database)}';")
                .ConfigureAwait(false);
            if (!string.Equals(recovery, "SIMPLE", StringComparison.OrdinalIgnoreCase))
            {
                await ExecuteAsync(connection, $"ALTER DATABASE [{database}] SET RECOVERY SIMPLE;").ConfigureAwait(false);
                await ExecuteAsync(connection, $"ALTER DATABASE [{database}] SET RECOVERY {recovery};")
                    .ConfigureAwait(false);
            }

            // Клас, що щоразу створює базу з тим самим імʼям, відновлюється у власну копію: імена вже ті самі.
            var sameName = string.Equals(copy.DatabaseName, database, StringComparison.OrdinalIgnoreCase);
            foreach (var file in copy.Files.Where(
                f => !sameName && f.LogicalName.Contains(copy.DatabaseName, StringComparison.OrdinalIgnoreCase)))
            {
                var renamed = file.LogicalName.Replace(copy.DatabaseName, database, StringComparison.OrdinalIgnoreCase);
                await ExecuteAsync(
                    connection,
                    $"ALTER DATABASE [{database}] MODIFY FILE (NAME = N'{Quote(file.LogicalName)}', NEWNAME = N'{Quote(renamed)}');")
                    .ConfigureAwait(false);
            }

            return true;
        }
        catch (SqlException error)
        {
            // База могла лишитися напіввідновленою: створюємо її заново порожньою, кеш до кінця процесу вимкнено.
            Break($"RESTORE [{database}] з [{copy.DatabaseName}]: {error.Number} {error.Message}");
            await ExecuteAsync(connection, $"""
                IF DB_ID(N'{database}') IS NOT NULL
                BEGIN
                    IF DATABASEPROPERTYEX(N'{database}', 'Status') = N'ONLINE'
                        ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{database}];
                END
                CREATE DATABASE [{database}]{TestDatabaseFiles.Clause(database)} COLLATE {collation};
                """).ConfigureAwait(false);
            return false;
        }
    }

    private static void Break(string reason)
    {
        Volatile.Write(ref failure, reason);
        Volatile.Write(ref broken, true);
    }

    private static string Retarget(string physicalName, string sourceDatabase, string database)
    {
        var cut = physicalName.LastIndexOfAny(['/', Path.DirectorySeparatorChar]) + 1;
        var file = physicalName[cut..];
        return file.Contains(sourceDatabase, StringComparison.OrdinalIgnoreCase)
            ? physicalName[..cut] + file.Replace(sourceDatabase, database, StringComparison.OrdinalIgnoreCase)
            : physicalName[..cut] + database + "_" + file;
    }

    private static string Quote(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task<string?> ScalarAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync().ConfigureAwait(false) as string;
    }

    private sealed record CopyFile(string LogicalName, string PhysicalName);

    private sealed record Copy(string DatabaseName, string BackupPath, IReadOnlyList<CopyFile> Files);
}
