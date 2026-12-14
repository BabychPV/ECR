using System.Text;

namespace Ecr.TestKit;

/// <summary>
/// D-602: іменовані ролі БД, які MSI створює й наповнює на КОЖНІЙ установці й оновленні (від імені того, хто встановлює,
/// Windows-автентифікація). Скрипт генерується з того самого переліку, що й скрипт DBA в інструкціях, і лежить у
/// <c>installer/Ecr.Installer/DbRoles/ecr-db-roles.sql</c>; сторож <c>ServiceAccountGrantsRunbookTests</c> звіряє файл.
/// </summary>
public static partial class ServiceAccountGrants
{
    /// <summary>Роль служби в базі ECR Web: рівно права переліку, а обліковий запис служби — її член.</summary>
    public const string ServiceRole = "ecr_service";

    /// <summary>Роль лише читання в базі старої системи (типово <c>ECR</c>): <c>SELECT</c> на <see cref="LegacyTables"/>.</summary>
    public const string LegacyReaderRole = "ecr_legacy_reader";

    /// <summary>Типова база старої системи (властивість MSI <c>LEGACY_DB</c>).</summary>
    public const string DefaultLegacyDatabase = "ECR";

    /// <summary>Таблиці старої системи, які читають суб'єкти розрахунку факелів (інструкція встановлення §2.9).</summary>
    public static readonly IReadOnlyList<string> LegacyTables =
        ["dbo.AF_FlaringsIntermittent_SG", "dbo.AF_FlaringsIntermittent_FG", "dbo.AF_FlaringsContinuous", "dbo.AF_Air_HSE_Thermaloxidizer"];

    private static readonly string[] DeniedWrites = ["INSERT", "UPDATE", "DELETE"];

    /// <summary>Шлях згенерованого скрипту ролей у репозиторії (від кореня).</summary>
    public const string RolesScriptPath = "installer/Ecr.Installer/DbRoles/ecr-db-roles.sql";

    /// <summary>Одне право ролі: вид об'єкта (для повідомлень і заглушок CI), клас securable, ім'я, право, стан.</summary>
    /// <param name="Kind">SEQUENCE, TYPE, PROCEDURE, FUNCTION, TVF, SCHEMA, TABLE.</param>
    /// <param name="Class">OBJECT, TYPE або SCHEMA.</param>
    /// <param name="Name">Ім'я з схемою (для SCHEMA — лише схема).</param>
    /// <param name="Permission">Право (UPDATE, EXECUTE, SELECT, INSERT, DELETE).</param>
    /// <param name="Deny">DENY замість GRANT.</param>
    public sealed record RoleGrant(string Kind, string Class, string Name, string Permission, bool Deny = false);

    /// <summary>Права ролі <see cref="ServiceRole"/> — ті самі, що <see cref="Script"/> видає користувачу.</summary>
    public static IReadOnlyList<RoleGrant> ServiceRoleGrants()
    {
        var list = new List<RoleGrant>();
        list.AddRange(Sequences.Select(s => new RoleGrant("SEQUENCE", "OBJECT", s, "UPDATE")));
        list.AddRange(TableTypes.Select(t => new RoleGrant("TYPE", "TYPE", t, "EXECUTE")));
        list.AddRange(Procedures.Select(p => new RoleGrant("PROCEDURE", "OBJECT", p, "EXECUTE")));
        list.AddRange(Functions.Select(f => new RoleGrant("FUNCTION", "OBJECT", f, "EXECUTE")));
        list.AddRange(TableFunctions.Select(f => new RoleGrant("TVF", "OBJECT", f, "SELECT")));
        foreach (var schema in DeniedWriteSchemas)
        {
            list.AddRange(DeniedWrites.Select(p => new RoleGrant("SCHEMA", "SCHEMA", schema, p, Deny: true)));
        }

        return list;
    }

    /// <summary>Права ролі <see cref="LegacyReaderRole"/>: лише <c>SELECT</c> на <see cref="LegacyTables"/>.</summary>
    public static IReadOnlyList<RoleGrant> LegacyReaderGrants()
        => LegacyTables.Select(t => new RoleGrant("TABLE", "OBJECT", t, "SELECT")).ToList();

