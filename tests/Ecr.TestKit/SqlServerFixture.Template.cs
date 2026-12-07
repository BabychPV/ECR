using Microsoft.Data.SqlClient;

namespace Ecr.TestKit;

/// <content>
/// Шаблон бази: перша база процесу будується повністю, наступні — відновленням її резервної копії.
/// </content>
/// <remarks>
/// ✎ 2026-12-07 (план оптимізації тестів, docs/build/TEST-OPTIMIZATION-PLAN-2026-12-07.md, C9). Замір: повне
/// розгортання тестової бази (файлові групи, усі міграції, скрипти, сід) — 37 с на робочій машині; 51 тест бере ВЛАСНУ
/// базу (<see cref="WithOwnDatabase"/>) і платив ці секунди щоразу — у частині `core-reporting` тести йшли 563 с, а
/// частина 1319 с. Копія тієї самої бази: BACKUP 0,2 с, RESTORE 0,9 с.
///
/// ⚠ Копія знімається ОДРАЗУ після розгортання першої бази процесу, до першого тесту, тож наступні бази мають той
/// самий вміст, що дало б повне розгортання тим самим кодом. Шлях розгортання лишається перевіреним: першу базу
/// кожного процесу будує він.
///
/// ⚠ Будь-яка відмова (немає прав на BACKUP, диск, інша редакція) — не помилка тесту: база будується повністю, як
/// раніше. Вимкнути цілком: <c>ECR_TEST_DB_TEMPLATE=0</c>.
/// </remarks>
public sealed partial class SqlServerFixture
{
    /// <summary>Вимикач шаблону: <c>0</c> — кожна база будується повністю.</summary>
    private const string TemplateVariable = "ECR_TEST_DB_TEMPLATE";

    private static readonly SemaphoreSlim TemplateGate = new(1, 1);

    /// <summary>Копія першої бази процесу; <c>null</c> — ще немає або зняти не вдалося.</summary>
    private static DatabaseTemplate? template;

    private static int restoredFromTemplate;

    /// <summary>Скільки баз цього процесу піднято з шаблону (для тестів фікстури).</summary>
    public static int RestoredFromTemplate => Volatile.Read(ref restoredFromTemplate);

    private static bool TemplateEnabled =>
        !string.Equals(Environment.GetEnvironmentVariable(TemplateVariable), "0", StringComparison.Ordinal);

