// src/Ecr.Infrastructure/Persistence/AuditReader.ChangedCellMarks.cs
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>The cells of a submitted sheet that aren't the submitted ones any more (<see cref="IChangedCellMarkStore"/>).</summary>
/// <remarks>
/// The list the person who approves reads (<c>AuditReader.SubmittedSheet.cs</c>) takes one month and a page with names; the marks
/// take addresses only, of every submitted month of a year sheet at once, each against its own submission.
/// </remarks>
public sealed partial class AuditReader : IChangedCellMarkStore
{
    /// <summary>
    /// Stored cells. The window is the newest records of all the months; when it holds everything, nothing else of the journal is
    /// read; otherwise one seek per cell and month for the submitted value, as in the list of the approval.
    /// </summary>
    /// <remarks>
    /// ⛔ Which records are this sheet's is decided in two indexes (<see cref="RecordsOf"/>), before a record is read: those of other
    /// documents and sheets cost no record and take no place in the window. Left to itself the server walked the journal of all documents
    /// back to the submission whenever the sheet had fewer changes than the window: 271,000 pages on a journal of 5.9 million.
    /// </remarks>
    private static readonly string ChangedStoredSql = $"""
        SET NOCOUNT ON;
        DECLARE @scope TABLE (PeriodKey int NOT NULL, ColumnDefId int NOT NULL, Since datetime2(3) NOT NULL, PRIMARY KEY (PeriodKey, ColumnDefId));
        INSERT INTO @scope (PeriodKey, ColumnDefId, Since)
        SELECT m.p, CAST(c.[value] AS int), m.o
          FROM OPENJSON(@months) WITH (p int, o datetime2(3), c nvarchar(max) AS JSON) AS m
         CROSS APPLY OPENJSON(m.c) AS c
         WHERE m.o IS NOT NULL;

        -- The month that keeps rows of other months is looked at from the first of their submissions on; it may not be submitted itself.
        DECLARE @look TABLE (PeriodKey int NOT NULL, ColumnDefId int NOT NULL, Since datetime2(3) NOT NULL, PRIMARY KEY (PeriodKey, ColumnDefId));
        INSERT INTO @look (PeriodKey, ColumnDefId, Since)
        SELECT m.p, CAST(c.[value] AS int), m.s
          FROM OPENJSON(@months) WITH (p int, s datetime2(3), c nvarchar(max) AS JSON) AS m
         CROSS APPLY OPENJSON(m.c) AS c;

        DECLARE @w TABLE (Id bigint NOT NULL, ChangedAt datetime2(3) NOT NULL, PeriodKey int NOT NULL, TableRowId bigint NOT NULL,
                          ColumnDefId int NOT NULL, Since datetime2(3) NOT NULL, OldValue nvarchar(max) NULL, NewValue nvarchar(max) NULL,
                          Source nvarchar(1000) NULL, PRIMARY KEY (ChangedAt, Id));
        INSERT INTO @w (Id, ChangedAt, PeriodKey, TableRowId, ColumnDefId, Since, OldValue, NewValue, Source)
        SELECT TOP (@window) c.Id, c.ChangedAt, c.PeriodKey, c.TableRowId, c.ColumnDefId, i.Since, c.OldValue, c.NewValue,
               CASE WHEN c.Origin = N'{CellChangeOrigins.Integration}' THEN c.Reason END
          FROM (SELECT TOP (9223372036854775807) i.ChangedAt, i.Id, s.Since
                  FROM (SELECT DISTINCT PeriodKey, Since FROM @look) AS m
                 {RecordsOf("@look", "i.ChangedAt > m.Since")}
                 ORDER BY i.ChangedAt DESC, i.Id DESC) AS i
         INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK (PK_CellChange (ChangedAt, Id))) ON c.ChangedAt = i.ChangedAt AND c.Id = i.Id
         WHERE {OfTheSheet("c")}
         ORDER BY i.ChangedAt DESC, i.Id DESC
        OPTION (MAXDOP 1, NO_PERFORMANCE_SPOOL);
        DECLARE @full bit = CASE WHEN @@ROWCOUNT = @window THEN 1 ELSE 0 END;

        -- A row with a month is compared with the submission of that month, the other cells with that of the month they are kept in.
        IF @rows IS NOT NULL
        BEGIN
            DECLARE @own TABLE (TableDefId int NOT NULL, RowKey nvarchar(400) NOT NULL, Since datetime2(3) NULL, PRIMARY KEY (TableDefId, RowKey));
            INSERT INTO @own (TableDefId, RowKey, Since)
            SELECT r.t, r.k, r.s FROM OPENJSON(@rows) WITH (t int, k nvarchar(400), s datetime2(3)) AS r;
            UPDATE w SET Since = ISNULL(CASE WHEN o.TableDefId IS NULL THEN s.Since ELSE o.Since END, '9999-12-31')
              FROM @w AS w
              JOIN doc.TableRow AS tr ON tr.PeriodKey = w.PeriodKey AND tr.Id = w.TableRowId
              JOIN doc.TableInstance AS ti ON ti.PeriodKey = tr.PeriodKey AND ti.Id = tr.TableInstanceId
              LEFT JOIN @own AS o ON o.TableDefId = ti.TableDefId AND o.RowKey = tr.RowKey
              LEFT JOIN @scope AS s ON s.PeriodKey = w.PeriodKey AND s.ColumnDefId = w.ColumnDefId
            OPTION (LOOP JOIN, FORCE ORDER);
            DELETE FROM @w WHERE ChangedAt <= Since;
        END;

        DECLARE @cell TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, Since datetime2(3) NOT NULL,
                             ChangedAt datetime2(3) NOT NULL, NewValue nvarchar(max) NULL, Source nvarchar(1000) NULL,
                             FirstAt datetime2(3) NOT NULL, FirstId bigint NOT NULL, FirstOld nvarchar(max) NULL,
                             PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId));
        INSERT INTO @cell (PeriodKey, TableRowId, ColumnDefId, Since, ChangedAt, NewValue, Source, FirstAt, FirstId, FirstOld)
        SELECT w.PeriodKey, w.TableRowId, w.ColumnDefId, MAX(w.Since), MAX(w.ChangedAt), MAX(CASE WHEN w.Latest = 1 THEN w.NewValue END),
               MAX(CASE WHEN w.Latest = 1 THEN w.Source END), MIN(w.ChangedAt), MAX(CASE WHEN w.Earliest = 1 THEN w.Id END),
               MAX(CASE WHEN w.Earliest = 1 THEN w.OldValue END)
          FROM (SELECT v.*, ROW_NUMBER() OVER (PARTITION BY v.PeriodKey, v.TableRowId, v.ColumnDefId ORDER BY v.ChangedAt DESC, v.Id DESC) AS Latest,
                       ROW_NUMBER() OVER (PARTITION BY v.PeriodKey, v.TableRowId, v.ColumnDefId ORDER BY v.ChangedAt, v.Id) AS Earliest
                  FROM @w AS v) AS w
         WHERE w.Latest = 1 OR w.Earliest = 1
         GROUP BY w.PeriodKey, w.TableRowId, w.ColumnDefId;

        IF @full = 1
        BEGIN
            -- The first record may be older than the window; the index is in the order of the moments only within a month.
            DECLARE @parts TABLE (P int NOT NULL PRIMARY KEY);
            DECLARE @lastPart int = (SELECT $PARTITION.pf_AuditByMonth(MAX(FirstAt)) FROM @cell);
            WITH parts AS (
                SELECT $PARTITION.pf_AuditByMonth(@since) AS P
                UNION ALL
                SELECT P + 1 FROM parts WHERE P < @lastPart)
            INSERT INTO @parts (P) SELECT P FROM parts OPTION (MAXRECURSION 0);

            UPDATE w SET FirstOld = f.OldValue
              FROM @cell AS w
             CROSS APPLY (SELECT TOP (1) b.OldValue
                            FROM @parts AS p
                           CROSS APPLY (SELECT TOP (1) WITH TIES o.ChangedAt, o.Id, o.OldValue
                                          FROM aud.CellChange AS o
                                               WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                                         WHERE {OfTheSheet("o")} AND $PARTITION.pf_AuditByMonth(o.ChangedAt) = p.P AND o.ChangedAt > w.Since
                                           AND o.ChangedAt <= w.FirstAt AND (o.ChangedAt < w.FirstAt OR o.Id < w.FirstId)
                                           AND o.PeriodKey = w.PeriodKey AND o.TableRowId = w.TableRowId AND o.ColumnDefId = w.ColumnDefId
                                         ORDER BY o.ChangedAt) AS b
                           ORDER BY b.ChangedAt, b.Id) AS f
            OPTION (LOOP JOIN, MAXDOP 1);
        END;

        -- Rows and columns are fewer than cells: each is looked up once.
        DECLARE @row TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, RowKey nvarchar(400) NOT NULL, Ordinal int NOT NULL,
                            PRIMARY KEY (PeriodKey, TableRowId));
        INSERT INTO @row (PeriodKey, TableRowId, RowKey, Ordinal)
        SELECT tr.PeriodKey, tr.Id, tr.RowKey, tr.Ordinal
          FROM (SELECT DISTINCT PeriodKey, TableRowId FROM @cell) AS c
          JOIN doc.TableRow AS tr ON tr.PeriodKey = c.PeriodKey AND tr.Id = c.TableRowId AND tr.IsDeleted = 0
          JOIN doc.TableInstance AS ti ON ti.PeriodKey = tr.PeriodKey AND ti.Id = tr.TableInstanceId
         WHERE ti.SheetCopyId = @copy OR (ti.SheetCopyId IS NULL AND @copy IS NULL)
        OPTION (LOOP JOIN, FORCE ORDER);
        DECLARE @column TABLE (ColumnDefId int NOT NULL PRIMARY KEY, Code nvarchar(400) NOT NULL, Ordinal int NOT NULL,
                               TableCode nvarchar(400) NOT NULL, TableOrdinal int NOT NULL);
        INSERT INTO @column (ColumnDefId, Code, Ordinal, TableCode, TableOrdinal)
        SELECT cd.Id, cd.Code, cd.Ordinal, td.Code, td.Ordinal
          FROM (SELECT DISTINCT ColumnDefId FROM @cell) AS c
          JOIN cfg.ColumnDef AS cd ON cd.Id = c.ColumnDefId
          JOIN cfg.TableDef AS td ON td.Id = cd.TableDefId
        OPTION (LOOP JOIN, FORCE ORDER);

        -- Where the grid shows results only, the stored value was never on the screen: a calculated column with a binding, and the month
        -- columns of a calculated row while the table has one (the overlays CalculatedCellOverlay and MonthRowResultOverlay).
        DELETE c
          FROM @cell AS c
          JOIN cfg.ColumnDef AS cd ON cd.Id = c.ColumnDefId AND cd.DataType = {(int)Domain.Enums.CellDataType.Calculated}
         WHERE EXISTS (SELECT 1 FROM cfg.CalculationBinding AS b WHERE b.ColumnDefId = cd.Id AND b.IsActive = 1);
        DELETE c
          FROM @cell AS c
          JOIN @row AS r ON r.PeriodKey = c.PeriodKey AND r.TableRowId = c.TableRowId
          JOIN cfg.ColumnDef AS cd ON cd.Id = c.ColumnDefId AND cd.IsMonthColumn = 1
          JOIN cfg.TableDef AS td ON td.Id = cd.TableDefId AND td.LayoutKind = {(int)Domain.Enums.TableLayoutKind.MonthsInColumns}
          JOIN cfg.RowDef AS rd ON rd.TableDefId = td.Id AND rd.RowKey = r.RowKey AND rd.IsDeleted = 0
                               AND rd.CalculationRole <> {(int)Domain.Enums.RowCalculationRole.None}
         WHERE EXISTS (SELECT 1 FROM cfg.CalculationBinding AS b WHERE b.TableDefId = td.Id AND b.IsActive = 1);

        SELECT c.PeriodKey, k.TableCode, r.RowKey, k.Code, c.FirstOld, c.ChangedAt, c.Source, k.TableOrdinal, r.Ordinal, k.Ordinal
          FROM @cell AS c
          JOIN @row AS r ON r.PeriodKey = c.PeriodKey AND r.TableRowId = c.TableRowId
          JOIN @column AS k ON k.ColumnDefId = c.ColumnDefId
         WHERE ISNULL(c.FirstOld, N'') <> ISNULL(c.NewValue, N'')
        OPTION (HASH JOIN);

        """;

