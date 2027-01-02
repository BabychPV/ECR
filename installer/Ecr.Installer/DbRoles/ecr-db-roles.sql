-- GENERATED from tests/Ecr.TestKit/ServiceAccountGrants.cs (D-602) - do not edit; regenerate:
--    powershell -File tools/gen-install-docs.ps1   (guard: ServiceAccountGrantsRunbookTests)
-- Run by the MSI (DbRoles/Invoke-EcrDbRoles.ps1) in the ECR Web database as the installing user (Windows auth),
-- as ONE batch with parameters @ServiceAccount nvarchar(256) (service login, NULL = roles only) and
-- @LegacyDatabase sysname (legacy database, default ECR; NULL or missing = step skipped).
-- Idempotent: all checks first, then changes; a second run reports Changes = 0.
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @Changes int = 0, @msg nvarchar(2048), @sql nvarchar(max), @legacyProc nvarchar(400);
DECLARE @params nvarchar(200) = N'@ServiceAccount nvarchar(256), @CheckOnly bit, @Changes int OUTPUT';
DECLARE @service nvarchar(max) = N'SET NOCOUNT ON;
DECLARE @role sysname = N''ecr_service'', @rid int, @user sysname, @n sysname, @perm nvarchar(60), @cls nvarchar(10), @name nvarchar(256),
    @state char(1), @major int, @minor int, @class tinyint, @target nvarchar(600), @missing nvarchar(max), @extra nvarchar(max), @msg nvarchar(2048), @sql nvarchar(max);
IF ISNULL(IS_MEMBER(N''db_owner''), 0) = 0
BEGIN
    SET @msg = CONCAT(N''ECR-DB-ROLES: login '', QUOTENAME(SUSER_SNAME()), N'' is not db_owner in database '', QUOTENAME(DB_NAME()),
        N'' - the installing user needs db_owner there (or sysadmin) to create role '', QUOTENAME(@role), N'' and grant it.'');
    THROW 50001, @msg, 1;
END;
DECLARE @want TABLE (cls nvarchar(10) NOT NULL, name nvarchar(256) NOT NULL, perm nvarchar(60) NOT NULL, state char(1) NOT NULL, kind nvarchar(20) NOT NULL, major int NULL);
INSERT @want (kind, cls, name, perm, state) VALUES
    (N''SEQUENCE'', N''OBJECT'', N''doc.TableInstanceSeq'', N''UPDATE'', ''G''),
    (N''SEQUENCE'', N''OBJECT'', N''doc.TableRowSeq'', N''UPDATE'', ''G''),
    (N''SEQUENCE'', N''OBJECT'', N''calc.CalculationResultSeq'', N''UPDATE'', ''G''),
    (N''SEQUENCE'', N''OBJECT'', N''dic.RegistryEntryCodeSeq'', N''UPDATE'', ''G''),
    (N''SEQUENCE'', N''OBJECT'', N''itg.JobProgressEnqueueSeq'', N''UPDATE'', ''G''),
    (N''SEQUENCE'', N''OBJECT'', N''gas.StreamIdSeq'', N''UPDATE'', ''G''),
    (N''TYPE'', N''TYPE'', N''doc.CellValueTvp'', N''EXECUTE'', ''G''),
    (N''TYPE'', N''TYPE'', N''aud.CellChangeTvp'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''arc.usp_ArchiveYear'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''arc.usp_EnsureAuditPartitions'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''arc.usp_ArchiveAudit'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''arc.usp_RestoreYear'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''arc.usp_PurgeArchivedCalcResults'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''rpt.usp_GenerateTemplateViews'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''rpt.usp_GenerateStableViews'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''rpt.usp_GenerateDatasetViews'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''rpt.usp_DescribeDatasetSource'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''rpt.usp_PreviewDataset'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''rpt.usp_DatasetViewState'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''rpt.usp_DatasetOutOfRangeRows'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''rpt.usp_GenerateRegistryViews'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''rpt.usp_GenerateHeaderViews'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''rpt.usp_DescribeDatasetJoin'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''rpt.usp_CheckDatasetJoin'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''rpt.usp_ArchiveDataset'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''doc.usp_DocumentIssueCounts'', N''EXECUTE'', ''G''),
    (N''PROCEDURE'', N''OBJECT'', N''rpt.usp_GenerateCalcSubjectViews'', N''EXECUTE'', ''G''),
    (N''FUNCTION'', N''OBJECT'', N''doc.fn_VersionOf'', N''EXECUTE'', ''G''),
    (N''FUNCTION'', N''OBJECT'', N''doc.fn_TemplateVersionOf'', N''EXECUTE'', ''G''),
    (N''FUNCTION'', N''OBJECT'', N''calc.fn_StreamOwner'', N''EXECUTE'', ''G''),
    (N''TVF'', N''OBJECT'', N''rpt.fn_PermitWindows'', N''SELECT'', ''G''),
    (N''SCHEMA'', N''SCHEMA'', N''arc'', N''INSERT'', ''D''),
    (N''SCHEMA'', N''SCHEMA'', N''arc'', N''UPDATE'', ''D''),
    (N''SCHEMA'', N''SCHEMA'', N''arc'', N''DELETE'', ''D'');