    /// <summary>Знімає копію щойно розгорнутої бази, якщо в цьому процесі її ще немає.</summary>
    private async Task CaptureTemplateAsync(string serverConnection)
    {
        if (!TemplateEnabled || template is not null)
        {
            return;
        }

        await TemplateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (template is not null)
            {
                return;
            }

            await using var connection = await OpenMasterAsync(serverConnection).ConfigureAwait(false);
            var directory = await ScalarAsync(
                connection, "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(400));")
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            // Імʼя стале для робочої копії, проєкту й шарда: кожен прогін перезаписує свій файл, а не накопичує нові.
            var separator = directory.Contains('/', StringComparison.Ordinal) ? '/' : Path.DirectorySeparatorChar;
            var path = directory.TrimEnd('/', Path.DirectorySeparatorChar)
                       + separator + DefaultDatabaseName() + ".tpl.bak";

            var files = new List<TemplateFile>();
            await using (var command = connection.CreateCommand())
            {
                command.CommandText =
                    "SELECT name, physical_name FROM sys.master_files WHERE database_id = DB_ID(@db) ORDER BY file_id;";
                command.Parameters.Add(new SqlParameter("@db", DatabaseName));
                await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
                while (await reader.ReadAsync().ConfigureAwait(false))
                {
                    files.Add(new TemplateFile(reader.GetString(0), reader.GetString(1)));
                }
            }

            // ⛔ COPY_ONLY обовʼязково. Звичайна повна копія починає ланцюжок журналу: база в моделі FULL, яка ДО першої
            // повної копії сама звільняла журнал на CHECKPOINT, після неї чекає копії журналу (log_reuse_wait =
            // LOG_BACKUP) — і журнал спільної бази колекції росте до стелі `TestDatabaseSizeTests` (прогін
            // 47904582268: 280 МБ, колекція червона цілком). Копія COPY_ONLY ланцюжка не починає.
            await ExecuteAsync(
                connection,
                $"BACKUP DATABASE [{DatabaseName}] TO DISK = N'{Quote(path)}' WITH INIT, FORMAT, COPY_ONLY;")
                .ConfigureAwait(false);

            template = new DatabaseTemplate(serverConnection, DatabaseName, path, files);
        }
        catch (SqlException)
        {
            // Копії немає — наступні бази будуються повністю.
        }
        finally
        {
            TemplateGate.Release();
        }
    }

    /// <summary>Піднімає базу з копії; <c>null</c> — копії немає або відновити не вдалося (будувати повністю).</summary>
    private async Task<string?> TryRestoreFromTemplateAsync(string serverConnection)
    {
        var source = template;
        if (!TemplateEnabled || source is null
            || !string.Equals(source.ServerConnection, serverConnection, StringComparison.Ordinal)
            || string.Equals(source.DatabaseName, DatabaseName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            await RetryDdlAsync("RESTORE DATABASE " + DatabaseName, async () =>
            {
                await using var connection = await OpenMasterAsync(serverConnection).ConfigureAwait(false);
                await ExecuteAsync(connection, $"""
                    IF DB_ID(N'{DatabaseName}') IS NOT NULL
                    BEGIN
                        ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                        DROP DATABASE [{DatabaseName}];
                    END
                    """).ConfigureAwait(false);

                var moves = source.Files.Select(f =>
                    $"MOVE N'{Quote(f.LogicalName)}' TO N'{Quote(Retarget(f.PhysicalName, source.DatabaseName))}'");
                await ExecuteAsync(
                    connection,
                    $"RESTORE DATABASE [{DatabaseName}] FROM DISK = N'{Quote(source.BackupPath)}' "
                    + $"WITH {string.Join(", ", moves)};")
                    .ConfigureAwait(false);

                // ⛔ Відновлена база має ланцюжок журналу (вона піднята з повної копії) і журнал на CHECKPOINT не
                // звільняє. SIMPLE → назад у ту саму модель рве ланцюжок: база знову поводиться, як щойно створена.
                var recovery = await ScalarAsync(
                    connection,
                    $"SELECT CAST(recovery_model_desc AS nvarchar(20)) FROM sys.databases WHERE name = N'{Quote(DatabaseName)}';")
                    .ConfigureAwait(false);
                if (!string.Equals(recovery, "SIMPLE", StringComparison.OrdinalIgnoreCase))
                {
                    await ExecuteAsync(connection, $"ALTER DATABASE [{DatabaseName}] SET RECOVERY SIMPLE;")
                        .ConfigureAwait(false);
                    await ExecuteAsync(connection, $"ALTER DATABASE [{DatabaseName}] SET RECOVERY {recovery};")
                        .ConfigureAwait(false);
                }

                // Логічні імена файлів — як у повного розгортання (в них імʼя бази).
                foreach (var file in source.Files.Where(
                    f => f.LogicalName.Contains(source.DatabaseName, StringComparison.OrdinalIgnoreCase)))
                {
                    var renamed = file.LogicalName.Replace(
                        source.DatabaseName, DatabaseName, StringComparison.OrdinalIgnoreCase);
                    await ExecuteAsync(
                        connection,
                        $"ALTER DATABASE [{DatabaseName}] MODIFY FILE "
                        + $"(NAME = N'{Quote(file.LogicalName)}', NEWNAME = N'{Quote(renamed)}');")
                        .ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        catch (SqlException)
        {
            return null;
        }

        Interlocked.Increment(ref restoredFromTemplate);
        return new SqlConnectionStringBuilder(serverConnection)
        {
            InitialCatalog = DatabaseName,
            TrustServerCertificate = true,
        }.ConnectionString;
    }

    /// <summary>Шлях файла нової бази: той самий каталог, імʼя бази-джерела замінено на імʼя цієї.</summary>
    private string Retarget(string physicalName, string sourceDatabase)
    {
        var cut = physicalName.LastIndexOfAny(['/', Path.DirectorySeparatorChar]) + 1;
        var directory = physicalName[..cut];
        var file = physicalName[cut..];

        return file.Contains(sourceDatabase, StringComparison.OrdinalIgnoreCase)
            ? directory + file.Replace(sourceDatabase, DatabaseName, StringComparison.OrdinalIgnoreCase)
            : directory + DatabaseName + "_" + file;
    }

    private static string Quote(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static async Task<SqlConnection> OpenMasterAsync(string serverConnection)
    {
        var connection = new SqlConnection(new SqlConnectionStringBuilder(serverConnection)
        {
            InitialCatalog = "master",
            TrustServerCertificate = true,
        }.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        return connection;
    }

    private static async Task<string?> ScalarAsync(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync().ConfigureAwait(false) as string;
    }

    private sealed record TemplateFile(string LogicalName, string PhysicalName);

    private sealed record DatabaseTemplate(
        string ServerConnection, string DatabaseName, string BackupPath, IReadOnlyList<TemplateFile> Files);
}