    /// <summary>
    /// Results of methodologies. They aren't in the journal: the number of the submission is the one of the run that was in force
    /// then, of the document or of the whole project; the purge keeps it until the decision (<c>SupersededResultsPurger.OfSubmissionSql</c>,
    /// the same choice).
    /// A cell belongs to a column by a binding, or, in a table with months in columns, by the code of the month column, as in the overlays
    /// of the grid.
    /// </summary>
    /// <remarks>
    /// ⛔ Which number a cell showed was chosen by the bindings and the row of the moment of the submission. Where they aren't the same any
    /// more, the submitted number isn't known for certain: the cell is counted (<c>@doubt</c>) and never given a submitted value. A binding
    /// is compared with the state before its first record since the submission, a value of a rule with the one before its first change, so a
    /// change that was taken back doesn't count. A month is looked at for that also when nothing has been calculated in it since.
    /// ⚠ Not recognised: another rule of the same binding that left no record (a published script, a copied or imported template, a direct
    /// change of the data). A binding switched off without a record is recognised only where it alone had a number in the run of the
    /// submission (<c>CellsChangedSinceSubmission</c>).
    /// </remarks>
    private static readonly string ChangedResultsOfSheetSql = $"""
        -- The submitted months, once: at most twelve lines. @scope has a line for every column in every month, and a plan made for a sheet
        -- without bindings, which is kept, looked through all of them again for each binding of the next sheet.
        DECLARE @month TABLE (PeriodKey int NOT NULL PRIMARY KEY, Since datetime2(3) NOT NULL);
        INSERT INTO @month (PeriodKey, Since)
        SELECT DISTINCT PeriodKey, Since FROM @scope;

        DECLARE @table TABLE (TableDefId int NOT NULL PRIMARY KEY, OneForTheYear bit NOT NULL);
        INSERT INTO @table (TableDefId, OneForTheYear)
        SELECT td.Id, CASE WHEN td.LayoutKind = {(int)Domain.Enums.TableLayoutKind.MonthsInColumns} OR tv.Layout = {(int)Domain.Enums.TemplateLayout.YearWithMonthColumns} THEN 1 ELSE 0 END
          FROM (SELECT DISTINCT cd.TableDefId
                  FROM (SELECT DISTINCT ColumnDefId FROM @scope) AS s
                 INNER LOOP JOIN cfg.ColumnDef AS cd ON cd.Id = s.ColumnDefId) AS t
         INNER LOOP JOIN cfg.TableDef AS td ON td.Id = t.TableDefId
         INNER LOOP JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
         INNER LOOP JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId;

        -- The bindings that are switched off too: one of them may have given the submitted number.
        DECLARE @binding TABLE (BindingId int NOT NULL PRIMARY KEY, TableDefId int NOT NULL, ColumnDefId int NOT NULL, MethodologyId int NOT NULL,
                                OutputCode nvarchar(400) NOT NULL, MatchJson nvarchar(max) NOT NULL, IsActive bit NOT NULL, OfACalculatedColumn bit NOT NULL);
        INSERT INTO @binding (BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson, IsActive, OfACalculatedColumn)
        SELECT b.Id, b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson, b.IsActive,
               CASE WHEN cd.DataType = {(int)Domain.Enums.CellDataType.Calculated} THEN 1 ELSE 0 END
          FROM @table AS t
          JOIN cfg.CalculationBinding AS b ON b.TableDefId = t.TableDefId
          JOIN cfg.ColumnDef AS cd ON cd.Id = b.ColumnDefId
        OPTION (LOOP JOIN, FORCE ORDER);

        -- Bindings that aren't what they were at the submission of the month: switched on or off, new, or with another rule. From the records of
        -- their changes on: without any there is nothing to compare.
        DECLARE @history TABLE (BindingId int NOT NULL, ChangedAt datetime2(3) NOT NULL, Id bigint NOT NULL, MatchJson nvarchar(max) NULL, WasActive bit NOT NULL,
                                PRIMARY KEY (BindingId, ChangedAt, Id));
        INSERT INTO @history (BindingId, ChangedAt, Id, MatchJson, WasActive)
        SELECT b.BindingId, h.ChangedAt, h.Id, JSON_VALUE(h.OldJson, '$.matchJson'), CASE WHEN JSON_VALUE(h.OldJson, '$.isActive') = 'true' THEN 1 ELSE 0 END
          FROM @binding AS b
         INNER LOOP JOIN aud.StructureChange AS h WITH (FORCESEEK (IX_StructureChange_Entity (EntityType, EntityId, ChangedAt)))
            ON h.EntityType = N'cfg.CalculationBinding' AND h.EntityId = b.BindingId AND h.ChangedAt > @since;
        DECLARE @changed TABLE (PeriodKey int NOT NULL, BindingId int NOT NULL, Switched bit NOT NULL, PRIMARY KEY (PeriodKey, BindingId));
        INSERT INTO @changed (PeriodKey, BindingId, Switched)
        SELECT f.PeriodKey, b.BindingId, CASE WHEN f.WasActive <> b.IsActive THEN 1 ELSE 0 END
          FROM (SELECT m.PeriodKey, h.BindingId, h.MatchJson, h.WasActive,
                       ROW_NUMBER() OVER (PARTITION BY m.PeriodKey, h.BindingId ORDER BY h.ChangedAt, h.Id) AS Place
                  FROM @history AS h
                 INNER LOOP JOIN @month AS m ON h.ChangedAt > m.Since) AS f
         INNER LOOP JOIN @binding AS b ON b.BindingId = f.BindingId
         WHERE f.Place = 1
           AND (f.WasActive <> b.IsActive
                OR (b.IsActive = 1 AND (f.MatchJson IS NULL OR f.MatchJson COLLATE Latin1_General_BIN2 <> b.MatchJson COLLATE Latin1_General_BIN2)));

        -- Bindings that are switched off and are known to have been so at the submission: they gave no number then.
        DECLARE @off TABLE (PeriodKey int NOT NULL, BindingId int NOT NULL, PRIMARY KEY (PeriodKey, BindingId));
        INSERT INTO @off (PeriodKey, BindingId)
        SELECT m.PeriodKey, b.BindingId
          FROM @month AS m
         CROSS JOIN @binding AS b
         WHERE b.IsActive = 0 AND NOT EXISTS (SELECT 1 FROM @changed AS x WHERE x.PeriodKey = m.PeriodKey AND x.BindingId = b.BindingId)
           AND (EXISTS (SELECT 1 FROM @history AS h WHERE h.BindingId = b.BindingId AND h.ChangedAt > m.Since)
                OR (SELECT TOP (1) JSON_VALUE(h.NewJson, '$.isActive')
                      FROM aud.StructureChange AS h WITH (FORCESEEK (IX_StructureChange_Entity (EntityType, EntityId, ChangedAt)))
                     WHERE h.EntityType = N'cfg.CalculationBinding' AND h.EntityId = b.BindingId AND h.ChangedAt <= m.Since
                     ORDER BY h.ChangedAt DESC, h.Id DESC) = 'false');

        -- Columns the rules ask for, and the rows where one of them isn't what it was at the submission of the month. A year sheet keeps
        -- such a column in one month for all: there every month of the year is looked through.
        DECLARE @ruleColumn TABLE (BindingId int NOT NULL, ColumnDefId int NOT NULL, PRIMARY KEY (BindingId, ColumnDefId));
        INSERT INTO @ruleColumn (BindingId, ColumnDefId)
        SELECT DISTINCT b.BindingId, TRY_CAST(j.[key] AS int)
          FROM @binding AS b
         CROSS APPLY OPENJSON(CASE WHEN ISJSON(b.MatchJson) = 1 THEN b.MatchJson ELSE N'{"{}"}' END) AS j
         WHERE b.MatchJson <> N'{"{}"}' AND TRY_CAST(j.[key] AS int) IS NOT NULL;
        DECLARE @ruleChange TABLE (PeriodKey int NOT NULL, RowKey nvarchar(400) NOT NULL, ColumnDefId int NOT NULL, PRIMARY KEY (PeriodKey, ColumnDefId, RowKey));
        IF EXISTS (SELECT 1 FROM @ruleColumn)
        BEGIN
            DECLARE @ruleScope TABLE (PeriodKey int NOT NULL, ColumnDefId int NOT NULL, PRIMARY KEY (PeriodKey, ColumnDefId));
            INSERT INTO @ruleScope (PeriodKey, ColumnDefId)
            SELECT m.PeriodKey, r.ColumnDefId
              FROM (SELECT DISTINCT s.PeriodKey / 100 * 100 + n.v AS PeriodKey
                      FROM @scope AS s CROSS JOIN (VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11),(12)) AS n (v)) AS m
             CROSS JOIN (SELECT DISTINCT ColumnDefId FROM @ruleColumn) AS r;
            DECLARE @ruleRecord TABLE (ChangedAt datetime2(3) NOT NULL, Id bigint NOT NULL, PeriodKey int NOT NULL, OneForTheYear bit NOT NULL,
                                       RowKey nvarchar(400) NOT NULL, ColumnDefId int NOT NULL, OldValue nvarchar(max) NULL, NewValue nvarchar(max) NULL,
                                       PRIMARY KEY (ChangedAt, Id));
            INSERT INTO @ruleRecord (ChangedAt, Id, PeriodKey, OneForTheYear, RowKey, ColumnDefId, OldValue, NewValue)
            SELECT c.ChangedAt, c.Id, c.PeriodKey, t.OneForTheYear, tr.RowKey, c.ColumnDefId, c.OldValue, c.NewValue
              FROM (SELECT DISTINCT PeriodKey FROM @ruleScope) AS m
             {RecordsOf("@ruleScope", "i.ChangedAt > @since")}
             INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK (PK_CellChange (ChangedAt, Id))) ON c.ChangedAt = i.ChangedAt AND c.Id = i.Id
             INNER LOOP JOIN doc.TableRow AS tr ON tr.PeriodKey = c.PeriodKey AND tr.Id = c.TableRowId
             INNER LOOP JOIN doc.TableInstance AS ti ON ti.PeriodKey = tr.PeriodKey AND ti.Id = tr.TableInstanceId
             INNER LOOP JOIN @table AS t ON t.TableDefId = ti.TableDefId
             WHERE {OfTheSheet("c")} AND (ti.SheetCopyId = @copy OR (ti.SheetCopyId IS NULL AND @copy IS NULL))
            OPTION (MAXDOP 1, NO_PERFORMANCE_SPOOL);
            INSERT INTO @ruleChange (PeriodKey, RowKey, ColumnDefId)
            SELECT DISTINCT v.PeriodKey, v.RowKey, v.ColumnDefId
              FROM (SELECT m.PeriodKey, r.RowKey, r.ColumnDefId,
                           FIRST_VALUE(r.OldValue) OVER (PARTITION BY m.PeriodKey, r.PeriodKey, r.RowKey, r.ColumnDefId
                                                         ORDER BY r.ChangedAt, r.Id ROWS UNBOUNDED PRECEDING) AS Was,
                           FIRST_VALUE(r.NewValue) OVER (PARTITION BY m.PeriodKey, r.PeriodKey, r.RowKey, r.ColumnDefId
                                                         ORDER BY r.ChangedAt DESC, r.Id DESC ROWS UNBOUNDED PRECEDING) AS IsNow
                      FROM @month AS m
                      JOIN @ruleRecord AS r ON r.ChangedAt > m.Since
                       AND (r.PeriodKey = m.PeriodKey OR (r.OneForTheYear = 1 AND r.PeriodKey / 100 = m.PeriodKey / 100))) AS v
             WHERE ISNULL(v.Was, N'') COLLATE Latin1_General_BIN2 <> ISNULL(v.IsNow, N'') COLLATE Latin1_General_BIN2;
        END;

        DECLARE @runs TABLE (PeriodKey int NOT NULL PRIMARY KEY, Since datetime2(3) NOT NULL, CurrentId bigint NOT NULL, FinishedAt datetime2(3) NOT NULL, SubmittedId bigint NULL);
        INSERT INTO @runs (PeriodKey, Since, CurrentId, FinishedAt)
        SELECT m.PeriodKey, m.Since, cu.Id, cu.FinishedAt
          FROM @month AS m
          JOIN doc.Document AS d ON d.Id = @documentId
         CROSS APPLY (SELECT TOP (1) r.Id, r.FinishedAt
                        FROM calc.CalculationRun AS r
                       WHERE r.ProjectId = d.ProjectId AND r.PeriodKey = m.PeriodKey AND r.Status = N'{CalculationRun.CurrentStatus}'
                         AND (r.DocumentId = @documentId OR r.DocumentId IS NULL)
                       ORDER BY r.DocumentId DESC) AS cu
         WHERE cu.FinishedAt > m.Since
            OR EXISTS (SELECT 1 FROM @changed AS x WHERE x.PeriodKey = m.PeriodKey)
            OR EXISTS (SELECT 1 FROM @ruleChange AS x WHERE x.PeriodKey = m.PeriodKey)
            OR EXISTS (SELECT 1 FROM @binding AS b
                        WHERE b.IsActive = 0 AND NOT EXISTS (SELECT 1 FROM @off AS o WHERE o.PeriodKey = m.PeriodKey AND o.BindingId = b.BindingId));
        -- No index leads to the replaced runs of a document: one pass over the runs for all the months, not one per month.
        IF @@ROWCOUNT > 0
            UPDATE x SET SubmittedId = su.Id
              FROM @runs AS x
             INNER HASH JOIN (SELECT r.PeriodKey, MAX(r.Id) AS Id
                                FROM calc.CalculationRun AS r
                               INNER HASH JOIN @runs AS m ON m.PeriodKey = r.PeriodKey AND r.FinishedAt <= m.Since
                               WHERE r.ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = @documentId)
                                 AND r.Status IN (N'{CalculationRun.CurrentStatus}', N'{CalculationRun.SupersededStatus}')
                                 AND (r.DocumentId = @documentId OR r.DocumentId IS NULL)
                               GROUP BY r.PeriodKey) AS su ON su.PeriodKey = x.PeriodKey;
        -- The purge deletes the results before the run: a run without them says nothing about what was submitted. The same for results from
        -- before they knew their table.
        UPDATE x SET SubmittedId = NULL
          FROM @runs AS x
         WHERE NOT EXISTS (SELECT 1 FROM calc.CalculationResult AS r
                            WHERE r.PeriodKey = x.PeriodKey AND r.DocumentId = @documentId AND r.CalculationRunId = x.SubmittedId
                              AND r.TableInstanceId IS NOT NULL);

        DECLARE @instance TABLE (Id bigint NOT NULL PRIMARY KEY, TableDefId int NOT NULL);
        INSERT INTO @instance (Id, TableDefId)
        SELECT ti.Id, ti.TableDefId
          FROM @runs AS r
          JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.DocumentId = @documentId
         WHERE ti.SheetCopyId = @copy OR (ti.SheetCopyId IS NULL AND @copy IS NULL)
        OPTION (LOOP JOIN, FORCE ORDER);

        -- Two seeks per month, into a covering index. Submitted and Present are what a bound column shows, the sum of the substances;
        -- SubmittedOne and PresentOne what a month column shows, one number. A kind: {KindNone} no number, {KindNumber} a number, {KindUnclear} numbers that disagree.
        DECLARE @number TABLE (PeriodKey int NOT NULL, TableInstanceId bigint NOT NULL, TableDefId int NOT NULL, RowKey nvarchar(400) NOT NULL,
                               MethodologyId int NOT NULL, OutputCode nvarchar(400) NOT NULL,
                               Submitted decimal(34,16) NULL, SubmittedKind tinyint NOT NULL, SubmittedOne decimal(34,16) NULL, SubmittedOneKind tinyint NOT NULL,
                               Present decimal(34,16) NULL, PresentKind tinyint NOT NULL, PresentOne decimal(34,16) NULL, PresentOneKind tinyint NOT NULL);
        INSERT INTO @number (PeriodKey, TableInstanceId, TableDefId, RowKey, MethodologyId, OutputCode,
                             Submitted, SubmittedKind, SubmittedOne, SubmittedOneKind, Present, PresentKind, PresentOne, PresentOneKind)
        SELECT n.PeriodKey, i.Id, i.TableDefId, n.SourceRowKey, n.MethodologyId, n.OutputCode,
               {NumberOf(1)},
               {NumberOf(0)}
          FROM (SELECT x.PeriodKey, x.OfSubmission, r.TableInstanceId, r.SourceRowKey, mv.MethodologyId, r.OutputCode, r.SubstanceEntryId,
                       MIN(r.[Value]) AS Lo, MAX(r.[Value]) AS Hi, MIN(r.UnitId) AS LoUnit, MAX(r.UnitId) AS HiUnit
                  FROM (SELECT PeriodKey, CurrentId AS RunId, 0 AS OfSubmission FROM @runs
                        UNION ALL
                        SELECT PeriodKey, SubmittedId, 1 FROM @runs WHERE SubmittedId IS NOT NULL) AS x
                 INNER LOOP JOIN calc.CalculationResult AS r
                    ON r.PeriodKey = x.PeriodKey AND r.DocumentId = @documentId AND r.CalculationRunId = x.RunId
                       AND r.Kind = {(int)Domain.Enums.CalculationResultKind.Output}
                 INNER JOIN calc.MethodologyVersion AS mv ON mv.Id = r.MethodologyVersionId
                 WHERE r.SourceRowKey IS NOT NULL
                 GROUP BY x.PeriodKey, x.OfSubmission, r.TableInstanceId, r.SourceRowKey, mv.MethodologyId, r.OutputCode, r.SubstanceEntryId) AS n
          JOIN @instance AS i ON i.Id = n.TableInstanceId
         GROUP BY n.PeriodKey, i.Id, i.TableDefId, n.SourceRowKey, n.MethodologyId, n.OutputCode;

        DECLARE @bound TABLE (PeriodKey int NOT NULL, TableDefId int NOT NULL, ColumnDefId int NOT NULL, BindingId int NOT NULL,
                              MethodologyId int NOT NULL, OutputCode nvarchar(400) NOT NULL, MatchJson nvarchar(max) NOT NULL,
                              IsActive bit NOT NULL, Doubtful bit NOT NULL);
        INSERT INTO @bound (PeriodKey, TableDefId, ColumnDefId, BindingId, MethodologyId, OutputCode, MatchJson, IsActive, Doubtful)
        SELECT s.PeriodKey, b.TableDefId, b.ColumnDefId, b.BindingId, b.MethodologyId, b.OutputCode, b.MatchJson, b.IsActive,
               CASE WHEN x.ColumnDefId IS NULL THEN 0 ELSE 1 END
          FROM @runs AS r
          JOIN @scope AS s ON s.PeriodKey = r.PeriodKey
          JOIN @binding AS b ON b.ColumnDefId = s.ColumnDefId AND b.OfACalculatedColumn = 1
          LEFT JOIN (SELECT DISTINCT c.PeriodKey, o.ColumnDefId FROM @changed AS c JOIN @binding AS o ON o.BindingId = c.BindingId) AS x
            ON x.PeriodKey = s.PeriodKey AND x.ColumnDefId = s.ColumnDefId
          LEFT JOIN @off AS o ON o.PeriodKey = s.PeriodKey AND o.BindingId = b.BindingId
         WHERE o.BindingId IS NULL
        OPTION (HASH JOIN);
        -- Months in columns: the code of the month column is the output of a methodology of the table. BindingId 0 stands for it.
        DECLARE @monthColumn TABLE (TableDefId int NOT NULL, ColumnDefId int NOT NULL, Code nvarchar(400) NOT NULL);
        INSERT INTO @monthColumn (TableDefId, ColumnDefId, Code)
        SELECT cd.TableDefId, cd.Id, cd.Code
          FROM (SELECT DISTINCT TableDefId, OutputCode FROM @number) AS n
          JOIN cfg.TableDef AS td ON td.Id = n.TableDefId AND td.LayoutKind = {(int)Domain.Enums.TableLayoutKind.MonthsInColumns}
          JOIN cfg.ColumnDef AS cd WITH (FORCESEEK (UQ_ColumnDef (TableDefId, Code)))
            ON cd.TableDefId = td.Id AND cd.Code = n.OutputCode AND cd.IsMonthColumn = 1
               AND cd.DataType <> {(int)Domain.Enums.CellDataType.Calculated}
        OPTION (LOOP JOIN, FORCE ORDER);
        -- A methodology counts there while the table has an active binding of it; doubtful when none of them stands since the submission.
        -- Asked first: a sheet without month columns would leave a plan for no rows, sixteen times the work for the next one.
        IF EXISTS (SELECT 1 FROM @monthColumn)
        INSERT INTO @bound (PeriodKey, TableDefId, ColumnDefId, BindingId, MethodologyId, OutputCode, MatchJson, IsActive, Doubtful)
        SELECT n.PeriodKey, n.TableDefId, c.ColumnDefId, 0, n.MethodologyId, n.OutputCode, N'{"{}"}', o.IsActive,
               CASE WHEN o.Switched = 1 AND o.Stands = 0 THEN 1 ELSE 0 END
          FROM (SELECT DISTINCT PeriodKey, TableDefId, MethodologyId, OutputCode FROM @number) AS n
          JOIN @monthColumn AS c ON c.TableDefId = n.TableDefId AND c.Code = n.OutputCode
          JOIN @scope AS s ON s.PeriodKey = n.PeriodKey AND s.ColumnDefId = c.ColumnDefId
         CROSS APPLY (SELECT MAX(CAST(b.IsActive AS int)) AS IsActive, MAX(ISNULL(CAST(x.Switched AS int), 0)) AS Switched,
                             MAX(CASE WHEN b.IsActive = 1 AND ISNULL(x.Switched, 0) = 0 THEN 1 ELSE 0 END) AS Stands
                        FROM @binding AS b
                        LEFT JOIN @changed AS x ON x.PeriodKey = n.PeriodKey AND x.BindingId = b.BindingId
                       WHERE b.TableDefId = n.TableDefId AND b.MethodologyId = n.MethodologyId
                         AND NOT EXISTS (SELECT 1 FROM @off AS f WHERE f.PeriodKey = n.PeriodKey AND f.BindingId = b.BindingId)) AS o
         WHERE o.IsActive IS NOT NULL;

        DECLARE @candidate TABLE (PeriodKey int NOT NULL, TableInstanceId bigint NOT NULL, RowKey nvarchar(400) NOT NULL, ColumnDefId int NOT NULL,
                                  BindingId int NOT NULL, MatchJson nvarchar(max) NOT NULL, IsActive bit NOT NULL, Doubtful bit NOT NULL,
                                  Submitted decimal(34,16) NULL, SubmittedKind tinyint NOT NULL, Present decimal(34,16) NULL, PresentKind tinyint NOT NULL);
        INSERT INTO @candidate (PeriodKey, TableInstanceId, RowKey, ColumnDefId, BindingId, MatchJson, IsActive, Doubtful, Submitted, SubmittedKind, Present, PresentKind)
        SELECT n.PeriodKey, n.TableInstanceId, n.RowKey, b.ColumnDefId, b.BindingId, b.MatchJson, b.IsActive, b.Doubtful,
               CASE WHEN b.BindingId = 0 THEN n.SubmittedOne ELSE n.Submitted END, CASE WHEN b.BindingId = 0 THEN n.SubmittedOneKind ELSE n.SubmittedKind END,
               CASE WHEN b.BindingId = 0 THEN n.PresentOne ELSE n.Present END, CASE WHEN b.BindingId = 0 THEN n.PresentOneKind ELSE n.PresentKind END
          FROM @number AS n
          JOIN @bound AS b ON b.PeriodKey = n.PeriodKey AND b.TableDefId = n.TableDefId AND b.MethodologyId = n.MethodologyId
                          AND b.OutputCode = n.OutputCode
        OPTION (HASH JOIN);
        -- A month column takes a result in a calculated row of the template only: in an entered row the grid shows the entered value.
        DELETE c
          FROM @candidate AS c
          JOIN @instance AS i ON i.Id = c.TableInstanceId
         WHERE c.BindingId = 0
           AND NOT EXISTS (SELECT 1 FROM cfg.RowDef AS rd
                            WHERE rd.TableDefId = i.TableDefId AND rd.RowKey = c.RowKey AND rd.IsDeleted = 0
                              AND rd.CalculationRole <> {(int)Domain.Enums.RowCalculationRole.None});

        -- Cells whose submitted number isn't known for certain: counted, not compared.
        DECLARE @doubt TABLE (PeriodKey int NOT NULL, TableInstanceId bigint NOT NULL, ColumnDefId int NOT NULL, RowKey nvarchar(400) NOT NULL,
                              PRIMARY KEY (PeriodKey, TableInstanceId, ColumnDefId, RowKey));
        INSERT INTO @doubt (PeriodKey, TableInstanceId, ColumnDefId, RowKey)
        SELECT c.PeriodKey, c.TableInstanceId, c.ColumnDefId, c.RowKey FROM @candidate AS c WHERE c.Doubtful = 1
        UNION
        SELECT c.PeriodKey, c.TableInstanceId, c.ColumnDefId, c.RowKey
          FROM @candidate AS c
          JOIN @ruleColumn AS r ON r.BindingId = c.BindingId
          JOIN @ruleChange AS x ON x.PeriodKey = c.PeriodKey AND x.ColumnDefId = r.ColumnDefId AND x.RowKey = c.RowKey;
        IF @@ROWCOUNT > 0
            DELETE c
              FROM @candidate AS c
              JOIN @doubt AS d ON d.PeriodKey = c.PeriodKey AND d.TableInstanceId = c.TableInstanceId AND d.ColumnDefId = c.ColumnDefId AND d.RowKey = c.RowKey;

        -- Every candidate of a cell that may differ: which of them the grid shows is decided by the same rule as there. And of a cell that
        -- had a number of a binding that is switched off, unless a binding for every row had one too.
        DECLARE @differs TABLE (PeriodKey int NOT NULL, TableInstanceId bigint NOT NULL, TableRowId bigint NOT NULL, RowKey nvarchar(400) NOT NULL, RowOrdinal int NOT NULL,
                                ColumnDefId int NOT NULL, BindingId int NOT NULL, MatchJson nvarchar(max) NOT NULL, IsActive bit NOT NULL,
                                Submitted decimal(34,16) NULL, SubmittedKind tinyint NOT NULL, Present decimal(34,16) NULL, PresentKind tinyint NOT NULL,
                                FinishedAt datetime2(3) NOT NULL);
        INSERT INTO @differs (PeriodKey, TableInstanceId, TableRowId, RowKey, RowOrdinal, ColumnDefId, BindingId, MatchJson, IsActive,
                              Submitted, SubmittedKind, Present, PresentKind, FinishedAt)
        SELECT c.PeriodKey, c.TableInstanceId, tr.Id, tr.RowKey, tr.Ordinal, c.ColumnDefId, c.BindingId, c.MatchJson, c.IsActive,
               c.Submitted, c.SubmittedKind, c.Present, c.PresentKind, c.FinishedAt
          FROM (SELECT v.*, r.FinishedAt,
                       MAX(CASE WHEN v.IsActive = 0 OR (v.SubmittedKind = v.PresentKind AND (v.SubmittedKind <> {KindNumber} OR v.Submitted = v.Present)) THEN 0 ELSE 1 END)
                           OVER (PARTITION BY v.TableInstanceId, v.RowKey, v.ColumnDefId) AS Differs,
                       MAX(CASE WHEN v.IsActive = 0 AND v.SubmittedKind <> {KindNone} THEN 1 ELSE 0 END)
                           OVER (PARTITION BY v.TableInstanceId, v.RowKey, v.ColumnDefId) AS HadAnother,
                       MAX(CASE WHEN v.IsActive = 1 AND v.SubmittedKind <> {KindNone} AND v.MatchJson = N'{"{}"}' THEN 1 ELSE 0 END)
                           OVER (PARTITION BY v.TableInstanceId, v.RowKey, v.ColumnDefId) AS HadItsOwn
                  FROM @candidate AS v
                  JOIN @runs AS r ON r.PeriodKey = v.PeriodKey AND r.SubmittedId IS NOT NULL) AS c
         INNER LOOP JOIN doc.TableRow AS tr
            ON tr.PeriodKey = c.PeriodKey AND tr.TableInstanceId = c.TableInstanceId AND tr.RowKey = c.RowKey AND tr.IsDeleted = 0
         WHERE c.Differs = 1 OR (c.HadAnother = 1 AND c.HadItsOwn = 0);

        SELECT c.PeriodKey, td.Code, c.TableRowId, c.RowKey, cd.Code, c.BindingId, c.MatchJson, c.Submitted, c.Present, c.FinishedAt,
               td.Ordinal, c.RowOrdinal, cd.Ordinal, c.SubmittedKind, c.PresentKind, c.TableInstanceId, c.IsActive
          FROM @differs AS c
          JOIN cfg.ColumnDef AS cd ON cd.Id = c.ColumnDefId
          JOIN cfg.TableDef AS td ON td.Id = cd.TableDefId;

        -- Months whose run of the submission isn't kept. A cell with a binding for every row shows its number; for the other cells the rule
        -- is still to be checked on the row.
        DECLARE @unknown TABLE (PeriodKey int NOT NULL, TableInstanceId bigint NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL,
                                MatchJson nvarchar(max) NOT NULL, ForEveryRow int NOT NULL);
        INSERT INTO @unknown (PeriodKey, TableInstanceId, TableRowId, ColumnDefId, MatchJson, ForEveryRow)
        SELECT c.PeriodKey, c.TableInstanceId, tr.Id, c.ColumnDefId, c.MatchJson, c.ForEveryRow
          FROM (SELECT v.*, MAX(CASE WHEN v.MatchJson = N'{"{}"}' THEN 1 ELSE 0 END) OVER (PARTITION BY v.TableInstanceId, v.RowKey, v.ColumnDefId) AS ForEveryRow
                  FROM @candidate AS v
                  JOIN @runs AS r ON r.PeriodKey = v.PeriodKey AND r.SubmittedId IS NULL
                 WHERE v.IsActive = 1) AS c
         INNER LOOP JOIN doc.TableRow AS tr
            ON tr.PeriodKey = c.PeriodKey AND tr.TableInstanceId = c.TableInstanceId AND tr.RowKey = c.RowKey AND tr.IsDeleted = 0;

        SELECT PeriodKey, TableInstanceId, TableRowId, ColumnDefId, MatchJson FROM @unknown WHERE ForEveryRow = 0;

        SELECT @full,
               (SELECT COUNT(*) FROM (SELECT DISTINCT TableInstanceId, TableRowId, ColumnDefId FROM @unknown WHERE ForEveryRow = 1) AS x)
             + (SELECT COUNT(*) FROM @doubt AS d
                 INNER LOOP JOIN doc.TableRow AS tr
                    ON tr.PeriodKey = d.PeriodKey AND tr.TableInstanceId = d.TableInstanceId AND tr.RowKey = d.RowKey AND tr.IsDeleted = 0);
        """;