UPDATE @want SET major = CASE cls WHEN N''OBJECT'' THEN OBJECT_ID(name) WHEN N''TYPE'' THEN TYPE_ID(name) ELSE SCHEMA_ID(name) END;
SELECT @missing = CONCAT(@missing, N'' '', kind, N'' '', name) FROM @want WHERE major IS NULL;
IF @missing IS NOT NULL
BEGIN
    SET @msg = CONCAT(N''ECR-DB-ROLES: database '', QUOTENAME(DB_NAME()), N'' has no'', @missing,
        N'' - the schema is not deployed (deploy-ecr.ps1 step 2) or is older than this MSI.'');
    THROW 50003, @msg, 1;
END;
SET @rid = DATABASE_PRINCIPAL_ID(@role);
IF @rid IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE principal_id = @rid AND type = ''R'')
BEGIN
    SET @msg = CONCAT(N''ECR-DB-ROLES: '', QUOTENAME(@role), N'' in database '', QUOTENAME(DB_NAME()), N'' exists but is not a role.'');
    THROW 50002, @msg, 1;
END;
IF @CheckOnly = 1 RETURN;
IF @rid IS NULL
BEGIN
    SET @sql = N''CREATE ROLE '' + QUOTENAME(@role) + N'' AUTHORIZATION [dbo];'';
    EXEC (@sql);
    SET @rid = DATABASE_PRINCIPAL_ID(@role);
    SET @Changes += 1;
    PRINT CONCAT(N''ECR-DB-ROLES: role '', QUOTENAME(@role), N'' created in '', QUOTENAME(DB_NAME()), N''.'');
END;
DECLARE @fixed TABLE (name sysname PRIMARY KEY);
INSERT @fixed (name) VALUES (N''db_datareader''), (N''db_datawriter'');
DECLARE extra_member CURSOR LOCAL FAST_FORWARD FOR
    SELECT r.name FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
    WHERE m.member_principal_id = @rid AND r.name NOT IN (SELECT name FROM @fixed);
OPEN extra_member; FETCH NEXT FROM extra_member INTO @n;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N''ALTER ROLE '' + QUOTENAME(@n) + N'' DROP MEMBER '' + QUOTENAME(@role) + N'';'';
    EXEC (@sql); SET @Changes += 1;
    PRINT CONCAT(N''ECR-DB-ROLES: '', QUOTENAME(@role), N'' removed from extra role '', QUOTENAME(@n), N''.'');
    FETCH NEXT FROM extra_member INTO @n;
END;
CLOSE extra_member; DEALLOCATE extra_member;
DECLARE add_member CURSOR LOCAL FAST_FORWARD FOR
    SELECT f.name FROM @fixed f WHERE NOT EXISTS (SELECT 1 FROM sys.database_role_members m
        WHERE m.role_principal_id = DATABASE_PRINCIPAL_ID(f.name) AND m.member_principal_id = @rid);
