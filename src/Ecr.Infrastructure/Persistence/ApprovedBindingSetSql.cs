// src/Ecr.Infrastructure/Persistence/ApprovedBindingSetSql.cs
namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// R4: the ONLY text that writes <c>cfg.ApprovedBindingSet</c>. The approval and the version migration use it from here;
/// <c>arc.usp_RestoreYear</c> and <c>tools/approved-content/Freeze-ApprovedBindings.sql</c> hold a copy, and
/// <c>ApprovedBindingSetSqlTests</c> compares the copies: another hash would store equal content twice.
/// </summary>
public static class ApprovedBindingSetSql
{
    /// <summary>Input: the groups (one per approved content) and their bindings. Filled by the caller.</summary>
    public const string Declare = """
        DECLARE @frz TABLE (Grp int NOT NULL PRIMARY KEY, SheetDefId int NOT NULL, ContentHash binary(32) NULL, SetId int NULL);
        DECLARE @frzItem TABLE (Grp int NOT NULL, BindingId int NOT NULL, TableDefId int NOT NULL, ColumnDefId int NOT NULL,
                                MethodologyId int NOT NULL, OutputCode nvarchar(64) NOT NULL, MatchJson nvarchar(max) NOT NULL,
                                PRIMARY KEY (Grp, BindingId));
        DECLARE @frzNew TABLE (Id int NOT NULL PRIMARY KEY, SheetDefId int NOT NULL, ContentHash binary(32) NOT NULL);
        """;

    /// <summary>Output: <c>@frz.SetId</c> of every group. Inside a transaction.</summary>
    /// <remarks>
    /// The usual case (the content is known) reads without locks: a set never changes. Only a missing one is inserted, under
    /// a range lock on the unique hash: two approvals with the same new content wait for each other instead of one failing.
    /// </remarks>
    public const string Save = """
        -- BEGIN approved-binding-set (the same text everywhere, see ApprovedBindingSetSql)
        -- One hash per binding, then one of all: SQL Server 2016 joins texts only by FOR XML, and that fails on a control character.
        UPDATE g
        SET    g.ContentHash = HASHBYTES('SHA2_256', ISNULL(c.Content, N''))
        FROM   @frz g
        OUTER APPLY (SELECT (SELECT CONVERT(nvarchar(64), HASHBYTES('SHA2_256', CONCAT(
                                        i.BindingId, N'|', i.TableDefId, N'|', i.ColumnDefId, N'|', i.MethodologyId, N'|',
                                        DATALENGTH(i.OutputCode), N'|', i.OutputCode, N'|', i.MatchJson)), 2) AS [text()]
                             FROM   @frzItem i
                             WHERE  i.Grp = g.Grp
                             ORDER BY i.BindingId
                             FOR XML PATH(N''), TYPE).value(N'(./text())[1]', N'nvarchar(max)') AS Content) c;

        UPDATE g
        SET    g.SetId = s.Id
        FROM   @frz g
        JOIN   cfg.ApprovedBindingSet s ON s.SheetDefId = g.SheetDefId AND s.ContentHash = g.ContentHash;

        IF EXISTS (SELECT 1 FROM @frz WHERE SetId IS NULL)
        BEGIN
            DELETE FROM @frzNew;

            INSERT INTO cfg.ApprovedBindingSet (SheetDefId, ContentHash)
            OUTPUT inserted.Id, inserted.SheetDefId, inserted.ContentHash INTO @frzNew (Id, SheetDefId, ContentHash)
            SELECT DISTINCT g.SheetDefId, g.ContentHash
            FROM   @frz g
            WHERE  g.SetId IS NULL
              AND  NOT EXISTS (SELECT 1 FROM cfg.ApprovedBindingSet s WITH (UPDLOCK, HOLDLOCK)
                               WHERE s.SheetDefId = g.SheetDefId AND s.ContentHash = g.ContentHash);

            INSERT INTO cfg.ApprovedBindingSetItem (SetId, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson)
            SELECT n.Id, i.BindingId, i.TableDefId, i.ColumnDefId, i.MethodologyId, i.OutputCode, i.MatchJson
            FROM   @frzNew n
            JOIN   (SELECT SheetDefId, ContentHash, MIN(Grp) AS Grp FROM @frz WHERE SetId IS NULL GROUP BY SheetDefId, ContentHash) f
                   ON f.SheetDefId = n.SheetDefId AND f.ContentHash = n.ContentHash
            JOIN   @frzItem i ON i.Grp = f.Grp;

            UPDATE g
            SET    g.SetId = s.Id
            FROM   @frz g
            JOIN   cfg.ApprovedBindingSet s ON s.SheetDefId = g.SheetDefId AND s.ContentHash = g.ContentHash
            WHERE  g.SetId IS NULL;
        END;
        -- END approved-binding-set
        """;