    /// <summary>
    /// The records of the journal (<c>i</c>) in the months <c>m</c> and the columns of <paramref name="scope"/> (<c>s</c>): one index knows
    /// the month and the origin, another one the column, and both the moment and the number of the record. No record is read for it.
    /// </summary>
    /// <param name="scope">Table with <c>PeriodKey</c> and <c>ColumnDefId</c>.</param>
    /// <param name="since">From which moment on.</param>
    private static string RecordsOf(string scope, string since) => $"""
        INNER LOOP JOIN aud.CellChange AS i WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                    ON i.DocumentId = @documentId AND i.PeriodKey = m.PeriodKey AND i.ChangedAt > @since AND {since}
                       AND i.Origin NOT IN (N'CalcError', N'CalcErrorResolved')
                 INNER HASH JOIN aud.CellChange AS k WITH (FORCESEEK (IX_CellChange_Cell (DocumentId)))
                    ON k.DocumentId = @documentId AND k.ChangedAt > @since AND k.ChangedAt = i.ChangedAt AND k.Id = i.Id
                 INNER HASH JOIN {scope} AS s ON s.PeriodKey = i.PeriodKey AND s.ColumnDefId = k.ColumnDefId
        """;

    private const int KindNone = 0;
    private const int KindNumber = 1;
    private const int KindUnclear = 2;

