// src/Ecr.Infrastructure/Persistence/SharedReadChangesReader.cs
using System.Data;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <inheritdoc cref="ISharedReadChanges"/>
/// <remarks>
/// One command. The keys of the records come from the indexes of the journals (document, month, moment) and are counted before a record is
/// looked up, so a long journal costs index entries and not records. The journal keeps the column ids of the template version of its moment:
/// after a move to another version they are found again by the codes of sheet, table and column, or by the rename the move wrote down (F344); one that
/// has neither makes the answer unknown.
/// <para>
/// The records of the calculation are left out before they are counted, unless a calculated column is asked for; then only those of such a column
/// count: a year with many calculated numbers has thousands of them after some calculations. Those of one calculation have one moment and stand
/// side by side, so they are read by their moments: the moments cost pages, and not the records.
/// </para>
/// <para>
/// Every table variable costs 250 pages for each question, with a key 550: the catalogue of tempdb. So there are few.
/// </para>
/// </remarks>
public sealed partial class SharedReadChangesReader(EcrDbContext db) : ISharedReadChanges
{
    /// <summary>The most records of values and rows together that are compared; with more the answer is unknown.</summary>
    internal const int MaxRecords = 2_000;

    /// <summary>The most records of the calculation whose column is looked at, whatever it is; with more the answer is unknown.</summary>
    internal const int MaxCalculated = 10_000;

    /// <summary>The most moments at which the calculation wrote; with more the answer is unknown.</summary>
    internal const int MaxCalculations = 1_000;

    /// <summary>The most lines of an answer: a deleted row is one record, but one line for each asked column.</summary>
    internal const int MaxAnswer = 20_000;

    private const byte UnknownLine = 0;
    private const byte CellLine = 1;
    private const byte FormulaLine = 2;

    /// <summary>
    /// Whether the sheet <c>s</c> was approved while the calculation <c>r</c> ran: then it was left out, and the calculation doesn't say so. The state
    /// alone doesn't know it any more after the sheet was returned and approved again.
    /// </summary>
    /// <remarks>
    /// ⛔ The approvals, and the calculation itself, are found by the document whatever the statistics say. With a plan made while the tables were small the
    /// server read all of them at every question: 3,232 pages instead of 21 with 1,650 calculations and 1,320 approvals.
    /// </remarks>
    private static readonly string WasApproved = $"""
        (EXISTS (SELECT 1
                   FROM wf.ApprovalState AS st WITH (FORCESEEK (UQ_ApprovalState (DocumentId, SheetDefId, PeriodKey, SheetCopyId)))
                  WHERE st.DocumentId = @document AND st.PeriodKey = @period AND st.SheetDefId = s.Id AND st.SheetCopyId IS NULL
                    AND st.ApprovedAt <= COALESCE(r.FinishedAt, r.StartedAt) AND (st.Status = {(byte)DocumentStatus.Approved} OR st.ReopenedAt > r.StartedAt))
         OR ISNULL((SELECT TOP (1) ev.ToStatus
                      FROM wf.ApprovalEvent AS ev WITH (FORCESEEK (IX_ApprovalEvent_Document (DocumentId, PeriodKey, At)))
                     WHERE ev.DocumentId = @document AND ev.PeriodKey = @period AND ev.SheetDefId = s.Id AND ev.SheetCopyId IS NULL
                       AND ev.At <= COALESCE(r.FinishedAt, r.StartedAt)
                     ORDER BY ev.At DESC, ev.Id DESC), 0) = {(byte)DocumentStatus.Approved})
        """;

    /// <summary>
    /// When the sheet <c>s</c> was calculated in the first month, for a <c>VALUES</c>: the moment, whether it is one of a calculation, whether it
    /// is exact. A calculation after the approval is no answer, but it may know the moment of a sheet it left out, and what the calculation before the
    /// approval knew of all sheets.
    /// </summary>
    /// <remarks>Only the current calculation is asked: the ones before it are removed soon, and no index finds them.</remarks>
    private static readonly string Moments = $"""
        (s.At, 0, 0), (d.CreatedAt, 0, 1), ({FullCalculation.RecordedOfSheet("r", "s.Id")}, 1, 0),
                                     (CASE WHEN NOT {WasApproved} THEN {FullCalculation.SinceOfSheet("r", "s.Id")} END, 1, 0),
                                     ({FullCalculation.RecordedBeforeApproval("r", "@sheet", "s.Id")}, 1, 0)
        """;

    /// <summary>The moments at which the calculation wrote, with their records: one more record than the limit at the most.</summary>
    private const string Calculations = $"""
        SELECT TOP (@moments + 1) k.ChangedAt, MIN(k.Id) AS FirstId, MAX(k.Id) AS LastId, COUNT(*) AS N
                          FROM (SELECT TOP (@scan + 1) n.ChangedAt, n.Id
                                  FROM aud.CellChange AS n WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                                 WHERE n.DocumentId = @document AND n.PeriodKey = @period AND n.ChangedAt >= @first
                                   AND n.Origin = N'{CellChangeOrigins.Recalculation}'
                                 ORDER BY n.ChangedAt) AS k
                         GROUP BY k.ChangedAt
        """;

