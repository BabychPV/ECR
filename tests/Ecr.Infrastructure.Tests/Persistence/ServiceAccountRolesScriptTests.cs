using System.Security.Cryptography;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// D-602: скрипт ролей, який MSI виконує на кожній установці й оновленні (<see cref="ServiceAccountGrants.MsiRolesScript"/>,
/// файл <c>installer/Ecr.Installer/DbRoles/ecr-db-roles.sql</c>), — на справжній схемі ECR і справжній «старій» базі.
/// Виконується так само, як його виконує <c>Invoke-EcrDbRoles.ps1</c>: один пакет із параметрами <c>@ServiceAccount</c> і
/// <c>@LegacyDatabase</c>.
/// </summary>
/// <remarks>
/// Що ловить: другий прогін змінює щось (не ідемпотентно) — червоне; роль старої бази може писати або читати поза чотирма
/// таблицями — червоне; той, хто встановлює, без потрібного права — скрипт мусить упасти з НАЗВОЮ права і нічого не
/// змінити. Достатність прав ролі <c>ecr_service</c> для застосунку доводить <c>ServiceAccountLeastPrivilegeTests</c>: його
/// користувач служби отримує права саме через цю роль.
/// ⚠ Обліковий запис служби тут — SQL-логін з випадковим паролем (контейнер CI не знає Windows-облікових записів); гілку
/// <c>CREATE LOGIN … FROM WINDOWS</c> проходить <c>msi-install (windows)</c> (справжній msiexec на LocalDB).
/// </remarks>
public sealed class ServiceAccountRolesScriptTests(ServiceAccountRolesScriptTests.Database database)
    : IClassFixture<ServiceAccountRolesScriptTests.Database>
{
    private static readonly string[] Writes =
    [
        "INSERT INTO {0} DEFAULT VALUES;",
        "UPDATE {0} SET Value = Value;",
        "DELETE FROM {0};",
    ];

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Другий_прогін_не_змінює_нічого_а_ролі_мають_рівно_перелік_прав()
    {
        var login = await database.CreateLoginAsync();
        var legacy = await database.CreateLegacyDatabaseAsync(ServiceAccountGrants.LegacyTables);

        var first = await database.RunAsync(login, legacy);
        var second = await database.RunAsync(login, legacy);

        Assert.True(first.Changes > 0, string.Join("\n", first.Messages));
        Assert.Equal(0, second.Changes);
        Assert.Contains(second.Messages, m => m.Contains("changes = 0", StringComparison.Ordinal));

        var expected = ServiceAccountGrants.ServiceRoleGrants()
            .Select(p => $"{p.Class}:{p.Name}:{p.Permission}:{(p.Deny ? "D" : "G")}").Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, await database.RolePermissionsAsync(database.DatabaseName, ServiceAccountGrants.ServiceRole));
        Assert.Equal(ServiceAccountGrants.Roles.Order(StringComparer.Ordinal), await database.RoleMembershipsAsync(database.DatabaseName, ServiceAccountGrants.ServiceRole));
        Assert.True(await database.IsMemberAsync(database.DatabaseName, ServiceAccountGrants.ServiceRole, login));

        Assert.Equal(
            ServiceAccountGrants.LegacyTables.Select(t => $"OBJECT:{t}:SELECT:G").Order(StringComparer.Ordinal),
            await database.RolePermissionsAsync(legacy, ServiceAccountGrants.LegacyReaderRole));
        Assert.True(await database.IsMemberAsync(legacy, ServiceAccountGrants.LegacyReaderRole, login));
    }

    /// <remarks>
    /// Стара база вже «зіпсована»: роль має INSERT і членство в <c>db_datawriter</c>. Скрипт знімає зайве (роль = рівно
    /// SELECT на чотири таблиці), і служба не пише жодного рядка — 0 із 12 спроб запису, і не читає іншу таблицю.
    /// Мутація: прибрати з блоку ролі зняття зайвих прав/членств — запис проходить, тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Роль_старої_бази_лише_читає_чотири_таблиці_і_зайві_права_знімаються()
    {
        var login = await database.CreateLoginAsync();
        var legacy = await database.CreateLegacyDatabaseAsync(ServiceAccountGrants.LegacyTables);
        await database.ExecAsync(legacy, $"""
            CREATE ROLE [{ServiceAccountGrants.LegacyReaderRole}];
            GRANT INSERT ON OBJECT::dbo.AF_FlaringsContinuous TO [{ServiceAccountGrants.LegacyReaderRole}];
            GRANT SELECT ON OBJECT::dbo.Other TO [{ServiceAccountGrants.LegacyReaderRole}];
            ALTER ROLE db_datawriter ADD MEMBER [{ServiceAccountGrants.LegacyReaderRole}];
            """);

        var run = await database.RunAsync(login, legacy);

        Assert.Contains(run.Messages, m => m.Contains("extra permission revoked", StringComparison.Ordinal));
        Assert.Empty(await database.RoleMembershipsAsync(legacy, ServiceAccountGrants.LegacyReaderRole));
        var writes = 0;
        foreach (var table in ServiceAccountGrants.LegacyTables)
        {
            Assert.Equal(0, await database.AsUserScalarAsync(legacy, login, $"SELECT COUNT(*) FROM {table};"));
            foreach (var write in Writes)
            {
                writes += await database.AsUserTryAsync(legacy, login, string.Format(System.Globalization.CultureInfo.InvariantCulture, write, table)) ? 1 : 0;
            }
        }

        Assert.Equal(0, writes);
        Assert.False(await database.AsUserTryAsync(legacy, login, "SELECT COUNT(*) FROM dbo.Other;"));
        Assert.Equal(0, await database.AdminScalarAsync(legacy, "SELECT (SELECT COUNT(*) FROM dbo.AF_FlaringsContinuous) + (SELECT COUNT(*) FROM dbo.Other);"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Немає_старої_бази_чи_таблиці_крок_пропускається_з_повідомленням()
    {
        var login = await database.CreateLoginAsync();

        var missing = await database.RunAsync(login, database.DatabaseName + "_absent");
        Assert.Contains(missing.Messages, m => m.Contains("not found on this server", StringComparison.Ordinal));

        var partial = await database.CreateLegacyDatabaseAsync(ServiceAccountGrants.LegacyTables.Take(3));
        var run = await database.RunAsync(login, partial);
        Assert.Contains(run.Messages, m => m.Contains($"has no TABLE {ServiceAccountGrants.LegacyTables[3]} - skipped", StringComparison.Ordinal));
        Assert.Equal(
            ServiceAccountGrants.LegacyTables.Take(3).Select(t => $"OBJECT:{t}:SELECT:G").Order(StringComparer.Ordinal),
            await database.RolePermissionsAsync(partial, ServiceAccountGrants.LegacyReaderRole));
    }

    /// <remarks>Мутація: прибрати перевірку <c>IS_MEMBER(N'db_owner')</c> з блоку ролі — помилки з назвою права немає.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Без_db_owner_у_того_хто_встановлює_помилка_називає_право_і_нічого_не_змінено()
    {
        var installer = await database.CreateLoginAsync();
        await database.ExecAsync(database.DatabaseName, $"CREATE USER [{installer}] FOR LOGIN [{installer}];");
        var account = await database.CreateLoginAsync();
        var legacy = await database.CreateLegacyDatabaseAsync(ServiceAccountGrants.LegacyTables);

        var error = await Assert.ThrowsAsync<SqlException>(() => database.RunAsync(account, legacy, asLogin: installer));

        Assert.Contains("is not db_owner", error.Message, StringComparison.Ordinal);
        Assert.Contains(database.DatabaseName, error.Message, StringComparison.Ordinal);
        Assert.False(await database.IsMemberAsync(database.DatabaseName, ServiceAccountGrants.ServiceRole, account));
        Assert.Equal(0, await database.AdminScalarAsync(legacy, $"SELECT COUNT(*) FROM sys.database_principals WHERE name = N'{ServiceAccountGrants.LegacyReaderRole}';"));
    }

    /// <remarks>Мутація: прибрати перевірку <c>ALTER ANY LOGIN</c> — падає сам <c>CREATE LOGIN</c>, уже після змін у базах.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Немає_логіну_служби_і_права_ALTER_ANY_LOGIN_помилка_до_будь_яких_змін()
    {
        var installer = await database.CreateLoginAsync();
        var legacy = await database.CreateLegacyDatabaseAsync(ServiceAccountGrants.LegacyTables);
        foreach (var db in new[] { database.DatabaseName, legacy })
        {
            await database.ExecAsync(db, $"CREATE USER [{installer}] FOR LOGIN [{installer}]; ALTER ROLE db_owner ADD MEMBER [{installer}];");
        }

        var error = await Assert.ThrowsAsync<SqlException>(() => database.RunAsync("ECRTEST\\absent_" + Guid.NewGuid().ToString("N")[..8], legacy, asLogin: installer));

        Assert.Contains("lacks ALTER ANY LOGIN", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, await database.AdminScalarAsync(legacy, $"SELECT COUNT(*) FROM sys.database_principals WHERE name = N'{ServiceAccountGrants.LegacyReaderRole}';"));
    }

    /// <remarks>
    /// Живий випадок 14.12: у старій базі вже є користувач служби (інше ім'я, той самий SID) з чотирма прямими
    /// <c>SELECT</c>, виданими вручну. Скрипт знаходить його за SID (не створює другого), додає в роль, прямі права не
    /// чіпає; другий прогін — 0 змін.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Наявний_користувач_із_прямими_SELECT_стає_членом_ролі_без_дублів_і_помилок()
    {
        var login = await database.CreateLoginAsync();
        var legacy = await database.CreateLegacyDatabaseAsync(ServiceAccountGrants.LegacyTables);
        var user = "manual_" + login;
        await database.ExecAsync(legacy, $"CREATE USER [{user}] FOR LOGIN [{login}];"
            + string.Concat(ServiceAccountGrants.LegacyTables.Select(t => $" GRANT SELECT ON OBJECT::{t} TO [{user}];")));

        var first = await database.RunAsync(login, legacy);
        var second = await database.RunAsync(login, legacy);

        Assert.True(await database.IsMemberAsync(legacy, ServiceAccountGrants.LegacyReaderRole, login));
        Assert.Contains(first.Messages, m => m.Contains($"[{user}] added to [{ServiceAccountGrants.LegacyReaderRole}]", StringComparison.Ordinal));
        Assert.Equal(1, await database.AdminScalarAsync(legacy, $"SELECT COUNT(*) FROM sys.database_principals WHERE sid = SUSER_SID(N'{login}');"));
        Assert.Equal(4, await database.AdminScalarAsync(legacy, $"SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID(N'{user}') AND permission_name = N'SELECT';"));
        Assert.Equal(0, second.Changes);
    }

    /// <remarks>
    /// Ім'я довше за sysname: <c>QUOTENAME</c> повернув би NULL, і <c>CREATE USER</c>/<c>ALTER ROLE</c> мовчки не виконались
    /// би. Скрипт падає з поясненням до будь-яких змін. Мутація: прибрати перевірку довжини — помилки немає, тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Ім_я_облікового_запису_довше_128_помилка_до_змін()
    {
        var legacy = await database.CreateLegacyDatabaseAsync(ServiceAccountGrants.LegacyTables);

        var error = await Assert.ThrowsAsync<SqlException>(() => database.RunAsync("ECRTEST\\" + new string('x', 130), legacy));

        Assert.Contains("longer than 128 characters", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, await database.AdminScalarAsync(legacy, $"SELECT COUNT(*) FROM sys.database_principals WHERE name = N'{ServiceAccountGrants.LegacyReaderRole}';"));
    }

    /// <remarks>
    /// Атомарність (огляд #1199): обидві ролі вже мають зайві права й членства, а останній GRANT прогону (у старій базі,
    /// після того як зайве в ОБОХ базах уже відкликано) падає — штучно, тригером DDL. Скрипт мусить упасти й лишити все як
    /// до запуску: зайве не відкликане, користувача служби не створено. Мутація: прибрати BEGIN TRANSACTION/COMMIT із
    /// кроку змін — відкликання вже зафіксоване, тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Збій_пізнього_GRANT_відкочує_весь_прогін_ролі_як_до_запуску()
    {
        var login = await database.CreateLoginAsync();
        var legacy = await database.CreateLegacyDatabaseAsync(ServiceAccountGrants.LegacyTables);
        var service = ServiceAccountGrants.ServiceRole;
        var reader = ServiceAccountGrants.LegacyReaderRole;
        await database.ExecAsync(database.DatabaseName, $"""
            IF DATABASE_PRINCIPAL_ID(N'{service}') IS NULL CREATE ROLE [{service}];
            GRANT SELECT ON SCHEMA::dbo TO [{service}];
            ALTER ROLE db_ddladmin ADD MEMBER [{service}];
            """);
        await database.ExecAsync(legacy, $"""
            CREATE ROLE [{reader}];
            GRANT SELECT ON OBJECT::dbo.Other TO [{reader}];
            ALTER ROLE db_datawriter ADD MEMBER [{reader}];
            """);
        await database.ExecAsync(legacy, $"""
            CREATE TRIGGER ecr_test_fail_late_grant ON DATABASE FOR GRANT_DATABASE AS
            IF EVENTDATA().value('(/EVENT_INSTANCE/ObjectName)[1]', 'sysname') = N'{ServiceAccountGrants.LegacyTables[^1][4..]}'
                THROW 50999, N'injected late GRANT failure', 1;
            """);
        try
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => database.RunAsync(login, legacy));

            Assert.Contains("injected late GRANT failure", error.Message, StringComparison.Ordinal);
            Assert.Contains($"SCHEMA:dbo:SELECT:G", await database.RolePermissionsAsync(database.DatabaseName, service));
            Assert.Contains("db_ddladmin", await database.RoleMembershipsAsync(database.DatabaseName, service));
            Assert.Equal(["OBJECT:dbo.Other:SELECT:G"], await database.RolePermissionsAsync(legacy, reader));
            Assert.Equal(["db_datawriter"], await database.RoleMembershipsAsync(legacy, reader));
            foreach (var db in new[] { database.DatabaseName, legacy })
            {
                Assert.Equal(0, await database.AdminScalarAsync(db, $"SELECT COUNT(*) FROM sys.database_principals WHERE sid = SUSER_SID(N'{login}');"));
            }
        }
        finally
        {
            await database.ExecAsync(legacy, "DROP TRIGGER ecr_test_fail_late_grant ON DATABASE;");
            await database.ExecAsync(database.DatabaseName, $"REVOKE SELECT ON SCHEMA::dbo FROM [{service}]; ALTER ROLE db_ddladmin DROP MEMBER [{service}];");
        }
    }

    /// <remarks>
    /// Користувач служби вже має права понад роль (член <c>db_owner</c>, прямий GRANT). Скрипт лише попереджає в журналі і
    /// нічого з цього не знімає; другий прогін — 0 змін. Мутація: прибрати блок попереджень — рядка WARNING немає, червоне.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Права_користувача_служби_понад_роль_попередження_без_змін()
    {
        var login = await database.CreateLoginAsync();
        var user = "direct_" + login;
        await database.ExecAsync(database.DatabaseName, $"""
            CREATE USER [{user}] FOR LOGIN [{login}];
            ALTER ROLE db_owner ADD MEMBER [{user}];
            GRANT SELECT ON SCHEMA::dbo TO [{user}];
            """);

        var first = await database.RunAsync(login, null);
        var second = await database.RunAsync(login, null);

        Assert.Contains(first.Messages, m => m.Contains($"WARNING: [{user}]", StringComparison.Ordinal)
            && m.Contains("is also a member of [db_owner]", StringComparison.Ordinal));
        Assert.Contains(first.Messages, m => m.Contains($"WARNING: [{user}]", StringComparison.Ordinal)
            && m.Contains("has direct permissions", StringComparison.Ordinal) && m.Contains("SELECT ON SCHEMA::[dbo]", StringComparison.Ordinal));
        Assert.DoesNotContain(first.Messages, m => m.Contains("WARNING", StringComparison.Ordinal) && m.Contains("CONNECT", StringComparison.Ordinal));
        Assert.True(await database.IsMemberAsync(database.DatabaseName, "db_owner", login));
        Assert.Equal(1, await database.AdminScalarAsync(database.DatabaseName,
            $"SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID(N'{user}') AND class = 3 AND permission_name = N'SELECT';"));
        Assert.True(await database.IsMemberAsync(database.DatabaseName, ServiceAccountGrants.ServiceRole, login));
        Assert.Equal(0, second.Changes);
    }

    /// <summary>Власна база зі схемою ECR, «старі» бази й логіни тесту — прибираються наприкінці класу.</summary>
    public sealed class Database : IAsyncLifetime
    {
        private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_dbroles");
        private readonly List<string> _databases = [];
        private readonly List<string> _logins = [];

        /// <summary>База ECR Web.</summary>
        public string DatabaseName => _sql.DatabaseName;

        /// <inheritdoc />
        public Task InitializeAsync() => _sql.InitializeAsync();

        /// <summary>SQL-логін із випадковим паролем (лише для цього прогону).</summary>
        public async Task<string> CreateLoginAsync()
        {
            var name = "ecr_dbroles_" + Guid.NewGuid().ToString("N")[..10];
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "a!A1";
            await ExecAsync("master", $"CREATE LOGIN [{name}] WITH PASSWORD = N'{password}', CHECK_POLICY = OFF;");
            _logins.Add(name);
            return name;
        }

        /// <summary>«Стара» база з заданими таблицями AF_* і зайвою <c>dbo.Other</c>.</summary>
        public async Task<string> CreateLegacyDatabaseAsync(IEnumerable<string> tables)
        {
            var name = $"{_sql.DatabaseName}_lg{_databases.Count}";
            await ExecAsync("master", $"CREATE DATABASE [{name}]{TestDatabaseFiles.Clause(name)};");
            _databases.Add(name);
            foreach (var table in tables.Append("dbo.Other"))
            {
                await ExecAsync(name, $"CREATE TABLE {table} (Id int IDENTITY PRIMARY KEY, Value int NULL);");
            }

            return name;
        }

        /// <summary>Скрипт ролей із файлу генератора — як його виконує MSI. <paramref name="asLogin"/> — від імені іншого логіну.</summary>
        public async Task<(int Changes, List<string> Messages)> RunAsync(string? serviceAccount, string? legacyDatabase, string? asLogin = null)
        {
            var messages = new List<string>();
            await using var connection = new SqlConnection(new SqlConnectionStringBuilder(_sql.ConnectionString) { Pooling = false }.ConnectionString);
            connection.InfoMessage += (_, e) => messages.AddRange(e.Errors.Cast<SqlError>().Select(x => x.Message));
            await connection.OpenAsync();
            if (asLogin is not null)
            {
                await using var impersonate = connection.CreateCommand();
                impersonate.CommandText = $"EXECUTE AS LOGIN = N'{asLogin}';";
                await impersonate.ExecuteNonQueryAsync();
            }

            await using var command = connection.CreateCommand();
            command.CommandText = ServiceAccountGrants.MsiRolesScript();
            command.Parameters.Add("@ServiceAccount", System.Data.SqlDbType.NVarChar, 256).Value = (object?)serviceAccount ?? DBNull.Value;
            command.Parameters.Add("@LegacyDatabase", System.Data.SqlDbType.NVarChar, 128).Value = (object?)legacyDatabase ?? DBNull.Value;
            var changes = (int)(await command.ExecuteScalarAsync())!;
            return (changes, messages);
        }

        /// <summary>Права ролі як «клас:ім'я:право:стан», за абеткою.</summary>
        public async Task<List<string>> RolePermissionsAsync(string db, string role)
            => await ListAsync(db, $"""
                SELECT CONCAT(CASE p.class WHEN 1 THEN N'OBJECT' WHEN 3 THEN N'SCHEMA' WHEN 6 THEN N'TYPE' ELSE N'OTHER' END, N':',
                    CASE p.class WHEN 1 THEN OBJECT_SCHEMA_NAME(p.major_id) + N'.' + OBJECT_NAME(p.major_id) WHEN 3 THEN SCHEMA_NAME(p.major_id)
                        WHEN 6 THEN (SELECT SCHEMA_NAME(t.schema_id) + N'.' + t.name FROM sys.types t WHERE t.user_type_id = p.major_id) END,
                    N':', p.permission_name COLLATE DATABASE_DEFAULT, N':', p.state COLLATE DATABASE_DEFAULT)
                FROM sys.database_permissions p WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'{role}');
                """);

        /// <summary>Ролі, членом яких є <paramref name="role"/>, за абеткою.</summary>
        public async Task<List<string>> RoleMembershipsAsync(string db, string role)
            => await ListAsync(db, $"""
                SELECT r.name FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
                WHERE m.member_principal_id = DATABASE_PRINCIPAL_ID(N'{role}');
                """);

        /// <summary>Користувач логіну <paramref name="login"/> — член ролі.</summary>
        public async Task<bool> IsMemberAsync(string db, string role, string login)
            => await AdminScalarAsync(db, $"""
                SELECT COUNT(*) FROM sys.database_role_members m JOIN sys.database_principals u ON u.principal_id = m.member_principal_id
                WHERE m.role_principal_id = DATABASE_PRINCIPAL_ID(N'{role}') AND u.sid = SUSER_SID(N'{login}');
                """) == 1;

        /// <summary>Скаляр від імені користувача логіну в базі (EXECUTE AS USER).</summary>
        public async Task<int> AsUserScalarAsync(string db, string login, string query)
            => await AdminScalarAsync(db, $"EXECUTE AS USER = N'{login}'; {query} REVERT;");

        /// <summary>Чи вдалась команда від імені користувача логіну.</summary>
        public async Task<bool> AsUserTryAsync(string db, string login, string command)
        {
            try
            {
                await ExecAsync(db, $"EXECUTE AS USER = N'{login}'; {command} REVERT;");
                return true;
            }
            catch (SqlException)
            {
                return false;
            }
        }

        /// <summary>Скаляр від імені власника.</summary>
        public async Task<int> AdminScalarAsync(string db, string query)
        {
            await using var connection = await OpenAsync(db);
            await using var command = connection.CreateCommand();
            command.CommandText = query;
            return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Команда від імені власника.</summary>
        public async Task ExecAsync(string db, string sql)
        {
            await using var connection = await OpenAsync(db);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        /// <inheritdoc />
        public async Task DisposeAsync()
        {
            await _sql.DisposeAsync();
            var drop = new List<string>(_databases) { _sql.DatabaseName };
            foreach (var db in drop)
            {
                await ExecAsync("master", $"IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END");
            }

            foreach (var login in _logins)
            {
                await ExecAsync("master", $"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}];");
            }
        }

        private async Task<List<string>> ListAsync(string db, string query)
        {
            await using var connection = await OpenAsync(db);
            await using var command = connection.CreateCommand();
            command.CommandText = query;
            var list = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                list.Add(reader.GetString(0));
            }

            list.Sort(StringComparer.Ordinal);
            return list;
        }

        private async Task<SqlConnection> OpenAsync(string db)
        {
            var connection = new SqlConnection(new SqlConnectionStringBuilder(_sql.ConnectionString) { InitialCatalog = db, Pooling = false }.ConnectionString);
            await connection.OpenAsync();
            return connection;
        }
    }
}