    /// <summary>
    /// What one of the two runs gives a cell, for <c>@number</c>. A bound column: the sum of the substances, each of which has one number
    /// (<c>CalculatedResultMatching</c>); a month column: one number (<c>MonthRowResultOverlay</c>).
    /// </summary>
    private static string NumberOf(int ofSubmission)
    {
        string Own(string column) => $"CASE WHEN n.OfSubmission = {ofSubmission} THEN n.{column} END";
        var none = $"COUNT({Own("Lo")}) = 0";
        return $"""
            SUM({Own("Lo")}),
                           CASE WHEN {none} THEN {KindNone}
                                WHEN MAX(CASE WHEN n.OfSubmission = {ofSubmission} AND (n.Lo <> n.Hi OR n.LoUnit <> n.HiUnit) THEN 1 ELSE 0 END) = 1 THEN {KindUnclear}
                                ELSE {KindNumber} END,
                           MIN({Own("Lo")}),
                           CASE WHEN {none} THEN {KindNone}
                                WHEN MIN({Own("Lo")}) <> MAX({Own("Hi")}) OR MIN({Own("LoUnit")}) <> MAX({Own("HiUnit")}) THEN {KindUnclear}
                                ELSE {KindNumber} END
            """;
    }

    /// <summary>
    /// Whether anything can have changed: records of the journal and the present run, per month; both only grow, so the same numbers mean
    /// the same answer. The rows, of which one may be deleted; and the bindings of the sheet's tables with their rules. Indexes are read,
    /// no record.
    /// </summary>
    /// <remarks>
    /// The bindings themselves are read, not their history: a published script writes bindings too and leaves no record of its own there.
    /// The revision of the dependency graph (<c>MethodologyRegistryEdges</c>) wouldn't do: it is one for all templates and doesn't see a
    /// changed rule. The sum of the digests doesn't depend on the order.
    /// </remarks>
    internal const string ChangedMarkSql = """
        -- The columns are of one sheet, in one or two versions of the template. By variables: as a part of the query below it scanned all
        -- columns, 595 pages instead of 5.
        DECLARE @low int, @high int;
        SELECT @low = MIN(CAST(x.[value] AS int)), @high = MAX(CAST(x.[value] AS int))
          FROM OPENJSON(@months) WITH (c nvarchar(max) AS JSON) AS m
         CROSS APPLY OPENJSON(m.c) AS x;
        DECLARE @sheet int = (SELECT o.SheetDefId FROM cfg.ColumnDef AS c JOIN cfg.TableDef AS o ON o.Id = c.TableDefId WHERE c.Id = @low);
        DECLARE @other int = (SELECT o.SheetDefId FROM cfg.ColumnDef AS c JOIN cfg.TableDef AS o ON o.Id = c.TableDefId WHERE c.Id = @high);
        DECLARE @table TABLE (Id int NOT NULL PRIMARY KEY);
        INSERT INTO @table (Id) SELECT t.Id FROM cfg.TableDef AS t WHERE t.SheetDefId IN (@sheet, @other);
        DECLARE @bindings bigint, @digest decimal(38,0), @ruled int, @year bigint = 0;
        SELECT @bindings = COUNT_BIG(*), @ruled = MAX(CASE WHEN b.MatchJson <> N'{}' THEN 1 ELSE 0 END),
               @digest = SUM(CAST(CAST(HASHBYTES('SHA2_256', CONCAT(b.Id, N':', b.IsActive, N':', b.MatchJson)) AS bigint) AS decimal(38,0)))
          FROM @table AS t
         INNER LOOP JOIN cfg.CalculationBinding AS b WITH (FORCESEEK (IX_CalculationBinding_Table (TableDefId)))
            ON b.TableDefId = t.Id;

        -- A rule may ask for a column that a year sheet keeps in another month, one the reader doesn't see or that isn't submitted:
        -- the records of the whole year. A sheet without rules doesn't pay for it.
        IF @ruled = 1
            SELECT @year = COUNT_BIG(*)
              FROM (SELECT DISTINCT m.p / 100 * 100 + n.v AS PeriodKey
                      FROM OPENJSON(@months) WITH (p int) AS m
                     CROSS JOIN (VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11),(12)) AS n (v)) AS y
             INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                ON c.DocumentId = @documentId AND c.PeriodKey = y.PeriodKey AND c.ChangedAt > @since;

        SELECT m.p,
               (SELECT COUNT_BIG(*)
                  FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                 WHERE c.DocumentId = @documentId AND c.PeriodKey = m.p AND c.ChangedAt > @since AND c.ChangedAt > m.s),
               (SELECT MAX(r.Id) FROM calc.CalculationRun AS r
                 WHERE r.ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = @documentId)
                   AND r.PeriodKey = m.p AND r.Status = N'Current' AND (r.DocumentId = @documentId OR r.DocumentId IS NULL)),
               (SELECT COUNT_BIG(*)
                  FROM @table AS t
                 INNER LOOP JOIN doc.TableInstance AS ti WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId, TableDefId)))
                    ON ti.PeriodKey = m.p AND ti.DocumentId = @documentId AND ti.TableDefId = t.Id
                 INNER LOOP JOIN doc.TableRow AS tr WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
                    ON tr.PeriodKey = ti.PeriodKey AND tr.TableInstanceId = ti.Id AND tr.IsDeleted = 0
                 WHERE ti.SheetCopyId = @copy OR (ti.SheetCopyId IS NULL AND @copy IS NULL))
          FROM OPENJSON(@months) WITH (p int, s datetime2(3)) AS m
         ORDER BY m.p;

        SELECT @bindings, ISNULL(@digest, 0), @year;
        """;