    /// <summary>The records <c>c</c> of such a moment <c>p</c>, for a join. ⛔ The journal itself, where they stand side by side: by its
    /// index each of them is looked up for itself, two or three pages a record.</summary>
    private const string CalculatedRecords = $"""
        aud.CellChange AS c WITH (FORCESEEK (PK_CellChange (ChangedAt, Id))) ON c.ChangedAt = p.ChangedAt AND c.Id BETWEEN p.FirstId AND p.LastId
                                                  AND c.DocumentId = @document AND c.PeriodKey = @period AND c.Origin = N'{CellChangeOrigins.Recalculation}'
        """;

    // ⛔ What a column is, and its namesake in the version of the question, are found by their keys. With a plan made while the tables were small the server read
    // the columns of ALL template versions for each column of a record: with 300 versions 1,025,239 pages and 57 s instead of 110 pages for five columns.
    private const string ColumnById = "WITH (FORCESEEK (PK_ColumnDef (Id)))";
    private const string TableById = "WITH (FORCESEEK (PK_TableDef (Id)))";
    private const string SheetById = "WITH (FORCESEEK (PK_SheetDef (Id)))";
    private const string SheetByCode = "WITH (FORCESEEK (UQ_SheetDef (TemplateVersionId, Code)))";
    private const string TableByCode = "WITH (FORCESEEK (UQ_TableDef (SheetDefId, Code)))";
    private const string ColumnByCode = "WITH (FORCESEEK (UQ_ColumnDef (TableDefId, Code)))";
    private const string ColumnOfTable = "WITH (FORCESEEK (UQ_ColumnDef (TableDefId)))";

