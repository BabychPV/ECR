-- tools/e2e/event-source.sql
-- F373: the invented source of events of src/Ecr.Web/e2e/sourceEventRemovalLive.spec.ts: a view the server reads through ODBC, as it reads one of
-- PI (PiSqlClient, an entity of the kind TemplateView). What the source has changes between two synchronizations, so nothing is held in the browser.
--
-- ⛔ Only the temporary database of the stand (tools/e2e-stand.ps1); a sign-in of its own that may read this view and nothing else.
--
-- sqlcmd variables: $(Step) - create | gone | forget | drop, $(Name) - of the view, the table, the sign-in and the entity
-- in ECR (letters and digits),
-- $(From), $(To) - between which the events are, seconds since 1970 UTC, $(Count) - how many of them,
-- $(Gone) - the numbers the source has no more, with an x on both sides ("x1x2x"), all others are there,
-- $(SignIn) - 1: make a sign-in with the password $(SQLCMDSOURCEPASSWORD), 0: the server comes with its own (Windows).
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'Ecr_E2E_Temp')
    THROW 50373, 'event-source: the database is not an e2e stand database (no Ecr_E2E_Temp mark)', 1;
IF N'$(Name)' LIKE N'%[^A-Za-z0-9]%' OR LEN(N'$(Name)') < 5
    THROW 50373, 'event-source: letters and digits only in the name', 1;

DECLARE @sql nvarchar(max);

IF N'$(Step)' = N'create'
BEGIN
    IF SCHEMA_ID(N'e2e') IS NULL EXEC (N'CREATE SCHEMA e2e');
    CREATE TABLE e2e.[$(Name)Data]
    (
        N int NOT NULL PRIMARY KEY, Gone bit NOT NULL, EventId nvarchar(50) NOT NULL, EventName nvarchar(100) NOT NULL,
        StartTime datetime2(3) NOT NULL, EndTime datetime2(3) NOT NULL, Modified datetime2(3) NOT NULL, VOLUME float NOT NULL
    );
    DECLARE @from datetime2(3) = DATEADD(SECOND, $(From), CAST('1970-01-01' AS datetime2(3))), @seconds int = ($(To) - $(From)) / ($(Count) + 1);
    INSERT INTO e2e.[$(Name)Data] (N, Gone, EventId, EventName, StartTime, EndTime, Modified, VOLUME)
    SELECT n.N, 0, CONCAT(N'$(Name)-', n.N), CONCAT(N'Invented event ', n.N), DATEADD(SECOND, n.N * @seconds, @from),
           DATEADD(SECOND, n.N * @seconds + @seconds / 2, @from), DATEADD(SECOND, n.N * @seconds + @seconds / 2, @from), 100 + n.N + 0.5
      FROM (SELECT TOP ($(Count)) CAST(ROW_NUMBER() OVER (ORDER BY object_id) AS int) AS N FROM sys.all_objects) AS n;
    EXEC (N'CREATE VIEW e2e.[$(Name)] AS
            SELECT EventId, EventName, StartTime, EndTime, Modified, VOLUME FROM e2e.[$(Name)Data] WHERE Gone = 0');
    IF $(SignIn) = 1
    BEGIN
        SET @sql = N'CREATE LOGIN [$(Name)] WITH PASSWORD = ' + QUOTENAME(N'$(SQLCMDSOURCEPASSWORD)', '''')
                 + N'; CREATE USER [$(Name)] FOR LOGIN [$(Name)]; GRANT SELECT ON e2e.[$(Name)] TO [$(Name)];';
        EXEC (@sql);
    END;
END
ELSE IF N'$(Step)' = N'gone'
    UPDATE e2e.[$(Name)Data] SET Gone = CASE WHEN N'$(Gone)' LIKE CONCAT(N'%x', N, N'x%') THEN 1 ELSE 0 END;
ELSE IF N'$(Step)' = N'forget'
BEGIN
    -- A map that has written rows can't be deleted, nor a project with a map: what the synchronization knows of this entity goes first.
    DELETE v FROM ext.SourceEventAttributeValue AS v JOIN ext.SourceEventLink AS l ON l.Id = v.LinkId
      JOIN ext.SourceEventMap AS m ON m.Id = l.SourceEventMapId JOIN ext.SourceEntity AS e ON e.Id = m.SourceEntityId WHERE e.Code = N'$(Name)';
    DELETE l FROM ext.SourceEventLink AS l
      JOIN ext.SourceEventMap AS m ON m.Id = l.SourceEventMapId JOIN ext.SourceEntity AS e ON e.Id = m.SourceEntityId WHERE e.Code = N'$(Name)';
END
ELSE IF N'$(Step)' = N'drop'
BEGIN
    DROP VIEW IF EXISTS e2e.[$(Name)];
    DROP TABLE IF EXISTS e2e.[$(Name)Data];
    DROP USER IF EXISTS [$(Name)];
    -- A pooled connection of the server may still be open with this sign-in.
    SELECT @sql = STRING_AGG(CONCAT(N'KILL ', session_id, N';'), N' ') FROM sys.dm_exec_sessions WHERE login_name = N'$(Name)';
    IF @sql IS NOT NULL EXEC (@sql);
    IF SUSER_ID(N'$(Name)') IS NOT NULL EXEC (N'DROP LOGIN [$(Name)]');
END
ELSE
    THROW 50373, 'event-source: unknown step', 1;