    /// <inheritdoc />
    public async Task<ChangedCells> ReadChangedCellsAsync(
        long documentId, long? sheetCopyId, IReadOnlyList<SubmittedMonthColumns> months, int window, CancellationToken ct,
        MonthOfKeptRows? kept = null)
    {
        ArgumentNullException.ThrowIfNull(months);
        if (months.Count == 0 && kept is null)
        {
            return new ChangedCells([], false, [], new Dictionary<long, IReadOnlyDictionary<string, string?>>(), 0);
        }

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await using var command = connection.CreateCommand();
        command.Parameters.Add("@documentId", SqlDbType.BigInt).Value = documentId;
        command.Parameters.Add("@copy", SqlDbType.BigInt).Value = (object?)sheetCopyId ?? DBNull.Value;
        command.Parameters.Add("@window", SqlDbType.Int).Value = window;
        // Month, its columns, its own submission, and the moment its records are looked at from.
        var looked = months.Where(m => m.PeriodKey != kept?.PeriodKey)
            .Select(m => (m.PeriodKey, m.ColumnDefIds, Own: (DateTime?)m.SubmittedAt, From: m.SubmittedAt)).ToList();
        if (kept is not null)
        {
            var own = months.FirstOrDefault(m => m.PeriodKey == kept.PeriodKey)?.SubmittedAt;
            var from = kept.Rows.Select(r => r.SubmittedAt).Append(own).Min()
                       ?? throw new ArgumentException("No month of the kept rows is submitted.", nameof(kept));
            looked.Add((kept.PeriodKey, kept.ColumnDefIds, own, from));
        }

        AddMoment(command, "@since", looked.Min(m => m.From));
        var scope = JsonSerializer.Serialize(looked.OrderBy(m => m.PeriodKey).Select(m => new
        {
            p = m.PeriodKey,
            s = Text(m.From),
            o = Text(m.Own),
            c = m.ColumnDefIds.Distinct().Order(),
        }));
        command.Parameters.Add("@months", SqlDbType.NVarChar, -1).Value = scope;
        var rows = kept is null ? null : JsonSerializer.Serialize(kept.Rows.Select(r => new { t = r.TableDefId, k = r.RowKey, s = Text(r.SubmittedAt) }));
        command.Parameters.Add("@rows", SqlDbType.NVarChar, -1).Value = (object?)rows ?? DBNull.Value;

        // The mark first: what is written between the two reads makes the kept answer newer than its key, never older. Everybody asks for an
        // own mark, also while another one reads: only so does nobody get a state from before their own save.
        await connection.OpenAsync(ct).ConfigureAwait(false);
        var (key, yearRecords) = await MarkAsync(command, $"{documentId}:{sheetCopyId}:{window}:{scope}:{rows}", ct).ConfigureAwait(false);
        await connection.CloseAsync().ConfigureAwait(false);
        return changedCells is null
            ? await ReadAsync().ConfigureAwait(false)
            : await changedCells.GetOrReadAsync(key, yearRecords, ReadAsync, ct).ConfigureAwait(false);

        static string? Text(DateTime? moment) => moment?.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);