OPEN add_member; FETCH NEXT FROM add_member INTO @n;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N''ALTER ROLE '' + QUOTENAME(@n) + N'' ADD MEMBER '' + QUOTENAME(@role) + N'';'';
    EXEC (@sql); SET @Changes += 1;
    FETCH NEXT FROM add_member INTO @n;
END;
CLOSE add_member; DEALLOCATE add_member;
DECLARE extra_perm CURSOR LOCAL FAST_FORWARD FOR
    SELECT p.class, p.major_id, p.minor_id, p.permission_name, p.state FROM sys.database_permissions p
    WHERE p.grantee_principal_id = @rid AND NOT EXISTS (SELECT 1 FROM @want w WHERE p.class = CASE w.cls WHEN N''OBJECT'' THEN 1 WHEN N''SCHEMA'' THEN 3 ELSE 6 END
        AND p.major_id = w.major AND p.minor_id = 0 AND p.permission_name COLLATE DATABASE_DEFAULT = w.perm AND p.state COLLATE DATABASE_DEFAULT = w.state);
OPEN extra_perm; FETCH NEXT FROM extra_perm INTO @class, @major, @minor, @perm, @state;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @target = CASE @class WHEN 0 THEN N''''
        WHEN 1 THEN N'' ON OBJECT::'' + QUOTENAME(OBJECT_SCHEMA_NAME(@major)) + N''.'' + QUOTENAME(OBJECT_NAME(@major))
            + CASE WHEN @minor > 0 THEN N'' ('' + QUOTENAME(COL_NAME(@major, @minor)) + N'')'' ELSE N'''' END
        WHEN 3 THEN N'' ON SCHEMA::'' + QUOTENAME(SCHEMA_NAME(@major))
        WHEN 6 THEN (SELECT N'' ON TYPE::'' + QUOTENAME(SCHEMA_NAME(t.schema_id)) + N''.'' + QUOTENAME(t.name) FROM sys.types t WHERE t.user_type_id = @major) END;
    IF @target IS NULL
        PRINT CONCAT(N''ECR-DB-ROLES: extra permission '', @perm, N'' (class '', @class, N'') of '', QUOTENAME(@role), N'' left as is - revoke it by hand.'');
    ELSE
    BEGIN
        SET @sql = N''REVOKE '' + @perm + @target + N'' FROM '' + QUOTENAME(@role) + CASE WHEN @state = ''W'' THEN N'' CASCADE;'' ELSE N'';'' END;
        EXEC (@sql); SET @Changes += 1;
        PRINT CONCAT(N''ECR-DB-ROLES: extra permission revoked: '', @perm, @target, N'' from '', QUOTENAME(@role), N''.'');
    END;
    FETCH NEXT FROM extra_perm INTO @class, @major, @minor, @perm, @state;
END;
CLOSE extra_perm; DEALLOCATE extra_perm;
DECLARE grant_perm CURSOR LOCAL FAST_FORWARD FOR
    SELECT w.cls, w.name, w.perm, w.state FROM @want w WHERE NOT EXISTS (SELECT 1 FROM sys.database_permissions p
        WHERE p.grantee_principal_id = @rid AND p.class = CASE w.cls WHEN N''OBJECT'' THEN 1 WHEN N''SCHEMA'' THEN 3 ELSE 6 END
        AND p.major_id = w.major AND p.minor_id = 0 AND p.permission_name COLLATE DATABASE_DEFAULT = w.perm AND p.state COLLATE DATABASE_DEFAULT = w.state);
OPEN grant_perm; FETCH NEXT FROM grant_perm INTO @cls, @name, @perm, @state;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = CASE @state WHEN ''D'' THEN N''DENY '' ELSE N''GRANT '' END + @perm + N'' ON '' + @cls + N''::''
        + CASE WHEN @cls = N''SCHEMA'' THEN QUOTENAME(@name) ELSE QUOTENAME(PARSENAME(@name, 2)) + N''.'' + QUOTENAME(PARSENAME(@name, 1)) END
        + N'' TO '' + QUOTENAME(@role) + N'';'';
    EXEC (@sql); SET @Changes += 1;
    FETCH NEXT FROM grant_perm INTO @cls, @name, @perm, @state;