    private static readonly string Sql = $"""
        SET NOCOUNT ON;
        DECLARE @unknown bit = 0;
        DECLARE @project int = (SELECT pd.ProjectId FROM doc.Document AS pd WHERE pd.Id = @document);
        DECLARE @known datetime2(3), @calculatedAt datetime2(3), @first datetime2(3) = @from, @written int = 0, @times int = 0;
        DECLARE @c TABLE (Id int NOT NULL PRIMARY KEY, Calculated bit NOT NULL, Since datetime2(3) NOT NULL);
        DECLARE @t TABLE (SheetDefId int NOT NULL, At datetime2(3) NOT NULL, IsRun bit NOT NULL, IsExact bit NOT NULL);
        DECLARE @k TABLE (IsRow bit NOT NULL, ChangedAt datetime2(3) NOT NULL, Id bigint NOT NULL);
        DECLARE @w TABLE (TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, ChangedAt datetime2(3) NOT NULL, Id bigint NOT NULL,
                          RowKey nvarchar(100) NOT NULL, Was nvarchar(1000) NULL, IsNow nvarchar(1000) NULL, ByCalculation bit NOT NULL);
        DECLARE @r TABLE (TableRowId bigint NOT NULL PRIMARY KEY, RowKey nvarchar(100) NOT NULL, TableDefId int NOT NULL,
                          TableInstanceId bigint NOT NULL, IsNew bit NOT NULL, IsGone bit NOT NULL);
        -- Kind: 0 - a column of a record that is compared, 1 - a table of a row, 2 - a column of any record of the calculation.
        DECLARE @m TABLE (Kind tinyint NOT NULL, Was int NOT NULL, IsNow int NULL, PRIMARY KEY (Kind, Was));
        INSERT INTO @c (Id, Calculated, Since)
        SELECT j.Id, MAX(j.Calculated), @from
          FROM (SELECT CAST(e.[value] AS int) AS Id, 0 AS Calculated FROM OPENJSON(@entered) AS e
                UNION ALL SELECT CAST(e.[value] AS int), 1 FROM OPENJSON(@calculated) AS e) AS j
         GROUP BY j.Id;
        DECLARE @version int;
        SELECT TOP (1) @version = s.TemplateVersionId
          FROM @c AS c
          JOIN cfg.ColumnDef AS d {ColumnById} ON d.Id = c.Id
          JOIN cfg.TableDef AS t {TableById} ON t.Id = d.TableDefId
          JOIN cfg.SheetDef AS s {SheetById} ON s.Id = t.SheetDefId
        OPTION (LOOP JOIN, FORCE ORDER);
        DECLARE @byCalculation bit = CASE WHEN EXISTS (SELECT 1 FROM @c WHERE Calculated = 1) THEN 1 ELSE 0 END;

        -- When the sheets were calculated before the approval. The clock of the worker may be behind, so its moment has to be a little earlier.
        INSERT INTO @t (SheetDefId, At, IsRun, IsExact)
        SELECT s.Id, v.At, v.IsRun, v.IsExact
          FROM OPENJSON(@sheets) WITH (Id int '$.{nameof(SharedReadSheet.SheetDefId)}', At datetime2(3) '$.{nameof(SharedReadSheet.SubmittedAt)}') AS s
          JOIN doc.Document AS d ON d.Id = @document
          LEFT JOIN calc.CalculationRun AS r WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                             ON r.ProjectId = d.ProjectId AND r.PeriodKey = @period AND r.DocumentId = d.Id
                                            AND r.Status = N'{CalculationRun.CurrentStatus}'
         CROSS APPLY (VALUES {Moments}) AS v(At, IsRun, IsExact)
         WHERE v.IsExact = 1 OR v.At <= IIF(v.IsRun = 1, DATEADD(SECOND, -@margin, @from), @from)
        OPTION (LOOP JOIN);

        -- The last calculation the number is known from (a). A submission and a calculation of one sheet read what the other sheets hold, so another
        -- sheet counts with what it was before that (b), or with the same calculation; a longer way through the sheets only with the same one. The
        -- oldest of the sheets decides, as the number may come through any of them. Against a registry and a number of another sheet (@known) also
        -- a calculation counts from a little earlier, against a lost job (@calculatedAt) not: that is written by the worker as the calculation is.
        SELECT @known = MAX(x.Known), @calculatedAt = MAX(x.Calculated)
          FROM @t AS a
         CROSS APPLY (SELECT MIN(ISNULL(o.Known, '0001-01-01')) AS Known, MIN(ISNULL(o.Calculated, '0001-01-01')) AS Calculated
                        FROM (SELECT DISTINCT e.SheetDefId AS Id FROM @t AS e) AS s
                       OUTER APPLY (SELECT MAX(IIF(b.IsExact = 1, b.At, DATEADD(SECOND, -@margin, b.At))) AS Known,
                                           MAX(IIF(b.IsExact = 1 OR b.IsRun = 1, b.At, DATEADD(SECOND, -@margin, b.At))) AS Calculated
                                      FROM @t AS b
                                     WHERE b.SheetDefId = s.Id
                                       AND (b.IsExact = 1 OR (b.At = a.At AND (s.Id = @sheet OR (a.IsRun = 1 AND b.IsRun = 1)))
                                            OR (@far = 0 AND s.Id <> @sheet AND b.At <= DATEADD(SECOND, -@margin, a.At)))) AS o) AS x
         WHERE a.SheetDefId = @sheet;

        -- A number without a month on another sheet is calculated with that sheet alone too, and the number that reads it is not: every record of it
        -- since the number itself was calculated counts. On its own sheet both are calculated together, unless a number of another sheet stands between.
        UPDATE c
           SET Since = IIF(@known < @from, @known, IIF(@known IS NULL, '0001-01-01', @from))
          FROM @c AS c
          JOIN cfg.ColumnDef AS d {ColumnById} ON d.Id = c.Id
          JOIN cfg.TableDef AS t {TableById} ON t.Id = d.TableDefId
         WHERE c.Calculated = 1 AND (t.SheetDefId <> @sheet OR EXISTS (SELECT 1 FROM @t AS e WHERE e.SheetDefId <> @sheet))
        OPTION (LOOP JOIN);
        SELECT @first = MIN(c.Since) FROM @c AS c HAVING COUNT(*) > 0;

        -- A lost job of formulas: values are there that no number was calculated with.
        IF EXISTS (SELECT 1
                     FROM aud.RowChange AS lost WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                    WHERE lost.DocumentId = @document AND lost.PeriodKey = @period AND lost.Origin = N'{CellChangeOrigins.FormulasNotWorkedOut}'
                      AND lost.ChangedAt >= ISNULL(@calculatedAt, '0001-01-01') AND lost.ChangedAt <= DATEADD(SECOND, @margin, @from))
            SET @unknown = 1;

        IF @unknown = 0 AND EXISTS (SELECT 1 FROM @c)
        BEGIN
            -- Whole months of the journal go to the archive. Without the right to read it: nothing younger than the least depth goes there.
            IF HAS_PERMS_BY_NAME(N'arc.AuditCellChange', N'OBJECT', N'SELECT') = 1
            BEGIN
                IF EXISTS (SELECT 1 FROM arc.AuditCellChange AS a WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                            WHERE a.DocumentId = @document AND a.PeriodKey = @period AND a.ChangedAt >= @first)
                    SET @unknown = 1;
            END
            ELSE IF @first < DATEADD(MONTH, -@archived, SYSUTCDATETIME())
                SET @unknown = 1;

            IF @unknown = 0
            BEGIN
                INSERT INTO @k (IsRow, ChangedAt, Id)
                SELECT TOP (@rows + 1) x.IsRow, x.ChangedAt, x.Id
                  FROM (SELECT CAST(0 AS bit) AS IsRow, c.ChangedAt, c.Id
                          FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                         WHERE c.DocumentId = @document AND c.PeriodKey = @period AND c.ChangedAt >= @from
                           AND c.Origin NOT IN (N'{CellChangeOrigins.CalcError}', N'{CellChangeOrigins.CalcErrorResolved}', N'{CellChangeOrigins.Recalculation}')
                        UNION ALL
                        SELECT CAST(1 AS bit), r.ChangedAt, r.Id
                          FROM aud.RowChange AS r WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                         WHERE r.DocumentId = @document AND r.PeriodKey = @period AND r.ChangedAt >= @from) AS x;
                IF @@ROWCOUNT > @rows SET @unknown = 1;
            END

            -- What the calculation wrote: a year has thousands of such records, and the index of the journal doesn't know their column. So the column
            -- is read for a limited number of them, and only those of an asked one are compared and counted. A column of an older version that has no
            -- namesake makes the answer unknown: nobody knows what became of it.
            IF @unknown = 0 AND @byCalculation = 1
            BEGIN
                SELECT @written = SUM(p.N), @times = COUNT(*) FROM ({Calculations}) AS p;
                IF @written > @scan OR @times > @moments SET @unknown = 1;
            END

            IF @unknown = 0 AND @written > 0
            BEGIN
                INSERT INTO @m (Kind, Was, IsNow)
                SELECT 2, o.Id, IIF(s.TemplateVersionId = @version, d.Id, n.Id)
                  FROM (SELECT DISTINCT TOP (@scan) c.ColumnDefId AS Id     -- TOP: first the few columns, then what they are
                          FROM ({Calculations}) AS p
                          JOIN {CalculatedRecords}) AS o
                  JOIN cfg.ColumnDef AS d {ColumnById} ON d.Id = o.Id
                  JOIN cfg.TableDef AS t {TableById} ON t.Id = d.TableDefId
                  JOIN cfg.SheetDef AS s {SheetById} ON s.Id = t.SheetDefId
                  LEFT JOIN cfg.SheetDef AS s2 {SheetByCode} ON s2.TemplateVersionId = @version AND s2.Code = s.Code
                  LEFT JOIN cfg.TableDef AS t2 {TableByCode} ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
                  LEFT JOIN cfg.ColumnDef AS n {ColumnByCode} ON n.TableDefId = t2.Id AND n.Code = d.Code AND n.IsDeleted = 0
                OPTION (LOOP JOIN);
                {FollowRenamesOfColumns(2)}
                IF EXISTS (SELECT 1 FROM @m WHERE IsNow IS NULL) SET @unknown = 1;
                ELSE IF EXISTS (SELECT 1 FROM @m AS m JOIN @c AS a ON a.Id = m.IsNow AND a.Calculated = 1)
                BEGIN
                    INSERT INTO @k (IsRow, ChangedAt, Id)
                    SELECT TOP (@rows + 1) 0, c.ChangedAt, c.Id
                      FROM ({Calculations}) AS p
                      JOIN {CalculatedRecords}
                      JOIN @m AS m ON m.Kind = 2 AND m.Was = c.ColumnDefId
                      JOIN @c AS a ON a.Id = m.IsNow AND a.Calculated = 1 AND a.Since <= c.ChangedAt
                    OPTION (LOOP JOIN);
                    IF (SELECT COUNT(*) FROM @k) > @rows SET @unknown = 1;
                END
            END
        END

        IF @unknown = 0 AND EXISTS (SELECT 1 FROM @k)
        BEGIN
            INSERT INTO @w (TableRowId, ColumnDefId, ChangedAt, Id, RowKey, Was, IsNow, ByCalculation)
            SELECT c.TableRowId, c.ColumnDefId, c.ChangedAt, c.Id, c.RowKey, c.OldValue, c.NewValue,
                   CASE WHEN c.Origin = N'{CellChangeOrigins.Recalculation}' THEN 1 ELSE 0 END
              FROM @k AS k
              JOIN aud.CellChange AS c ON c.ChangedAt = k.ChangedAt AND c.Id = k.Id
             WHERE k.IsRow = 0
            OPTION (LOOP JOIN);

            -- A record without a row is a mark "out of date", not a row.
            INSERT INTO @r (TableRowId, RowKey, TableDefId, TableInstanceId, IsNew, IsGone)
            SELECT x.TableRowId, x.RowKey, x.TableDefId, x.TableInstanceId,
                   CASE WHEN x.FirstAction = {(byte)RowChangeAction.Added} THEN 1 ELSE 0 END,
                   CASE WHEN x.Action = {(byte)RowChangeAction.Deleted} THEN 1 ELSE 0 END
              FROM (SELECT r.TableRowId, r.RowKey, r.TableDefId, r.TableInstanceId, r.Action,
                           FIRST_VALUE(r.Action) OVER (PARTITION BY r.TableRowId ORDER BY r.ChangedAt, r.Id ROWS UNBOUNDED PRECEDING) AS FirstAction,
                           ROW_NUMBER() OVER (PARTITION BY r.TableRowId ORDER BY r.ChangedAt DESC, r.Id DESC) AS N
                      FROM @k AS k
                      JOIN aud.RowChange AS r ON r.ChangedAt = k.ChangedAt AND r.Id = k.Id
                     WHERE k.IsRow = 1 AND r.TableRowId <> 0) AS x
             WHERE x.N = 1
            OPTION (LOOP JOIN);

            INSERT INTO @m (Kind, Was, IsNow)
            SELECT 0, o.Id, o.Id FROM (SELECT DISTINCT w.ColumnDefId AS Id FROM @w AS w) AS o WHERE EXISTS (SELECT 1 FROM @c AS c WHERE c.Id = o.Id);
            INSERT INTO @m (Kind, Was, IsNow)
            SELECT 0, d.Id, n.Id
              FROM (SELECT DISTINCT w.ColumnDefId AS Id FROM @w AS w) AS o
              JOIN cfg.ColumnDef AS d {ColumnById} ON d.Id = o.Id AND NOT EXISTS (SELECT 1 FROM @c AS c WHERE c.Id = o.Id)
              JOIN cfg.TableDef AS t {TableById} ON t.Id = d.TableDefId
              JOIN cfg.SheetDef AS s {SheetById} ON s.Id = t.SheetDefId AND s.TemplateVersionId <> @version
              LEFT JOIN cfg.SheetDef AS s2 {SheetByCode} ON s2.TemplateVersionId = @version AND s2.Code = s.Code
              LEFT JOIN cfg.TableDef AS t2 {TableByCode} ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
              LEFT JOIN cfg.ColumnDef AS n {ColumnByCode} ON n.TableDefId = t2.Id AND n.Code = d.Code AND n.IsDeleted = 0
            OPTION (LOOP JOIN);
            INSERT INTO @m (Kind, Was, IsNow)
            SELECT 1, t.Id, t2.Id
              FROM (SELECT DISTINCT r.TableDefId AS Id FROM @r AS r) AS o
              JOIN cfg.TableDef AS t {TableById} ON t.Id = o.Id
              JOIN cfg.SheetDef AS s {SheetById} ON s.Id = t.SheetDefId
              LEFT JOIN cfg.SheetDef AS s2 {SheetByCode} ON s2.TemplateVersionId = @version AND s2.Code = s.Code
              LEFT JOIN cfg.TableDef AS t2 {TableByCode} ON t2.SheetDefId = s2.Id AND t2.Code = t.Code
            OPTION (LOOP JOIN);
            {FollowRenamesOfColumns(0)}
            {FollowRenamesOfTables}
            IF EXISTS (SELECT 1 FROM @m WHERE IsNow IS NULL) SET @unknown = 1;
            DELETE FROM @m WHERE Kind = 0 AND IsNow NOT IN (SELECT c.Id FROM @c AS c);
        END

        IF @unknown = 1
            SELECT CAST({UnknownLine} AS tinyint) AS Kind, CAST(NULL AS nvarchar(100)) AS RowKey, 0 AS Id;
        ELSE
            SELECT TOP (@answer + 1) a.Kind, a.RowKey, a.Id
              FROM (SELECT CAST({CellLine} AS tinyint) AS Kind, v.RowKey, v.ColumnDefId AS Id
                      FROM (SELECT w.TableRowId, w.RowKey, m.IsNow AS ColumnDefId, m.DataType, w.IsNow,
                                   -- The value the number was approved with may stand between the first record and the last, so the ends say nothing.
                                   MAX(IIF(w.ByCalculation = 1 AND m.Since < @from, 1, 0))
                                       OVER (PARTITION BY w.TableRowId, m.IsNow ORDER BY w.ChangedAt, w.Id ROWS UNBOUNDED PRECEDING) AS IsBefore,
                                   FIRST_VALUE(w.Was) OVER (PARTITION BY w.TableRowId, m.IsNow ORDER BY w.ChangedAt, w.Id ROWS UNBOUNDED PRECEDING) AS Was,
                                   ROW_NUMBER() OVER (PARTITION BY w.TableRowId, m.IsNow ORDER BY w.ChangedAt DESC, w.Id DESC) AS N
                              -- HASH: by their keys the few columns would cost two pages each for every record, and the plan is made for no record.
                              FROM (SELECT o.Was, o.IsNow, a.Calculated, a.Since, d.DataType
                                      FROM @m AS o
                                     INNER LOOP JOIN @c AS a ON a.Id = o.IsNow
                                     INNER LOOP JOIN cfg.ColumnDef AS d {ColumnById} ON d.Id = o.IsNow
                                     WHERE o.Kind = 0) AS m
                             INNER HASH JOIN @w AS w ON w.ColumnDefId = m.Was AND w.ByCalculation <= m.Calculated) AS v
                      LEFT LOOP JOIN doc.TableRow AS tr ON tr.PeriodKey = @period AND tr.Id = v.TableRowId
                      LEFT LOOP JOIN doc.TableInstance AS ti ON ti.PeriodKey = @period AND ti.Id = tr.TableInstanceId
                     WHERE v.N = 1 AND ti.SheetCopyId IS NULL
                       AND (v.IsBefore = 1
                            OR (ISNULL(v.Was, N'') COLLATE Latin1_General_BIN2 <> ISNULL(v.IsNow, N'') COLLATE Latin1_General_BIN2
                                -- A text is compared letter by letter, elsewhere 0.5 is 0.50.
                                AND NOT (v.DataType <> {(byte)CellDataType.String} AND TRY_CONVERT(decimal(38,12), v.Was) IS NOT NULL
                                         AND TRY_CONVERT(decimal(38,12), v.IsNow) IS NOT NULL
                                         AND TRY_CONVERT(decimal(38,12), v.Was) = TRY_CONVERT(decimal(38,12), v.IsNow))))
                       AND NOT EXISTS (SELECT 1 FROM @r AS r WHERE r.TableRowId = v.TableRowId AND r.IsNew = 1 AND r.IsGone = 1)
                    UNION ALL
                    SELECT CAST({CellLine} AS tinyint), r.RowKey, c.Id
                      FROM @r AS r
                      JOIN @m AS m ON m.Kind = 1 AND m.Was = r.TableDefId
                      INNER LOOP JOIN cfg.ColumnDef AS d {ColumnOfTable} ON d.TableDefId = m.IsNow
                      JOIN @c AS c ON c.Id = d.Id
                      LEFT LOOP JOIN doc.TableInstance AS ti ON ti.PeriodKey = @period AND ti.Id = r.TableInstanceId
                     WHERE ti.SheetCopyId IS NULL AND NOT (r.IsNew = 1 AND r.IsGone = 1)
                    UNION ALL
                    -- Without a record of its registries nobody knows which one the text names.
                    SELECT CAST({FormulaLine} AS tinyint), NULL, f.Id
                      FROM (SELECT DISTINCT CAST(j.[value] AS int) AS Id FROM OPENJSON(@formulas) AS j) AS f
                     WHERE @known IS NULL
                        OR NOT EXISTS (SELECT 1 FROM cfg.RegistryUse AS u WITH (FORCESEEK (IX_RegistryUse_Source (SourceKind, SourceId))) WHERE u.SourceKind = {Domain.Entities.Configuration.RegistryUse.TemplateFormulaSource} AND u.SourceId = f.Id)
                        OR EXISTS (SELECT 1
                                     FROM cfg.RegistryUse AS u WITH (FORCESEEK (IX_RegistryUse_Source (SourceKind, SourceId)))
                                    INNER LOOP JOIN cfg.RegistryDef AS rd ON rd.Id = u.RegistryDefId AND rd.DataChangedAt >= @known
                                    WHERE u.SourceKind = {Domain.Entities.Configuration.RegistryUse.TemplateFormulaSource} AND u.SourceId = f.Id)) AS a
            OPTION (LOOP JOIN, HASH JOIN);
        """;

