using System.Collections.Concurrent;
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
/// раніше, і причину видно в журналі прогону. Вимкнути цілком: <c>ECR_TEST_DB_TEMPLATE=0</c>.
///
/// ✎ 2026-12-24 (fx-test-template-same-name): a class that runs alone gives the backup itself, and its next database has the same name.
/// That name was left out of the restore, so every test paid for a full build (about 20 s on GitHub): 25 minutes were not enough for 70 tests.
/// </remarks>
public sealed partial class SqlServerFixture
{
    /// <summary>Вимикач шаблону: <c>0</c> — кожна база будується повністю.</summary>
    private const string TemplateVariable = "ECR_TEST_DB_TEMPLATE";

    private static readonly SemaphoreSlim TemplateGate = new(1, 1);

    private static readonly TemplateStore ProcessTemplate = new(string.Empty);

    private TemplateStore _store = ProcessTemplate;

    /// <summary>Скільки баз цього процесу піднято з шаблону (для тестів фікстури).</summary>
    public static int RestoredFromTemplate => ProcessTemplate.Restored;

    /// <summary>A database of its own with a backup of its own - for the tests of the fixture, which must not touch the backup of the process.</summary>
    /// <param name="nameSuffix">The suffix of the database name.</param>
    /// <param name="store">Where the backup is kept.</param>
    public static SqlServerFixture WithOwnDatabase(string nameSuffix, TemplateStore store) => new(nameSuffix) { _store = store };

    private static bool TemplateEnabled =>
        !string.Equals(Environment.GetEnvironmentVariable(TemplateVariable), "0", StringComparison.Ordinal);

    /// <summary>Знімає копію щойно розгорнутої бази, якщо в цьому процесі її ще немає.</summary>
    private async Task CaptureTemplateAsync(string serverConnection)
    {
        if (!TemplateEnabled || _store.Template is not null)
        {
            return;
        }

        await TemplateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_store.Template is not null)
            {
                return;
            }

            await using var connection = await OpenMasterAsync(serverConnection).ConfigureAwait(false);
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