END;
CLOSE grant_perm; DEALLOCATE grant_perm;
IF @ServiceAccount IS NOT NULL
BEGIN
    SELECT @user = dp.name FROM sys.database_principals dp WHERE dp.sid = SUSER_SID(@ServiceAccount) AND dp.type <> ''R'';
    IF @user IS NULL
    BEGIN
        SET @sql = N''CREATE USER '' + QUOTENAME(@ServiceAccount) + N'' FOR LOGIN '' + QUOTENAME(@ServiceAccount) + N'';'';
        EXEC (@sql); SET @user = @ServiceAccount; SET @Changes += 1;
        PRINT CONCAT(N''ECR-DB-ROLES: user '', QUOTENAME(@user), N'' created in '', QUOTENAME(DB_NAME()), N''.'');
    END;
    IF @user = N''dbo''
        PRINT CONCAT(N''ECR-DB-ROLES: '', QUOTENAME(@ServiceAccount), N'' owns '', QUOTENAME(DB_NAME()), N'' (dbo) - not added to '', QUOTENAME(@role), N''.'');
    ELSE IF NOT EXISTS (SELECT 1 FROM sys.database_role_members WHERE role_principal_id = @rid AND member_principal_id = DATABASE_PRINCIPAL_ID(@user))
    BEGIN
        SET @sql = N''ALTER ROLE '' + QUOTENAME(@role) + N'' ADD MEMBER '' + QUOTENAME(@user) + N'';'';
        EXEC (@sql); SET @Changes += 1;
        PRINT CONCAT(N''ECR-DB-ROLES: '', QUOTENAME(@user), N'' added to '', QUOTENAME(@role), N'' in '', QUOTENAME(DB_NAME()), N''.'');
    END;
    IF @user <> N''dbo''
    BEGIN
        SELECT @extra = CONCAT(@extra, N'' '', QUOTENAME(r.name)) FROM sys.database_role_members m
            JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
            WHERE m.member_principal_id = DATABASE_PRINCIPAL_ID(@user) AND m.role_principal_id <> @rid;
        IF @extra IS NOT NULL
            PRINT CONCAT(N''ECR-DB-ROLES: WARNING: '', QUOTENAME(@user), N'' in '', QUOTENAME(DB_NAME()), N'' is also a member of'', @extra,
                N'' beyond role '', QUOTENAME(@role), N'' - not changed; remove it by hand if not needed.'');
        SET @extra = NULL;
        SELECT @extra = CONCAT(@extra, N'' '', p.permission_name COLLATE DATABASE_DEFAULT, CASE p.class WHEN 0 THEN N'' ON DATABASE''
            WHEN 1 THEN N'' ON '' + QUOTENAME(OBJECT_SCHEMA_NAME(p.major_id)) + N''.'' + QUOTENAME(OBJECT_NAME(p.major_id))
            WHEN 3 THEN N'' ON SCHEMA::'' + QUOTENAME(SCHEMA_NAME(p.major_id)) ELSE CONCAT(N'' (class '', p.class, N'')'') END, N'';'')
            FROM sys.database_permissions p WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(@user) AND p.state IN (''G'', ''W'')
            AND NOT (p.class = 0 AND p.permission_name = N''CONNECT'');
        IF @extra IS NOT NULL
            PRINT CONCAT(N''ECR-DB-ROLES: WARNING: '', QUOTENAME(@user), N'' in '', QUOTENAME(DB_NAME()), N'' has direct permissions beyond role '',
                QUOTENAME(@role), N'':'', @extra, N'' - not changed; revoke them by hand if not needed.'');
    END;
END;
';
DECLARE @legacy nvarchar(max) = N'SET NOCOUNT ON;
DECLARE @role sysname = N''ecr_legacy_reader'', @rid int, @user sysname, @n sysname, @perm nvarchar(60), @cls nvarchar(10), @name nvarchar(256),
    @state char(1), @major int, @minor int, @class tinyint, @target nvarchar(600), @missing nvarchar(max), @extra nvarchar(max), @msg nvarchar(2048), @sql nvarchar(max);