    /// <summary>The totals whose last calculation since their first late row was added doesn't say that late rows are left out.</summary>
    private const string TotalsSql = $"""
        SET NOCOUNT ON;
        DECLARE @approved datetime2(3);
        DECLARE @project int = (SELECT pd.ProjectId FROM doc.Document AS pd WHERE pd.Id = @document);
        DECLARE @added TABLE (TableRowId bigint NOT NULL PRIMARY KEY, TableDefId int NOT NULL, At datetime2(3) NULL);
        SELECT @approved = MIN(ISNULL(a.ApprovedAt, '0001-01-01'))
          FROM wf.ApprovalState AS a
         WHERE a.DocumentId = @document AND a.PeriodKey = @period AND a.SheetCopyId IS NULL AND a.ApprovedRowMark IS NOT NULL;
        INSERT INTO @added (TableRowId, TableDefId)
        SELECT t.FirstLateRow, MIN(t.TableDefId) FROM OPENJSON(@totals) WITH (FirstLateRow bigint, TableDefId int) AS t GROUP BY t.FirstLateRow;
        -- The index knows the table and not the row. The first late row stands among the first entries of its table.
        UPDATE a
           SET At = (SELECT TOP (1) r.ChangedAt
                       FROM aud.RowChange AS r WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                      WHERE r.DocumentId = @document AND r.PeriodKey = @period AND r.ChangedAt >= ISNULL(@approved, '0001-01-01')
                        AND r.TableDefId = a.TableDefId AND r.TableRowId = a.TableRowId AND r.Action = 1                   -- 1: Added
                      ORDER BY r.ChangedAt)
          FROM @added AS a;
        -- After a move to another version the journal has the table of the old one.
        UPDATE a
           SET At = (SELECT TOP (1) r.ChangedAt
                       FROM aud.RowChange AS r WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                      WHERE r.DocumentId = @document AND r.PeriodKey = @period AND r.ChangedAt >= ISNULL(@approved, '0001-01-01')
                        AND r.TableRowId = a.TableRowId AND r.Action = 1
                      ORDER BY r.ChangedAt)
          FROM @added AS a
         WHERE a.At IS NULL;

        -- LeftOut: what the last calculation says; NULL - there is no record under the present column.
        -- The index is one for each month, so it gives no order over them, and it doesn't know the reason: read in one step, every record of the total was
        -- looked up before the newest was chosen. So the records are put in order from the index alone (TOP cuts nothing), then looked up from the newest.
        DECLARE @total TABLE (TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, FirstLateRow bigint NOT NULL, LeftOut int NULL,
                              PRIMARY KEY (TableRowId, ColumnDefId, FirstLateRow));
        INSERT INTO @total (TableRowId, ColumnDefId, FirstLateRow, LeftOut)
        SELECT t.TableRowId, t.ColumnDefId, t.FirstLateRow, w.LeftOut
          FROM (SELECT DISTINCT j.TableRowId, j.ColumnDefId, j.FirstLateRow
                  FROM OPENJSON(@totals) WITH (TableRowId bigint, ColumnDefId int, FirstLateRow bigint) AS j) AS t
          JOIN @added AS a ON a.TableRowId = t.FirstLateRow
         OUTER APPLY (SELECT TOP (1) CASE WHEN c.Reason = N'{LateRows.LeftOutReason}' THEN 1 ELSE 0 END AS LeftOut
                        FROM (SELECT TOP (2147483647) k.ChangedAt, k.Id
                                FROM aud.CellChange AS k WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                               WHERE k.DocumentId = @document AND k.TableRowId = t.TableRowId AND k.ColumnDefId = t.ColumnDefId AND k.ChangedAt >= ISNULL(a.At, '0001-01-01')
                               ORDER BY k.ChangedAt DESC, k.Id DESC) AS i
                       INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK (PK_CellChange (ChangedAt, Id))) ON c.ChangedAt = i.ChangedAt AND c.Id = i.Id
                       WHERE c.Origin = N'{CellChangeOrigins.Recalculation}'
                       ORDER BY i.ChangedAt DESC, i.Id DESC) AS w
        OPTION (LOOP JOIN);

        -- A move keeps the row and gives the cell the column of the new version; the journal keeps the old one. The same code is the same column,
        -- unless a rename of the project names it (F344).
        -- Lost: the present version doesn't have the code. Such a record may be of this total too, then nobody can tell.
        DECLARE @older TABLE (TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, Code nvarchar(200) COLLATE DATABASE_DEFAULT NOT NULL, Lost int NOT NULL,
                              PRIMARY KEY (TableRowId, ColumnDefId));
        IF EXISTS (SELECT 1 FROM @total WHERE LeftOut IS NULL)
            INSERT INTO @older (TableRowId, ColumnDefId, Code, Lost)
            SELECT q.TableRowId, q.ColumnDefId, o.Code,
                   CASE WHEN EXISTS (SELECT 1 FROM cfg.ColumnDef AS p WHERE p.TableDefId = q.TableDefId AND p.Code = o.Code AND p.IsDeleted = 0) THEN 0 ELSE 1 END
              FROM (SELECT DISTINCT r.TableRowId, r.TableDefId, c.ColumnDefId
                      FROM (SELECT t.TableRowId, MIN(n.TableDefId) AS TableDefId, MIN(ISNULL(a.At, '0001-01-01')) AS At
                              FROM @total AS t
                              JOIN @added AS a ON a.TableRowId = t.FirstLateRow
                              JOIN cfg.ColumnDef AS n ON n.Id = t.ColumnDefId
                             WHERE t.LeftOut IS NULL
                             GROUP BY t.TableRowId) AS r
                      JOIN aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId)))
                        ON c.DocumentId = @document AND c.TableRowId = r.TableRowId AND c.ChangedAt >= r.At) AS q
              JOIN cfg.ColumnDef AS o ON o.Id = q.ColumnDefId
            OPTION (LOOP JOIN);
        {FollowRenamesOfTotals}

        SELECT t.TableRowId, t.ColumnDefId
          FROM @total AS t
          JOIN @added AS a ON a.TableRowId = t.FirstLateRow
          JOIN cfg.ColumnDef AS n ON n.Id = t.ColumnDefId
         OUTER APPLY (SELECT TOP (1) o.Lost, z.LeftOut
                        FROM @older AS o
                       CROSS APPLY (SELECT TOP (1) i.ChangedAt, i.Id, CASE WHEN c.Reason = N'{LateRows.LeftOutReason}' THEN 1 ELSE 0 END AS LeftOut
                                      FROM (SELECT TOP (2147483647) k.ChangedAt, k.Id
                                              FROM aud.CellChange AS k WITH (FORCESEEK (IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId, ChangedAt)))
                                             WHERE k.DocumentId = @document AND k.TableRowId = o.TableRowId AND k.ColumnDefId = o.ColumnDefId AND k.ChangedAt >= ISNULL(a.At, '0001-01-01')
                                             ORDER BY k.ChangedAt DESC, k.Id DESC) AS i
                                     INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK (PK_CellChange (ChangedAt, Id))) ON c.ChangedAt = i.ChangedAt AND c.Id = i.Id
                                     WHERE c.Origin = N'{CellChangeOrigins.Recalculation}'
                                     ORDER BY i.ChangedAt DESC, i.Id DESC) AS z
                       WHERE t.LeftOut IS NULL AND o.TableRowId = t.TableRowId AND o.ColumnDefId <> t.ColumnDefId AND (o.Code = n.Code OR o.Lost = 1)
                       ORDER BY o.Lost, z.ChangedAt DESC, z.Id DESC) AS v
         WHERE (t.LeftOut IS NOT NULL OR v.LeftOut IS NOT NULL OR a.At IS NULL)
           AND (v.Lost = 1 OR COALESCE(t.LeftOut, v.LeftOut, 0) = 0)
        OPTION (LOOP JOIN);
        """;