    /// <summary>
    /// One sheet (<c>@sheetDefId</c>) with the bindings whose numbers it shows now: its active ones, but for the columns of the whole
    /// year that approved months of <c>@year</c> decide what those hold (<c>cfg.v_YearResultBinding</c>): their numbers are being approved, also
    /// when the column is bound to something else by now. <c>@documentId</c> 0 - a sheet copy, it has results of its own. Returns the set
    /// and the row mark.
    /// </summary>
    public const string Capture = "SET NOCOUNT ON;\n" + Declare + "\n" + """
        INSERT INTO @frz (Grp, SheetDefId) VALUES (1, @sheetDefId);

        INSERT INTO @frzItem (Grp, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson)
        SELECT 1, b.Id, b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson
        FROM   cfg.CalculationBinding b
        JOIN   cfg.TableDef t ON t.Id = b.TableDefId
        WHERE  t.SheetDefId = @sheetDefId AND b.IsActive = 1;

        DELETE i
        FROM   @frzItem i
        JOIN   cfg.v_YearResultBinding h
          ON   h.DocumentId = @documentId AND h.Yr = @year AND h.SheetDefId = @sheetDefId AND h.ColumnDefId = i.ColumnDefId;

        INSERT INTO @frzItem (Grp, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson)
        SELECT 1, h.BindingId, h.TableDefId, h.ColumnDefId, h.MethodologyId, h.OutputCode, h.MatchJson
        FROM   cfg.v_YearResultBinding h
        WHERE  h.DocumentId = @documentId AND h.Yr = @year AND h.SheetDefId = @sheetDefId AND h.BindingId IS NOT NULL;
        """ + "\n" + Save + "\n" + """
        DECLARE @frzMark bigint = NEXT VALUE FOR doc.TableRowSeq;
        SELECT SetId AS BindingSetId, @frzMark AS RowMark FROM @frz;
        """;

    /// <summary>
    /// How many approved sheet months hold no bindings: approved before the update, or restored without a usable copy. Until there
    /// are none a changed binding still reaches them. Not counted: a version without approval, and a month that lives in the archive
    /// (it has a copy of its own). The same rule as in <c>Freeze-ApprovedBindings.sql</c>.
    /// </summary>
    public const string CountMissing = CountApprovals + " AND a.ApprovedBindingSetId IS NULL";

    /// <summary>The same months without a row mark: approved before the marks were stored.</summary>
    public const string CountWithoutRowMark = CountApprovals + " AND a.ApprovedRowMark IS NULL";

    private const string CountApprovals = """
        SELECT COUNT(*) AS Value
        FROM   wf.ApprovalState a
        JOIN   cfg.SheetDef sd ON sd.Id = a.SheetDefId
        JOIN   cfg.TemplateVersion v ON v.Id = sd.TemplateVersionId
        WHERE  a.Status = 2 AND v.WorkflowMode = 0
          AND  (NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod m WHERE m.PeriodKey = a.PeriodKey)
                OR EXISTS (SELECT 1 FROM doc.TableInstance ti JOIN cfg.TableDef t ON t.Id = ti.TableDefId
                           WHERE ti.PeriodKey = a.PeriodKey AND ti.DocumentId = a.DocumentId AND t.SheetDefId = a.SheetDefId))
        """;