IF ISNULL(IS_MEMBER(N''db_owner''), 0) = 0
BEGIN
    SET @msg = CONCAT(N''ECR-DB-ROLES: login '', QUOTENAME(SUSER_SNAME()), N'' is not db_owner in database '', QUOTENAME(DB_NAME()),
        N'' - the installing user needs db_owner there (or sysadmin) to create role '', QUOTENAME(@role), N'' and grant it.'');
    THROW 50001, @msg, 1;
END;
DECLARE @want TABLE (cls nvarchar(10) NOT NULL, name nvarchar(256) NOT NULL, perm nvarchar(60) NOT NULL, state char(1) NOT NULL, kind nvarchar(20) NOT NULL, major int NULL);
INSERT @want (kind, cls, name, perm, state) VALUES
    (N''TABLE'', N''OBJECT'', N''dbo.AF_FlaringsIntermittent_SG'', N''SELECT'', ''G''),
    (N''TABLE'', N''OBJECT'', N''dbo.AF_FlaringsIntermittent_FG'', N''SELECT'', ''G''),
    (N''TABLE'', N''OBJECT'', N''dbo.AF_FlaringsContinuous'', N''SELECT'', ''G''),
    (N''TABLE'', N''OBJECT'', N''dbo.AF_Air_HSE_Thermaloxidizer'', N''SELECT'', ''G'');
UPDATE @want SET major = CASE cls WHEN N''OBJECT'' THEN OBJECT_ID(name) WHEN N''TYPE'' THEN TYPE_ID(name) ELSE SCHEMA_ID(name) END;
SELECT @missing = CONCAT(@missing, N'' '', kind, N'' '', name) FROM @want WHERE major IS NULL;
IF @missing IS NOT NULL AND @CheckOnly = 0
    PRINT CONCAT(N''ECR-DB-ROLES: database '', QUOTENAME(DB_NAME()), N'' has no'', @missing, N'' - skipped for role '', QUOTENAME(@role), N''.'');
DELETE @want WHERE major IS NULL;
SET @rid = DATABASE_PRINCIPAL_ID(@role);
IF @rid IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE principal_id = @rid AND type = ''R'')
BEGIN
    SET @msg = CONCAT(N''ECR-DB-ROLES: '', QUOTENAME(@role), N'' in database '', QUOTENAME(DB_NAME()), N'' exists but is not a role.'');
    THROW 50002, @msg, 1;
END;
IF @CheckOnly = 1 RETURN;
IF @rid IS NULL
BEGIN
    SET @sql = N''CREATE ROLE '' + QUOTENAME(@role) + N'' AUTHORIZATION [dbo];'';
    EXEC (@sql);
    SET @rid = DATABASE_PRINCIPAL_ID(@role);
    SET @Changes += 1;
    PRINT CONCAT(N''ECR-DB-ROLES: role '', QUOTENAME(@role), N'' created in '', QUOTENAME(DB_NAME()), N''.'');
END;
DECLARE @fixed TABLE (name sysname PRIMARY KEY);
DECLARE extra_member CURSOR LOCAL FAST_FORWARD FOR
    SELECT r.name FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
    WHERE m.member_principal_id = @rid AND r.name NOT IN (SELECT name FROM @fixed);
OPEN extra_member; FETCH NEXT FROM extra_member INTO @n;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N''ALTER ROLE '' + QUOTENAME(@n) + N'' DROP MEMBER '' + QUOTENAME(@role) + N'';'';
    EXEC (@sql); SET @Changes += 1;
    PRINT CONCAT(N''ECR-DB-ROLES: '', QUOTENAME(@role), N'' removed from extra role '', QUOTENAME(@n), N''.'');
    FETCH NEXT FROM extra_member INTO @n;
END;
CLOSE extra_member; DEALLOCATE extra_member;
DECLARE add_member CURSOR LOCAL FAST_FORWARD FOR
    SELECT f.name FROM @fixed f WHERE NOT EXISTS (SELECT 1 FROM sys.database_role_members m
        WHERE m.role_principal_id = DATABASE_PRINCIPAL_ID(f.name) AND m.member_principal_id = @rid);