    /// <summary>
    /// Ідемпотентний скрипт ролей для MSI — один пакет T-SQL із параметрами <c>@ServiceAccount nvarchar(256)</c> (логін
    /// служби, NULL — лише ролі) і <c>@LegacyDatabase sysname</c> (NULL або немає бази — крок пропускається з повідомленням).
    /// Виконується в базі ECR Web. Спершу ВСІ перевірки (права того, хто встановлює; об'єкти схеми), потім зміни — ОДНІЄЮ транзакцією на обидві бази; другий
    /// прогін — 0 змін (результат — <c>SELECT @Changes</c>). Зайві права й членства ролей знімаються: роль = рівно перелік.
    /// </summary>
    /// <returns>Текст файлу <see cref="RolesScriptPath"/>, рядки через <c>\n</c>.</returns>
    public static string MsiRolesScript()
    {
        var service = RoleBlock(ServiceRole, Roles, ServiceRoleGrants(), optional: false);
        var legacy = RoleBlock(LegacyReaderRole, [], LegacyReaderGrants(), optional: true);
        var lines = new List<string>
        {
            "-- GENERATED from tests/Ecr.TestKit/ServiceAccountGrants.cs (D-602) - do not edit; regenerate:",
            "--    powershell -File tools/gen-install-docs.ps1   (guard: ServiceAccountGrantsRunbookTests)",
            $"-- Run by the MSI (DbRoles/Invoke-EcrDbRoles.ps1) in the ECR Web database as the installing user (Windows auth),",
            "-- as ONE batch with parameters @ServiceAccount nvarchar(256) (service login, NULL = roles only) and",
            $"-- @LegacyDatabase sysname (legacy database, default {DefaultLegacyDatabase}; NULL or missing = step skipped).",
            "-- Idempotent: all checks first, then changes; a second run reports Changes = 0.",
            "SET NOCOUNT ON;",
            "SET XACT_ABORT ON;",
            "DECLARE @Changes int = 0, @msg nvarchar(2048), @sql nvarchar(max), @legacyProc nvarchar(400);",
            "DECLARE @params nvarchar(200) = N'@ServiceAccount nvarchar(256), @CheckOnly bit, @Changes int OUTPUT';",
            $"DECLARE @service nvarchar(max) = N'{Escape(service)}';",
            $"DECLARE @legacy nvarchar(max) = N'{Escape(legacy)}';",
            "IF @ServiceAccount = N'' SET @ServiceAccount = NULL;",
            "IF @LegacyDatabase = N'' SET @LegacyDatabase = NULL;",
            "IF LEN(@ServiceAccount) > 128 OR LEN(@LegacyDatabase) > 128",
            "BEGIN",
            "    SET @msg = CONCAT(N'ECR-DB-ROLES: service account or legacy database name is longer than 128 characters (sysname): ',",
            "        LEFT(@ServiceAccount, 140), N' / ', LEFT(@LegacyDatabase, 140), N'.');",
            "    THROW 50006, @msg, 1;",
            "END;",
            "-- 1. Checks only: rights of the installing user and schema objects, nothing changes yet.",
            "EXEC sys.sp_executesql @service, @params, @ServiceAccount, 1, @Changes OUTPUT;",
            "IF @LegacyDatabase IS NULL",
            $"    PRINT N'ECR-DB-ROLES: no legacy database given - role {LegacyReaderRole} skipped.';",
            "ELSE IF DB_ID(@LegacyDatabase) IS NULL",
            "BEGIN",
            $"    PRINT CONCAT(N'ECR-DB-ROLES: legacy database ', QUOTENAME(@LegacyDatabase), N' not found on this server - role {LegacyReaderRole} skipped.');",
            "    SET @LegacyDatabase = NULL;",
            "END",
            "ELSE IF HAS_DBACCESS(@LegacyDatabase) = 0",
            "BEGIN",
            "    SET @msg = CONCAT(N'ECR-DB-ROLES: login ', QUOTENAME(SUSER_SNAME()), N' cannot access legacy database ', QUOTENAME(@LegacyDatabase),",
            "        N' - the installing user needs db_owner there (or sysadmin).');",
            "    THROW 50004, @msg, 1;",
            "END;",
            "IF @LegacyDatabase IS NOT NULL",
            "BEGIN",
            "    SET @legacyProc = QUOTENAME(@LegacyDatabase) + N'.sys.sp_executesql';",
            "    EXEC @legacyProc @legacy, @params, @ServiceAccount, 1, @Changes OUTPUT;",
            "END;",
            "IF @ServiceAccount IS NOT NULL AND SUSER_ID(@ServiceAccount) IS NULL AND HAS_PERMS_BY_NAME(NULL, NULL, N'ALTER ANY LOGIN') = 0",
            "BEGIN",
            "    SET @msg = CONCAT(N'ECR-DB-ROLES: SQL Server has no login ', QUOTENAME(@ServiceAccount), N' and login ', QUOTENAME(SUSER_SNAME()),",
            "        N' lacks ALTER ANY LOGIN (securityadmin) to create it - ask the DBA to create the login or to grant ALTER ANY LOGIN.');",
            "    THROW 50005, @msg, 1;",
            "END;",
            "-- 2. Changes: ONE transaction (XACT_ABORT ON) over both databases - a failure anywhere (e.g. a late GRANT after",
            "--    extra rights were revoked) rolls everything back, so no role is left with half-applied rights.",
            "BEGIN TRY",
            "    BEGIN TRANSACTION;",
            "    IF @ServiceAccount IS NOT NULL AND SUSER_ID(@ServiceAccount) IS NULL",
            "    BEGIN",
            "        SET @sql = N'CREATE LOGIN ' + QUOTENAME(@ServiceAccount) + N' FROM WINDOWS;';",
            "        EXEC (@sql);",
            "        SET @Changes += 1;",
            "        PRINT CONCAT(N'ECR-DB-ROLES: login ', QUOTENAME(@ServiceAccount), N' created (Windows).');",
            "    END;",
            "    EXEC sys.sp_executesql @service, @params, @ServiceAccount, 0, @Changes OUTPUT;",
            "    IF @LegacyDatabase IS NOT NULL",
            "        EXEC @legacyProc @legacy, @params, @ServiceAccount, 0, @Changes OUTPUT;",
            "    COMMIT TRANSACTION;",
            "END TRY",
            "BEGIN CATCH",
            "    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;",
            "    PRINT N'ECR-DB-ROLES: failed - every change of this run is rolled back, roles are as before the run.';",
            "    THROW;",
            "END CATCH;",
            "IF @ServiceAccount IS NOT NULL AND IS_SRVROLEMEMBER(N'sysadmin', @ServiceAccount) = 1",
            "    PRINT CONCAT(N'ECR-DB-ROLES: WARNING: login ', QUOTENAME(@ServiceAccount),",
            "        N' is sysadmin - it has every right regardless of the roles; not changed, remove it by hand if not needed.');",
            "IF @ServiceAccount IS NULL",
            "    PRINT N'ECR-DB-ROLES: no service account given - roles ensured, no member added.';",
            "PRINT CONCAT(N'ECR-DB-ROLES: done, changes = ', @Changes, N'.');",
            "SELECT @Changes AS Changes;",
        };
        return string.Join("\n", lines) + "\n";
    }