    /// <inheritdoc />
    public async Task<SharedReadChanges> FindAsync(SharedReadQuestion question, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (question.EnteredColumns.Count == 0 && question.CalculatedColumns.Count == 0 && question.RegistryFormulas.Count == 0)
        {
            return new SharedReadChanges(false, new HashSet<(string, int)>(), new HashSet<int>());
        }

        // The moments of the journal and of a registry are whole milliseconds. One in the millisecond of the approval counts as later: a change
        // too many only leaves the number as it is. A value of the type of the column lets the server skip the months of the journal before it.
        var from = WholeMilliseconds(question.Since);
        var lines = await db.Database
            .SqlQueryRaw<Line>(
                Sql,
                new SqlParameter("@document", question.DocumentId),
                new SqlParameter("@period", question.FirstPeriodKey),
                new SqlParameter("@from", SqlDbType.DateTime2) { Scale = 3, Value = from },
                new SqlParameter("@archived", RetentionSettings.MinAuditMonths),
                new SqlParameter("@scan", MaxCalculated),
                new SqlParameter("@moments", MaxCalculations),
                new SqlParameter("@sheet", question.SheetDefId),
                new SqlParameter("@far", question.FarSheets),
                new SqlParameter("@margin", (int)SharedReadSheet.Margin.TotalSeconds),
                new SqlParameter("@rows", MaxRecords),
                new SqlParameter("@answer", MaxAnswer),
                Json("@entered", question.EnteredColumns),
                Json("@calculated", question.CalculatedColumns),
                Json("@formulas", question.RegistryFormulas),
                Json("@sheets", question.Sheets.Select(s => s with { SubmittedAt = s.SubmittedAt is { } at ? WholeMilliseconds(at) : null })))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return lines.Count > MaxAnswer || lines.Exists(l => l.Kind == UnknownLine)
            ? new SharedReadChanges(true, new HashSet<(string, int)>(), new HashSet<int>())
            : new SharedReadChanges(
                false,
                lines.Where(l => l.Kind == CellLine).Select(l => (l.RowKey!, l.Id)).ToHashSet(),
                lines.Where(l => l.Kind == FormulaLine).Select(l => l.Id).ToHashSet());
    }