OPEN add_member; FETCH NEXT FROM add_member INTO @n;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N''ALTER ROLE '' + QUOTENAME(@n) + N'' ADD MEMBER '' + QUOTENAME(@role) + N'';'';
    EXEC (@sql); SET @Changes += 1;
    FETCH NEXT FROM add_member INTO @n;
END;
CLOSE add_member; DEALLOCATE add_member;
DECLARE extra_perm CURSOR LOCAL FAST_FORWARD FOR
    SELECT p.class, p.major_id, p.minor_id, p.permission_name, p.state FROM sys.database_permissions p
    WHERE p.grantee_principal_id = @rid AND NOT EXISTS (SELECT 1 FROM @want w WHERE p.class = CASE w.cls WHEN N''OBJECT'' THEN 1 WHEN N''SCHEMA'' THEN 3 ELSE 6 END
        AND p.major_id = w.major AND p.minor_id = 0 AND p.permission_name COLLATE DATABASE_DEFAULT = w.perm AND p.state COLLATE DATABASE_DEFAULT = w.state);
OPEN extra_perm; FETCH NEXT FROM extra_perm INTO @class, @major, @minor, @perm, @state;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @target = CASE @class WHEN 0 THEN N''''
        WHEN 1 THEN N'' ON OBJECT::'' + QUOTENAME(OBJECT_SCHEMA_NAME(@major)) + N''.'' + QUOTENAME(OBJECT_NAME(@major))
            + CASE WHEN @minor > 0 THEN N'' ('' + QUOTENAME(COL_NAME(@major, @minor)) + N'')'' ELSE N'''' END
        WHEN 3 THEN N'' ON SCHEMA::'' + QUOTENAME(SCHEMA_NAME(@major))
        WHEN 6 THEN (SELECT N'' ON TYPE::'' + QUOTENAME(SCHEMA_NAME(t.schema_id)) + N''.'' + QUOTENAME(t.name) FROM sys.types t WHERE t.user_type_id = @major) END;
    IF @target IS NULL
        PRINT CONCAT(N''ECR-DB-ROLES: extra permission '', @perm, N'' (class '', @class, N'') of '', QUOTENAME(@role), N'' left as is - revoke it by hand.'');
    ELSE
    BEGIN
        SET @sql = N''REVOKE '' + @perm + @target + N'' FROM '' + QUOTENAME(@role) + CASE WHEN @state = ''W'' THEN N'' CASCADE;'' ELSE N'';'' END;
        EXEC (@sql); SET @Changes += 1;
        PRINT CONCAT(N''ECR-DB-ROLES: extra permission revoked: '', @perm, @target, N'' from '', QUOTENAME(@role), N''.'');
    END;
    FETCH NEXT FROM extra_perm INTO @class, @major, @minor, @perm, @state;
END;
CLOSE extra_perm; DEALLOCATE extra_perm;
DECLARE grant_perm CURSOR LOCAL FAST_FORWARD FOR
    SELECT w.cls, w.name, w.perm, w.state FROM @want w WHERE NOT EXISTS (SELECT 1 FROM sys.database_permissions p
        WHERE p.grantee_principal_id = @rid AND p.class = CASE w.cls WHEN N''OBJECT'' THEN 1 WHEN N''SCHEMA'' THEN 3 ELSE 6 END
        AND p.major_id = w.major AND p.minor_id = 0 AND p.permission_name COLLATE DATABASE_DEFAULT = w.perm AND p.state COLLATE DATABASE_DEFAULT = w.state);
OPEN grant_perm; FETCH NEXT FROM grant_perm INTO @cls, @name, @perm, @state;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = CASE @state WHEN ''D'' THEN N''DENY '' ELSE N''GRANT '' END + @perm + N'' ON '' + @cls + N''::''
        + CASE WHEN @cls = N''SCHEMA'' THEN QUOTENAME(@name) ELSE QUOTENAME(PARSENAME(@name, 2)) + N''.'' + QUOTENAME(PARSENAME(@name, 1)) END
        + N'' TO '' + QUOTENAME(@role) + N'';'';
    EXEC (@sql); SET @Changes += 1;
    FETCH NEXT FROM grant_perm INTO @cls, @name, @perm, @state;