    /// <summary>Блок однієї ролі для <c>[база].sys.sp_executesql</c> (параметри <c>@ServiceAccount</c>, <c>@CheckOnly</c>, <c>@Changes OUTPUT</c>).</summary>
    private static string RoleBlock(string role, IReadOnlyList<string> fixedRoles, IReadOnlyList<RoleGrant> permissions, bool optional)
    {
        var b = new StringBuilder();
        void L(string line) => b.Append(line).Append('\n');

        L("SET NOCOUNT ON;");
        L($"DECLARE @role sysname = N'{role}', @rid int, @user sysname, @n sysname, @perm nvarchar(60), @cls nvarchar(10), @name nvarchar(256),");
        L("    @state char(1), @major int, @minor int, @class tinyint, @target nvarchar(600), @missing nvarchar(max), @extra nvarchar(max), @msg nvarchar(2048), @sql nvarchar(max);");
        L("IF ISNULL(IS_MEMBER(N'db_owner'), 0) = 0");
        L("BEGIN");
        L("    SET @msg = CONCAT(N'ECR-DB-ROLES: login ', QUOTENAME(SUSER_SNAME()), N' is not db_owner in database ', QUOTENAME(DB_NAME()),");
        L("        N' - the installing user needs db_owner there (or sysadmin) to create role ', QUOTENAME(@role), N' and grant it.');");
        L("    THROW 50001, @msg, 1;");
        L("END;");
        L("DECLARE @want TABLE (cls nvarchar(10) NOT NULL, name nvarchar(256) NOT NULL, perm nvarchar(60) NOT NULL, state char(1) NOT NULL, kind nvarchar(20) NOT NULL, major int NULL);");
        L("INSERT @want (kind, cls, name, perm, state) VALUES");
        L(string.Join(",\n", permissions.Select(p => $"    (N'{p.Kind}', N'{p.Class}', N'{p.Name}', N'{p.Permission}', '{(p.Deny ? "D" : "G")}')")) + ";");
        L("UPDATE @want SET major = CASE cls WHEN N'OBJECT' THEN OBJECT_ID(name) WHEN N'TYPE' THEN TYPE_ID(name) ELSE SCHEMA_ID(name) END;");
        L("SELECT @missing = CONCAT(@missing, N' ', kind, N' ', name) FROM @want WHERE major IS NULL;");
        if (optional)
        {
            L("IF @missing IS NOT NULL AND @CheckOnly = 0");
            L("    PRINT CONCAT(N'ECR-DB-ROLES: database ', QUOTENAME(DB_NAME()), N' has no', @missing, N' - skipped for role ', QUOTENAME(@role), N'.');");
            L("DELETE @want WHERE major IS NULL;");
        }
        else
        {
            L("IF @missing IS NOT NULL");
            L("BEGIN");
            L("    SET @msg = CONCAT(N'ECR-DB-ROLES: database ', QUOTENAME(DB_NAME()), N' has no', @missing,");
            L("        N' - the schema is not deployed (deploy-ecr.ps1 step 2) or is older than this MSI.');");
            L("    THROW 50003, @msg, 1;");
            L("END;");
        }

        L("SET @rid = DATABASE_PRINCIPAL_ID(@role);");
        L("IF @rid IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE principal_id = @rid AND type = 'R')");
        L("BEGIN");
        L("    SET @msg = CONCAT(N'ECR-DB-ROLES: ', QUOTENAME(@role), N' in database ', QUOTENAME(DB_NAME()), N' exists but is not a role.');");
        L("    THROW 50002, @msg, 1;");
        L("END;");
        L("IF @CheckOnly = 1 RETURN;");
        L("IF @rid IS NULL");
        L("BEGIN");
        L("    SET @sql = N'CREATE ROLE ' + QUOTENAME(@role) + N' AUTHORIZATION [dbo];';");
        L("    EXEC (@sql);");
        L("    SET @rid = DATABASE_PRINCIPAL_ID(@role);");
        L("    SET @Changes += 1;");
        L("    PRINT CONCAT(N'ECR-DB-ROLES: role ', QUOTENAME(@role), N' created in ', QUOTENAME(DB_NAME()), N'.');");
        L("END;");
        L("DECLARE @fixed TABLE (name sysname PRIMARY KEY);");
        if (fixedRoles.Count > 0)
        {
            L("INSERT @fixed (name) VALUES " + string.Join(", ", fixedRoles.Select(r => $"(N'{r}')")) + ";");
        }

        // Зайві членства ролі (напр. у db_datawriter для ролі читання) — геть: роль = рівно перелік.
        L("DECLARE extra_member CURSOR LOCAL FAST_FORWARD FOR");
        L("    SELECT r.name FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id = m.role_principal_id");
        L("    WHERE m.member_principal_id = @rid AND r.name NOT IN (SELECT name FROM @fixed);");
        L("OPEN extra_member; FETCH NEXT FROM extra_member INTO @n;");
        L("WHILE @@FETCH_STATUS = 0");
        L("BEGIN");
        L("    SET @sql = N'ALTER ROLE ' + QUOTENAME(@n) + N' DROP MEMBER ' + QUOTENAME(@role) + N';';");
        L("    EXEC (@sql); SET @Changes += 1;");
        L("    PRINT CONCAT(N'ECR-DB-ROLES: ', QUOTENAME(@role), N' removed from extra role ', QUOTENAME(@n), N'.');");
        L("    FETCH NEXT FROM extra_member INTO @n;");
        L("END;");
        L("CLOSE extra_member; DEALLOCATE extra_member;");
        L("DECLARE add_member CURSOR LOCAL FAST_FORWARD FOR");
        L("    SELECT f.name FROM @fixed f WHERE NOT EXISTS (SELECT 1 FROM sys.database_role_members m");
        L("        WHERE m.role_principal_id = DATABASE_PRINCIPAL_ID(f.name) AND m.member_principal_id = @rid);");
        L("OPEN add_member; FETCH NEXT FROM add_member INTO @n;");
        L("WHILE @@FETCH_STATUS = 0");
        L("BEGIN");
        L("    SET @sql = N'ALTER ROLE ' + QUOTENAME(@n) + N' ADD MEMBER ' + QUOTENAME(@role) + N';';");
        L("    EXEC (@sql); SET @Changes += 1;");
        L("    FETCH NEXT FROM add_member INTO @n;");
        L("END;");
        L("CLOSE add_member; DEALLOCATE add_member;");

        // Зайві права ролі (не з переліку, або з GRANT OPTION) — REVOKE, до видачі.
        L("DECLARE extra_perm CURSOR LOCAL FAST_FORWARD FOR");
        L("    SELECT p.class, p.major_id, p.minor_id, p.permission_name, p.state FROM sys.database_permissions p");
        L("    WHERE p.grantee_principal_id = @rid AND NOT EXISTS (SELECT 1 FROM @want w WHERE p.class = CASE w.cls WHEN N'OBJECT' THEN 1 WHEN N'SCHEMA' THEN 3 ELSE 6 END");
        L("        AND p.major_id = w.major AND p.minor_id = 0 AND p.permission_name COLLATE DATABASE_DEFAULT = w.perm AND p.state COLLATE DATABASE_DEFAULT = w.state);");
        L("OPEN extra_perm; FETCH NEXT FROM extra_perm INTO @class, @major, @minor, @perm, @state;");
        L("WHILE @@FETCH_STATUS = 0");
        L("BEGIN");
        L("    SET @target = CASE @class WHEN 0 THEN N''");
        L("        WHEN 1 THEN N' ON OBJECT::' + QUOTENAME(OBJECT_SCHEMA_NAME(@major)) + N'.' + QUOTENAME(OBJECT_NAME(@major))");
        L("            + CASE WHEN @minor > 0 THEN N' (' + QUOTENAME(COL_NAME(@major, @minor)) + N')' ELSE N'' END");
        L("        WHEN 3 THEN N' ON SCHEMA::' + QUOTENAME(SCHEMA_NAME(@major))");
        L("        WHEN 6 THEN (SELECT N' ON TYPE::' + QUOTENAME(SCHEMA_NAME(t.schema_id)) + N'.' + QUOTENAME(t.name) FROM sys.types t WHERE t.user_type_id = @major) END;");
        L("    IF @target IS NULL");
        L("        PRINT CONCAT(N'ECR-DB-ROLES: extra permission ', @perm, N' (class ', @class, N') of ', QUOTENAME(@role), N' left as is - revoke it by hand.');");
        L("    ELSE");
        L("    BEGIN");
        L("        SET @sql = N'REVOKE ' + @perm + @target + N' FROM ' + QUOTENAME(@role) + CASE WHEN @state = 'W' THEN N' CASCADE;' ELSE N';' END;");
        L("        EXEC (@sql); SET @Changes += 1;");
        L("        PRINT CONCAT(N'ECR-DB-ROLES: extra permission revoked: ', @perm, @target, N' from ', QUOTENAME(@role), N'.');");
        L("    END;");
        L("    FETCH NEXT FROM extra_perm INTO @class, @major, @minor, @perm, @state;");
        L("END;");
        L("CLOSE extra_perm; DEALLOCATE extra_perm;");
        L("DECLARE grant_perm CURSOR LOCAL FAST_FORWARD FOR");
        L("    SELECT w.cls, w.name, w.perm, w.state FROM @want w WHERE NOT EXISTS (SELECT 1 FROM sys.database_permissions p");
        L("        WHERE p.grantee_principal_id = @rid AND p.class = CASE w.cls WHEN N'OBJECT' THEN 1 WHEN N'SCHEMA' THEN 3 ELSE 6 END");
        L("        AND p.major_id = w.major AND p.minor_id = 0 AND p.permission_name COLLATE DATABASE_DEFAULT = w.perm AND p.state COLLATE DATABASE_DEFAULT = w.state);");
        L("OPEN grant_perm; FETCH NEXT FROM grant_perm INTO @cls, @name, @perm, @state;");
        L("WHILE @@FETCH_STATUS = 0");
        L("BEGIN");
        L("    SET @sql = CASE @state WHEN 'D' THEN N'DENY ' ELSE N'GRANT ' END + @perm + N' ON ' + @cls + N'::'");
        L("        + CASE WHEN @cls = N'SCHEMA' THEN QUOTENAME(@name) ELSE QUOTENAME(PARSENAME(@name, 2)) + N'.' + QUOTENAME(PARSENAME(@name, 1)) END");
        L("        + N' TO ' + QUOTENAME(@role) + N';';");
        L("    EXEC (@sql); SET @Changes += 1;");
        L("    FETCH NEXT FROM grant_perm INTO @cls, @name, @perm, @state;");
        L("END;");
        L("CLOSE grant_perm; DEALLOCATE grant_perm;");

        // Обліковий запис служби: користувач бази для логіну і членство в ролі.
        L("IF @ServiceAccount IS NOT NULL");
        L("BEGIN");
        L("    SELECT @user = dp.name FROM sys.database_principals dp WHERE dp.sid = SUSER_SID(@ServiceAccount) AND dp.type <> 'R';");
        L("    IF @user IS NULL");
        L("    BEGIN");
        L("        SET @sql = N'CREATE USER ' + QUOTENAME(@ServiceAccount) + N' FOR LOGIN ' + QUOTENAME(@ServiceAccount) + N';';");
        L("        EXEC (@sql); SET @user = @ServiceAccount; SET @Changes += 1;");
        L("        PRINT CONCAT(N'ECR-DB-ROLES: user ', QUOTENAME(@user), N' created in ', QUOTENAME(DB_NAME()), N'.');");
        L("    END;");
        L("    IF @user = N'dbo'");
        L("        PRINT CONCAT(N'ECR-DB-ROLES: ', QUOTENAME(@ServiceAccount), N' owns ', QUOTENAME(DB_NAME()), N' (dbo) - not added to ', QUOTENAME(@role), N'.');");
        L("    ELSE IF NOT EXISTS (SELECT 1 FROM sys.database_role_members WHERE role_principal_id = @rid AND member_principal_id = DATABASE_PRINCIPAL_ID(@user))");
        L("    BEGIN");
        L("        SET @sql = N'ALTER ROLE ' + QUOTENAME(@role) + N' ADD MEMBER ' + QUOTENAME(@user) + N';';");
        L("        EXEC (@sql); SET @Changes += 1;");
        L("        PRINT CONCAT(N'ECR-DB-ROLES: ', QUOTENAME(@user), N' added to ', QUOTENAME(@role), N' in ', QUOTENAME(DB_NAME()), N'.');");
        L("    END;");

        // Права користувача служби понад роль (членства, прямі GRANT) — лише попередження в журнал, нічого не змінюється:
        // їх видав хтось інший, і мовчки знімати їх MSI не має.
        L("    IF @user <> N'dbo'");
        L("    BEGIN");
        L("        SELECT @extra = CONCAT(@extra, N' ', QUOTENAME(r.name)) FROM sys.database_role_members m");
        L("            JOIN sys.database_principals r ON r.principal_id = m.role_principal_id");
        L("            WHERE m.member_principal_id = DATABASE_PRINCIPAL_ID(@user) AND m.role_principal_id <> @rid;");
        L("        IF @extra IS NOT NULL");
        L("            PRINT CONCAT(N'ECR-DB-ROLES: WARNING: ', QUOTENAME(@user), N' in ', QUOTENAME(DB_NAME()), N' is also a member of', @extra,");
        L("                N' beyond role ', QUOTENAME(@role), N' - not changed; remove it by hand if not needed.');");
        L("        SET @extra = NULL;");
        L("        SELECT @extra = CONCAT(@extra, N' ', p.permission_name COLLATE DATABASE_DEFAULT, CASE p.class WHEN 0 THEN N' ON DATABASE'");
        L("            WHEN 1 THEN N' ON ' + QUOTENAME(OBJECT_SCHEMA_NAME(p.major_id)) + N'.' + QUOTENAME(OBJECT_NAME(p.major_id))");
        L("            WHEN 3 THEN N' ON SCHEMA::' + QUOTENAME(SCHEMA_NAME(p.major_id)) ELSE CONCAT(N' (class ', p.class, N')') END, N';')");
        L("            FROM sys.database_permissions p WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(@user) AND p.state IN ('G', 'W')");
        L("            AND NOT (p.class = 0 AND p.permission_name = N'CONNECT');");
        L("        IF @extra IS NOT NULL");
        L("            PRINT CONCAT(N'ECR-DB-ROLES: WARNING: ', QUOTENAME(@user), N' in ', QUOTENAME(DB_NAME()), N' has direct permissions beyond role ',");
        L("                QUOTENAME(@role), N':', @extra, N' - not changed; revoke them by hand if not needed.');");
        L("    END;");
        L("END;");
        return b.ToString();
    }

    private static string Escape(string block) => block.Replace("'", "''", StringComparison.Ordinal);
}