            // Before SQL Server 2019 the server does not name its backup folder: the folder of the data file does then.
            var directory = await ScalarAsync(
                connection, "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(400));")
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(directory))
            {
                directory = files[0].PhysicalName[..files[0].PhysicalName.LastIndexOfAny(['/', Path.DirectorySeparatorChar])];
            }

            // Імʼя стале для робочої копії, проєкту й шарда: кожен прогін перезаписує свій файл, а не накопичує нові.
            // Two processes of one build folder do share the file, so the backup carries a mark of its own and the restore asks for it.
            var separator = directory.Contains('/', StringComparison.Ordinal) ? '/' : Path.DirectorySeparatorChar;
            var path = directory.TrimEnd('/', Path.DirectorySeparatorChar)
                       + separator + DefaultDatabaseName() + _store.FileSuffix + ".tpl.bak";
            var mark = Guid.NewGuid().ToString("N");

            // ⛔ COPY_ONLY обовʼязково. Звичайна повна копія починає ланцюжок журналу: база в моделі FULL, яка ДО першої
            // повної копії сама звільняла журнал на CHECKPOINT, після неї чекає копії журналу (log_reuse_wait =
            // LOG_BACKUP) — і журнал спільної бази колекції росте до стелі `TestDatabaseSizeTests` (прогін
            // 47904582268: 280 МБ, колекція червона цілком). Копія COPY_ONLY ланцюжка не починає.
            await ExecuteAsync(
                connection,
                $"BACKUP DATABASE [{DatabaseName}] TO DISK = N'{Quote(path)}' WITH INIT, FORMAT, COPY_ONLY, NAME = N'{mark}';")
                .ConfigureAwait(false);

            _store.Template = new DatabaseTemplate(serverConnection, DatabaseName, path, mark, files);
        }
        catch (SqlException ex)
        {
            // Копії немає — наступні бази будуються повністю.
            _store.Say($"no backup of {DatabaseName}, the next databases are built in full: {ex.Message}");
        }
        finally
        {
            TemplateGate.Release();
        }
    }

    /// <summary>Піднімає базу з копії; <c>null</c> — копії немає або відновити не вдалося (будувати повністю).</summary>
    private async Task<string?> TryRestoreFromTemplateAsync(string serverConnection)
    {
        var source = _store.Template;
        if (!TemplateEnabled || source is null
            || !string.Equals(source.ServerConnection, serverConnection, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            await RetryDdlAsync("RESTORE DATABASE " + DatabaseName, async () =>
            {
                await using var connection = await OpenMasterAsync(serverConnection).ConfigureAwait(false);
                await ExecuteAsync(connection, DropIfExists()).ConfigureAwait(false);

                var moves = source.Files.Select(f =>
                    $"MOVE N'{Quote(f.LogicalName)}' TO N'{Quote(Retarget(f.PhysicalName, source.DatabaseName))}'");
                await ExecuteAsync(
                    connection,
                    $"RESTORE DATABASE [{DatabaseName}] FROM DISK = N'{Quote(source.BackupPath)}' "
                    + $"WITH {string.Join(", ", moves)};")
                    .ConfigureAwait(false);

                var restoredMark = await ScalarAsync(connection, $"""
                    SELECT TOP (1) CAST(b.name AS nvarchar(128))
                      FROM msdb.dbo.restorehistory AS r JOIN msdb.dbo.backupset AS b ON b.backup_set_id = r.backup_set_id
                     WHERE r.destination_database_name = N'{DatabaseName}' ORDER BY r.restore_history_id DESC;
                    """).ConfigureAwait(false);
                if (!string.Equals(restoredMark, source.Mark, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ForeignBackupException($"{source.BackupPath} was overwritten by another process");
                }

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

                // Логічні імена файлів — як у повного розгортання (в них імʼя бази). The same name again (a class with a database for
                // every test, run alone) has them already.
                var sameName = string.Equals(source.DatabaseName, DatabaseName, StringComparison.OrdinalIgnoreCase);
                foreach (var file in source.Files.Where(
                    f => !sameName && f.LogicalName.Contains(source.DatabaseName, StringComparison.OrdinalIgnoreCase)))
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
        catch (Exception ex) when (ex is SqlException or TransientSqlRetryExhaustedException or ForeignBackupException)
        {
            // The full build follows and gives a new backup.
            _store.Forget(source);
            _store.Say($"{DatabaseName} is built in full, the backup of {source.DatabaseName} could not be restored: {ex.Message}");
            return null;
        }

        _store.CountRestored();
        var target = new SqlConnectionStringBuilder(serverConnection)
        {
            InitialCatalog = DatabaseName,
            TrustServerCertificate = true,
        }.ConnectionString;

        // The connections of the former database of this name are cut by the DROP; the pool must not hand them out.
        await using var pooled = new SqlConnection(target);
        SqlConnection.ClearPool(pooled);
        return target;
    }

    /// <summary>Drops the database of this name. A restore that broke off leaves it RESTORING: no SINGLE_USER there, DROP alone works.</summary>
    private string DropIfExists() => $"""
        IF DB_ID(N'{DatabaseName}') IS NOT NULL
        BEGIN
            IF DATABASEPROPERTYEX(N'{DatabaseName}', 'Status') = 'ONLINE'
                ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
            DROP DATABASE [{DatabaseName}];
        END
        """;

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

    /// <summary>The backup the databases of a process are restored from, and what was said about it.</summary>
    /// <param name="fileSuffix">Added to the file name, so that two stores of one process keep two files.</param>
    public sealed class TemplateStore(string fileSuffix)
    {
        private readonly ConcurrentQueue<string> _notes = new();
        private DatabaseTemplate? _template;
        private int _restored;

        /// <summary>How many databases were restored.</summary>
        public int Restored => Volatile.Read(ref _restored);

        /// <summary>Why a database was built in full although a backup was wanted.</summary>
        public IReadOnlyCollection<string> Notes => _notes;

        internal string FileSuffix { get; } = fileSuffix;

        /// <summary>Копія першої бази; <c>null</c> — ще немає або зняти не вдалося.</summary>
        internal DatabaseTemplate? Template
        {
            get => Volatile.Read(ref _template);
            set => Volatile.Write(ref _template, value);
        }

        /// <summary>For the tests of the fixture: the backup file is gone.</summary>
        public void LoseFile() => Template = Template! with { BackupPath = Template!.BackupPath + ".missing" };

        internal void Forget(DatabaseTemplate broken) => Interlocked.CompareExchange(ref _template, null, broken);

        internal void CountRestored() => Interlocked.Increment(ref _restored);

        internal void Say(string note)
        {
            _notes.Enqueue(note);
            Console.WriteLine("Test database: " + note);
        }
    }

    internal sealed record TemplateFile(string LogicalName, string PhysicalName);

    internal sealed record DatabaseTemplate(
        string ServerConnection, string DatabaseName, string BackupPath, string Mark, IReadOnlyList<TemplateFile> Files);

    private sealed class ForeignBackupException(string message) : Exception(message);
}