END;
CLOSE grant_perm; DEALLOCATE grant_perm;
IF @ServiceAccount IS NOT NULL
BEGIN
    SELECT @user = dp.name FROM sys.database_principals dp WHERE dp.sid = SUSER_SID(@ServiceAccount) AND dp.type <> ''R'';
    IF @user IS NULL
    BEGIN
        SET @sql = N''CREATE USER '' + QUOTENAME(@ServiceAccount) + N'' FOR LOGIN '' + QUOTENAME(@ServiceAccount) + N'';'';
        EXEC (@sql); SET @user = @ServiceAccount; SET @Changes += 1;
        PRINT CONCAT(N''ECR-DB-ROLES: user '', QUOTENAME(@user), N'' created in '', QUOTENAME(DB_NAME()), N''.'');
    END;
    IF @user = N''dbo''
        PRINT CONCAT(N''ECR-DB-ROLES: '', QUOTENAME(@ServiceAccount), N'' owns '', QUOTENAME(DB_NAME()), N'' (dbo) - not added to '', QUOTENAME(@role), N''.'');
    ELSE IF NOT EXISTS (SELECT 1 FROM sys.database_role_members WHERE role_principal_id = @rid AND member_principal_id = DATABASE_PRINCIPAL_ID(@user))
    BEGIN
        SET @sql = N''ALTER ROLE '' + QUOTENAME(@role) + N'' ADD MEMBER '' + QUOTENAME(@user) + N'';'';
        EXEC (@sql); SET @Changes += 1;
        PRINT CONCAT(N''ECR-DB-ROLES: '', QUOTENAME(@user), N'' added to '', QUOTENAME(@role), N'' in '', QUOTENAME(DB_NAME()), N''.'');
    END;
    IF @user <> N''dbo''
    BEGIN
        SELECT @extra = CONCAT(@extra, N'' '', QUOTENAME(r.name)) FROM sys.database_role_members m
            JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
            WHERE m.member_principal_id = DATABASE_PRINCIPAL_ID(@user) AND m.role_principal_id <> @rid;
        IF @extra IS NOT NULL
            PRINT CONCAT(N''ECR-DB-ROLES: WARNING: '', QUOTENAME(@user), N'' in '', QUOTENAME(DB_NAME()), N'' is also a member of'', @extra,
                N'' beyond role '', QUOTENAME(@role), N'' - not changed; remove it by hand if not needed.'');
        SET @extra = NULL;
        SELECT @extra = CONCAT(@extra, N'' '', p.permission_name COLLATE DATABASE_DEFAULT, CASE p.class WHEN 0 THEN N'' ON DATABASE''
            WHEN 1 THEN N'' ON '' + QUOTENAME(OBJECT_SCHEMA_NAME(p.major_id)) + N''.'' + QUOTENAME(OBJECT_NAME(p.major_id))
            WHEN 3 THEN N'' ON SCHEMA::'' + QUOTENAME(SCHEMA_NAME(p.major_id)) ELSE CONCAT(N'' (class '', p.class, N'')'') END, N'';'')
            FROM sys.database_permissions p WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(@user) AND p.state IN (''G'', ''W'')
            AND NOT (p.class = 0 AND p.permission_name = N''CONNECT'');
        IF @extra IS NOT NULL
            PRINT CONCAT(N''ECR-DB-ROLES: WARNING: '', QUOTENAME(@user), N'' in '', QUOTENAME(DB_NAME()), N'' has direct permissions beyond role '',
                QUOTENAME(@role), N'':'', @extra, N'' - not changed; revoke them by hand if not needed.'');
    END;