    /// <inheritdoc />
    /// <remarks>
    /// One command. The moment of a row costs an entry of the index for every row change of the first month between the approval and the row, and a
    /// look at the journal for those of its table, because the index knows neither the row nor what was done; once for each table the totals read.
    /// Each total then costs one search by its cell in the months of the journal since that moment. The totals are cells the calculation has in
    /// memory anyway.
    /// <para>
    /// After a move to another version the row is searched without its table: a look at the journal for each entry of the month up to the row, or all
    /// since the approval if it is never found. If a total has no record under its present column, the index entries of its row are read once for all
    /// totals of the row, and each total costs one search more; a total that is held after a move is not written, so that comes back until January
    /// is returned. <c>SharedReadChangesReaderTests.Cost</c> has the limit.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlySet<CellAddress>> CountedWithLateRowsAsync(
        long documentId, PeriodKey firstPeriod, IReadOnlyCollection<TotalOverLateRows> totals, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(totals);
        if (totals.Count == 0)
        {
            return new HashSet<CellAddress>();
        }

        var cells = await db.Database
            .SqlQueryRaw<TotalCell>(
                TotalsSql,
                new SqlParameter("@document", documentId),
                new SqlParameter("@period", firstPeriod.Value),
                Json("@totals", totals.Select(t => new { t.Total.TableRowId, t.Total.ColumnDefId, t.FirstLateRow, t.TableDefId })))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return cells.Select(c => new CellAddress(firstPeriod, c.TableRowId, c.ColumnDefId)).ToHashSet();
    }

    private static DateTime WholeMilliseconds(DateTime moment)
        => DateTime.SpecifyKind(moment.AddTicks(-(moment.Ticks % TimeSpan.TicksPerMillisecond)), DateTimeKind.Unspecified);

    private static SqlParameter Json<T>(string name, IEnumerable<T> items)
        => new(name, SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(items) };

    private sealed record Line(byte Kind, string? RowKey, int Id);

    private sealed record TotalCell(long TableRowId, int ColumnDefId);
}