        async Task<ChangedCells> ReadAsync()
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            command.CommandText = ChangedStoredSql + ChangedResultsOfSheetSql;
            var (read, ruled) = await ReadChangedAsync(command, ct).ConfigureAwait(false);
            await connection.CloseAsync().ConfigureAwait(false);
            return read with { RowTexts = await RowTextsAsync(ruled, ct).ConfigureAwait(false) };
        }
    }

    /// <summary>The key of the answer: a digest, the list of the columns is long.</summary>
    private static async Task<(string Key, long YearRecords)> MarkAsync(SqlCommand command, string scope, CancellationToken ct)
    {
        command.CommandText = ChangedMarkSql;
        var mark = new StringBuilder(scope);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            mark.Append(CultureInfo.InvariantCulture, $"|{reader.GetInt32(0)}:{reader.GetInt64(1)}:{(reader.IsDBNull(2) ? 0L : reader.GetInt64(2))}:{reader.GetInt64(3)}");
        }

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        mark.Append(CultureInfo.InvariantCulture, $"|b{reader.GetInt64(0)}:{reader.GetDecimal(1)}");
        return (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(mark.ToString()))), reader.GetInt64(2));
    }

    /// <summary>
    /// Texts of the rows whose binding has a rule, as the grid and the calculation see them: <see cref="ICellStore"/> brings a column kept
    /// in another month of the year together with the row. One read per month that has such a row, for all its tables.
    /// </summary>
    private async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, string?>>> RowTextsAsync(
        IReadOnlyCollection<(int PeriodKey, long TableInstanceId, long TableRowId)> ruled, CancellationToken ct)
    {
        var texts = new Dictionary<long, IReadOnlyDictionary<string, string?>>();
        foreach (var month in ruled.GroupBy(r => r.PeriodKey))
        {
            var store = cells ?? throw new InvalidOperationException("A binding with a rule needs the store of the cells.");
            var slices = await store
                .ReadSlicesOfRowsAsync(
                    [.. month.Select(r => r.TableInstanceId).Distinct()], new PeriodKey(month.Key), month.Select(r => r.TableRowId).ToHashSet(), ct)
                .ConfigureAwait(false);
            foreach (var row in slices.Values.SelectMany(cellsOfTable => cellsOfTable).GroupBy(c => c.Address.TableRowId))
            {
                texts[row.Key] = row.ToDictionary(
                    c => c.Address.ColumnDefId.ToString(CultureInfo.InvariantCulture), c => MethodologyRuleMatcher.Text(c.Value), StringComparer.Ordinal);
            }
        }

        return texts;
    }

    private static async Task<(ChangedCells Read, IReadOnlyCollection<(int PeriodKey, long TableInstanceId, long TableRowId)> Ruled)> ReadChangedAsync(
        SqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var stored = new List<ChangedStoredCell>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            stored.Add(new ChangedStoredCell(
                reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), TextOrNull(4), Utc(5), TextOrNull(6),
                (reader.GetInt32(7), reader.GetInt32(8), reader.GetInt32(9))));
        }

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var results = new List<ResultCandidate>();
        var ruled = new HashSet<(int PeriodKey, long TableInstanceId, long TableRowId)>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            results.Add(new ResultCandidate(
                reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5),
                reader.GetString(6), NumberOrNull(7), NumberOrNull(8), Utc(9),
                (reader.GetInt32(10), reader.GetInt32(11), reader.GetInt32(12)),
                reader.GetByte(13) == KindUnclear, reader.GetByte(14) == KindUnclear, reader.GetBoolean(16)));
            if (!CalculatedResultMatching.IsCatchAll(reader.GetString(6)))
            {
                ruled.Add((reader.GetInt32(0), reader.GetInt64(15), reader.GetInt64(2)));
            }
        }

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var toCheck = new List<RuledResult>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            toCheck.Add(new RuledResult(reader.GetInt64(2), reader.GetInt32(3), reader.GetString(4)));
            ruled.Add((reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2)));
        }

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return (
            new ChangedCells(
                stored, reader.GetBoolean(0), results, new Dictionary<long, IReadOnlyDictionary<string, string?>>(), reader.GetInt32(1), toCheck),
            ruled);

        string? TextOrNull(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        decimal? NumberOrNull(int i) => reader.IsDBNull(i) ? null : reader.GetDecimal(i);
        DateTime Utc(int i) => DateTime.SpecifyKind(reader.GetDateTime(i), DateTimeKind.Utc);
    }
}