END;
';
IF @ServiceAccount = N'' SET @ServiceAccount = NULL;
IF @LegacyDatabase = N'' SET @LegacyDatabase = NULL;
IF LEN(@ServiceAccount) > 128 OR LEN(@LegacyDatabase) > 128
BEGIN
    SET @msg = CONCAT(N'ECR-DB-ROLES: service account or legacy database name is longer than 128 characters (sysname): ',
        LEFT(@ServiceAccount, 140), N' / ', LEFT(@LegacyDatabase, 140), N'.');
    THROW 50006, @msg, 1;
END;
-- 1. Checks only: rights of the installing user and schema objects, nothing changes yet.
EXEC sys.sp_executesql @service, @params, @ServiceAccount, 1, @Changes OUTPUT;
IF @LegacyDatabase IS NULL
    PRINT N'ECR-DB-ROLES: no legacy database given - role ecr_legacy_reader skipped.';
ELSE IF DB_ID(@LegacyDatabase) IS NULL
BEGIN
    PRINT CONCAT(N'ECR-DB-ROLES: legacy database ', QUOTENAME(@LegacyDatabase), N' not found on this server - role ecr_legacy_reader skipped.');
    SET @LegacyDatabase = NULL;
END
ELSE IF HAS_DBACCESS(@LegacyDatabase) = 0
BEGIN
    SET @msg = CONCAT(N'ECR-DB-ROLES: login ', QUOTENAME(SUSER_SNAME()), N' cannot access legacy database ', QUOTENAME(@LegacyDatabase),
        N' - the installing user needs db_owner there (or sysadmin).');
    THROW 50004, @msg, 1;
END;
IF @LegacyDatabase IS NOT NULL
BEGIN
    SET @legacyProc = QUOTENAME(@LegacyDatabase) + N'.sys.sp_executesql';
    EXEC @legacyProc @legacy, @params, @ServiceAccount, 1, @Changes OUTPUT;
END;
IF @ServiceAccount IS NOT NULL AND SUSER_ID(@ServiceAccount) IS NULL AND HAS_PERMS_BY_NAME(NULL, NULL, N'ALTER ANY LOGIN') = 0
BEGIN
    SET @msg = CONCAT(N'ECR-DB-ROLES: SQL Server has no login ', QUOTENAME(@ServiceAccount), N' and login ', QUOTENAME(SUSER_SNAME()),
        N' lacks ALTER ANY LOGIN (securityadmin) to create it - ask the DBA to create the login or to grant ALTER ANY LOGIN.');
    THROW 50005, @msg, 1;
END;
-- 2. Changes: ONE transaction (XACT_ABORT ON) over both databases - a failure anywhere (e.g. a late GRANT after
--    extra rights were revoked) rolls everything back, so no role is left with half-applied rights.
BEGIN TRY
    BEGIN TRANSACTION;
    IF @ServiceAccount IS NOT NULL AND SUSER_ID(@ServiceAccount) IS NULL
    BEGIN
        SET @sql = N'CREATE LOGIN ' + QUOTENAME(@ServiceAccount) + N' FROM WINDOWS;';
        EXEC (@sql);
        SET @Changes += 1;
        PRINT CONCAT(N'ECR-DB-ROLES: login ', QUOTENAME(@ServiceAccount), N' created (Windows).');
    END;
    EXEC sys.sp_executesql @service, @params, @ServiceAccount, 0, @Changes OUTPUT;
    IF @LegacyDatabase IS NOT NULL
        EXEC @legacyProc @legacy, @params, @ServiceAccount, 0, @Changes OUTPUT;
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    PRINT N'ECR-DB-ROLES: failed - every change of this run is rolled back, roles are as before the run.';
    THROW;
END CATCH;
IF @ServiceAccount IS NOT NULL AND IS_SRVROLEMEMBER(N'sysadmin', @ServiceAccount) = 1
    PRINT CONCAT(N'ECR-DB-ROLES: WARNING: login ', QUOTENAME(@ServiceAccount),
        N' is sysadmin - it has every right regardless of the roles; not changed, remove it by hand if not needed.');
IF @ServiceAccount IS NULL
    PRINT N'ECR-DB-ROLES: no service account given - roles ensured, no member added.';
PRINT CONCAT(N'ECR-DB-ROLES: done, changes = ', @Changes, N'.');
SELECT @Changes AS Changes;