    /// <summary>
    /// Version migration, after the approvals have moved to the new sheets: their sets follow. A set is per sheet, so an
    /// approval on a new sheet needs its own; a table or column the new version does not have drops out, as its cells do.
    /// Needs <c>@docs</c>, <c>@columnMap</c>, <c>@monthColumnMap</c> and <c>@fromPeriod</c> of the migration.
    /// </summary>
    public const string Translate = Declare + "\n" + """
        DECLARE @frzState TABLE (StateId bigint NOT NULL PRIMARY KEY, Grp int NOT NULL, OldSetId int NOT NULL, SheetDefId int NOT NULL, Mon int NOT NULL);
        DECLARE @frzMonthly TABLE (SetId int NOT NULL PRIMARY KEY);

        INSERT INTO @frzState (StateId, Grp, OldSetId, SheetDefId, Mon)
        SELECT a.Id, 0, a.ApprovedBindingSetId, a.SheetDefId, a.PeriodKey % 100
        FROM   wf.ApprovalState a
        JOIN   @docs d ON d.Id = a.DocumentId
        JOIN   cfg.ApprovedBindingSet s ON s.Id = a.ApprovedBindingSetId
        WHERE  a.PeriodKey >= @fromPeriod AND s.SheetDefId <> a.SheetDefId;

        -- The month decides only where a column without month, bound or named in a condition, becomes one column per month. Asked once
        -- per set: thousands of approvals share one.
        INSERT INTO @frzMonthly (SetId)
        SELECT i.SetId
        FROM  (SELECT DISTINCT OldSetId FROM @frzState) x
        JOIN   cfg.ApprovedBindingSetItem i ON i.SetId = x.OldSetId
        JOIN  (SELECT DISTINCT o FROM @monthColumnMap) mm ON mm.o = i.ColumnDefId
        UNION
        SELECT i.SetId
        FROM  (SELECT DISTINCT OldSetId FROM @frzState) x
        JOIN   cfg.ApprovedBindingSetItem i ON i.SetId = x.OldSetId
        CROSS APPLY OPENJSON(CASE WHEN ISJSON(i.MatchJson) = 1 AND LEFT(LTRIM(i.MatchJson), 1) = NCHAR(123) THEN i.MatchJson ELSE NCHAR(123) + NCHAR(125) END) j
        JOIN  (SELECT DISTINCT o FROM @monthColumnMap) mm ON mm.o = TRY_CAST(j.[key] AS int);

        UPDATE s SET s.Mon = 0 FROM @frzState s WHERE NOT EXISTS (SELECT 1 FROM @frzMonthly m WHERE m.SetId = s.OldSetId);

        WITH r AS (SELECT Grp, DENSE_RANK() OVER (ORDER BY OldSetId, SheetDefId, Mon) AS N FROM @frzState)
        UPDATE r SET Grp = N;

        IF EXISTS (SELECT 1 FROM @frzState)
        BEGIN
        INSERT INTO @frz (Grp, SheetDefId) SELECT DISTINCT Grp, SheetDefId FROM @frzState;

        INSERT INTO @frzItem (Grp, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson)
        SELECT g.Grp, i.BindingId, COALESCE(c.t, mm.t), COALESCE(c.n, mm.n), i.MethodologyId, i.OutputCode,
               CASE WHEN k.N > 0 THEN k.Json ELSE i.MatchJson END
        FROM  (SELECT DISTINCT Grp, OldSetId, Mon FROM @frzState) g
        JOIN   cfg.ApprovedBindingSetItem i ON i.SetId = g.OldSetId
        LEFT JOIN @columnMap c       ON c.o = i.ColumnDefId
        LEFT JOIN @monthColumnMap mm ON mm.o = i.ColumnDefId AND mm.m = g.Mon
        -- (Braces as NCHAR(123) and NCHAR(125): EF reads a brace in raw SQL as a parameter.)
        -- The condition names columns by id: they follow to the new version like the bound one, or it would match no row there. A column
        -- the new version does not have keeps its old id and matches nothing, as its cells are gone.
        OUTER APPLY (SELECT (SELECT COUNT(*) FROM OPENJSON(CASE WHEN ISJSON(i.MatchJson) = 1 AND LEFT(LTRIM(i.MatchJson), 1) = NCHAR(123) THEN i.MatchJson ELSE NCHAR(123) + NCHAR(125) END)) AS N,
                            CONCAT(NCHAR(123), STUFF((
                                SELECT CONCAT(
                                    N',"', STRING_ESCAPE(COALESCE(CAST(COALESCE(kc.n, km.n) AS nvarchar(20)), j.[key] COLLATE DATABASE_DEFAULT), 'json'), N'":',
                                    CASE j.[type] WHEN 1 THEN CONCAT(N'"', STRING_ESCAPE(j.[value], 'json') COLLATE DATABASE_DEFAULT, N'"')
                                                  WHEN 0 THEN N'null' ELSE j.[value] COLLATE DATABASE_DEFAULT END) AS [text()]
                                FROM   OPENJSON(CASE WHEN ISJSON(i.MatchJson) = 1 AND LEFT(LTRIM(i.MatchJson), 1) = NCHAR(123) THEN i.MatchJson ELSE NCHAR(123) + NCHAR(125) END) j
                                LEFT JOIN @columnMap kc      ON kc.o = TRY_CAST(j.[key] AS int)
                                LEFT JOIN @monthColumnMap km ON km.o = TRY_CAST(j.[key] AS int) AND km.m = g.Mon
                                ORDER BY j.[key]
                                FOR XML PATH(N''), TYPE).value(N'(./text())[1]', N'nvarchar(max)'), 1, 1, N''), NCHAR(125)) AS Json) k
        WHERE  c.o IS NOT NULL OR mm.o IS NOT NULL;
        """ + "\n" + Save + "\n" + """
        UPDATE a
        SET    a.ApprovedBindingSetId = g.SetId
        FROM   wf.ApprovalState a
        JOIN   @frzState s ON s.StateId = a.Id
        JOIN   @frz g      ON g.Grp = s.Grp;
        END;
        """;
}
