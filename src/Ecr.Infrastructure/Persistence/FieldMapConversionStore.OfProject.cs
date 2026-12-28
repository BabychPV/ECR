// src/Ecr.Infrastructure/Persistence/FieldMapConversionStore.OfProject.cs
using System.Data;
using Ecr.Application.Documents;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>F190: the marks on typed numbers after a move of a project to a version that binds their cells.</summary>
public sealed partial class FieldMapConversionStore
{
    /// <summary>
    /// The rule of <see cref="HumanCellsSql"/> for the documents of one project, without its submitted and approved months; the entries of the former
    /// columns count under the code of today as in the patcher (<c>@renamed</c>, <see cref="EntriesUnderCodesOfToday"/>).
    /// </summary>
    /// <remarks>
    /// It runs while the documents of the project are locked by the move, for all bound cells at once. So the journal is read in one pass for each
    /// document and not by a seek for each row and month: 60,000 numbers of 1,000 documents took 3.1 million pages of it that way, 57,000 so.
    /// </remarks>
    internal const string KeepHumanCellsOfProjectSql = $"""
        SET NOCOUNT ON;
        DECLARE @asked TABLE (BindingId int NOT NULL, TableDefId int NOT NULL, ColumnDefId int NOT NULL, RowKey nvarchar(100) NOT NULL, Code nvarchar(200) NOT NULL,
                              IsMonth bit NOT NULL, MonthNumber int NULL, KeptOnce bit NOT NULL, ApprovalSheetId int NULL, TemplateId int NOT NULL);
        INSERT @asked (BindingId, TableDefId, ColumnDefId, RowKey, Code, IsMonth, MonthNumber, KeptOnce, ApprovalSheetId, TemplateId)
        SELECT s.b, s.t, s.c, s.r, cd.Code, cd.IsMonthColumn, cd.MonthNumber,
               -- TemplateLayout.YearWithMonthColumns = 1; TableLayoutKind.MonthsInColumns = 0, PerPeriodInstance = 3 (AnnualPeriodRule.IsKeptOnce).
               CASE WHEN (tv.Layout = 1 AND td.LayoutKind IN (0, 3)) OR (@allVersions = 1 AND td.LayoutKind = 0) THEN 1 ELSE 0 END,
               -- WorkflowMode.SubmitApprove = 0: without approval an old state holds nothing.
               CASE WHEN tv.WorkflowMode = 0 THEN sd.Id END, tv.TemplateId
          FROM OPENJSON(@cells) WITH (b int '$.b', t int '$.t', c int '$.c', r nvarchar(100) '$.r') AS s
          JOIN cfg.ColumnDef AS cd ON cd.Id = s.c
          JOIN cfg.TableDef AS td ON td.Id = s.t
          JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
          JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId;

        -- Where the number of each cell counts, for each month of the project.
        DECLARE @place TABLE (BindingId int NOT NULL, TableDefId int NOT NULL, ColumnDefId int NOT NULL, RowKey nvarchar(100) NOT NULL, Code nvarchar(200) NOT NULL,
                              ApprovalSheetId int NULL, IsMonth bit NOT NULL, PeriodKey int NOT NULL, FromKey int NOT NULL, ToKey int NOT NULL, HeldFrom int NOT NULL, HeldTo int NOT NULL,
                              INDEX IX_place CLUSTERED (TableDefId, PeriodKey, RowKey));
        INSERT @place (BindingId, TableDefId, ColumnDefId, RowKey, Code, ApprovalSheetId, IsMonth, PeriodKey, FromKey, ToKey, HeldFrom, HeldTo)
        SELECT a.BindingId, a.TableDefId, a.ColumnDefId, a.RowKey, a.Code, a.ApprovalSheetId, a.IsMonth, p.PeriodKey,
               CASE WHEN w.ByYear = 1 THEN w.Yr * 100 + 1 ELSE p.PeriodKey END, CASE WHEN w.ByYear = 1 THEN w.Yr * 100 + 99 ELSE p.PeriodKey END,
               CASE WHEN w.ByYear = 1 AND a.IsMonth = 0 THEN w.Yr * 100 + 1 ELSE p.PeriodKey END,
               CASE WHEN w.ByYear = 1 AND a.IsMonth = 0 THEN w.Yr * 100 + 99 ELSE p.PeriodKey END
          FROM @asked AS a
          JOIN doc.Project AS j ON j.Id = @projectId
          JOIN doc.Period AS p ON p.ProjectId = j.Id
         CROSS APPLY (SELECT p.PeriodKey / 100 AS Yr, CASE WHEN a.KeptOnce = 1 AND j.PeriodKind = 0 THEN 1 ELSE 0 END AS ByYear) AS w
         WHERE w.ByYear = 0
            OR (a.IsMonth = 0 AND NOT EXISTS (SELECT 1 FROM doc.Period AS m WHERE m.ProjectId = j.Id AND m.PeriodKey / 100 = w.Yr AND m.PeriodKey < p.PeriodKey))
            OR (a.IsMonth = 1 AND (p.PeriodKey % 100 = a.MonthNumber
                                   OR NOT EXISTS (SELECT 1 FROM doc.Period AS m WHERE m.ProjectId = j.Id AND m.PeriodKey = w.Yr * 100 + a.MonthNumber)));

        -- The numbers there are. DocumentStatus.Submitted = 1, Approved = 2.
        DECLARE @found TABLE (BindingId int NOT NULL, ColumnDefId int NOT NULL, RowKey nvarchar(100) NOT NULL, Code nvarchar(200) NOT NULL,
                              PeriodKey int NOT NULL, TableRowId bigint NOT NULL, TableInstanceId bigint NOT NULL,
                              DocumentId bigint NOT NULL, TableDefId int NOT NULL, FromKey int NOT NULL, ToKey int NOT NULL, Marked bit NOT NULL, IsMonth bit NOT NULL);
        INSERT @found (BindingId, ColumnDefId, RowKey, Code, PeriodKey, TableRowId, TableInstanceId, DocumentId, TableDefId, FromKey, ToKey, Marked, IsMonth)
        SELECT a.BindingId, a.ColumnDefId, a.RowKey, a.Code, r.PeriodKey, r.Id, i.Id, i.DocumentId, i.TableDefId, a.FromKey, a.ToKey,
               CASE WHEN o.TableRowId IS NULL THEN 0 ELSE 1 END, a.IsMonth
          FROM doc.Document AS d
          JOIN doc.TableInstance AS i ON i.DocumentId = d.Id AND i.SheetCopyId IS NULL
          JOIN @place AS a ON a.TableDefId = i.TableDefId AND a.PeriodKey = i.PeriodKey
          JOIN doc.TableRow AS r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey))) ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = a.RowKey AND r.IsDeleted = 0
          JOIN doc.CellValue AS v ON v.PeriodKey = r.PeriodKey AND v.TableRowId = r.Id AND v.ColumnDefId = a.ColumnDefId AND v.IsEmpty = 0 AND v.IsCalculated = 0
          LEFT JOIN doc.CellFormulaOverride AS o WITH ({ByCell}) ON o.PeriodKey = r.PeriodKey AND o.TableRowId = r.Id AND o.ColumnDefId = a.ColumnDefId
         WHERE d.ProjectId = @projectId
           AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS held
                            WHERE held.DocumentId = d.Id AND held.SheetDefId = a.ApprovalSheetId AND held.PeriodKey BETWEEN a.HeldFrom AND a.HeldTo
                              AND held.SheetCopyId IS NULL AND held.Status IN (1, 2))
        OPTION (RECOMPILE);

        -- Whose entries count for them: the columns with these codes on every version, and the former ones.
        -- An entry outside of the stays of the project on that version (Visit is null) counts under the code of its own column (F187).
        DECLARE @name TABLE (ColumnDefId int NOT NULL, Code nvarchar(200) NULL, Doubt bit NOT NULL, [Month] int NULL, {EntriesUnderCodesOfToday.StayTableSql},
                             INDEX IX_name CLUSTERED (ColumnDefId));
        INSERT @name (ColumnDefId, Code, Doubt, [Month], Visit, FromTime, ToTime, FirstKey, LastKey)
        SELECT j.c, j.n, j.d, j.m, {EntriesUnderCodesOfToday.StayValuesSql}
          FROM OPENJSON(@renamed) WITH (c int, n nvarchar(200), d bit, m int, {EntriesUnderCodesOfToday.StayColumnsSql}) AS j;
        -- No index: it is read whole, and it holds every column of the template with an asked code.
        DECLARE @col TABLE (ColumnDefId int NOT NULL, Code nvarchar(200) NOT NULL, Doubt bit NOT NULL, [Month] int NULL, Visit int NULL);
        INSERT @col (ColumnDefId, Code, Doubt, [Month], Visit)
        SELECT k.ColumnDefId, k.Code, k.Doubt, k.[Month], k.Visit FROM @name AS k WHERE k.Code IN (SELECT a.Code FROM @asked AS a)
        UNION
        SELECT c.Id, c.Code, 0, NULL, NULL
          FROM cfg.TemplateVersion AS v
          JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.Id
          JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id
          JOIN cfg.ColumnDef AS c ON c.TableDefId = t.Id
         WHERE v.TemplateId IN (SELECT a.TemplateId FROM @asked AS a) AND c.Code IN (SELECT a.Code FROM @asked AS a)
           AND NOT EXISTS (SELECT 1 FROM @name AS k WHERE k.ColumnDefId = c.Id AND k.Visit = 0);

        DECLARE @row TABLE (TableRowId bigint NOT NULL, DocumentId bigint NOT NULL, TableDefId int NOT NULL, RowKey nvarchar(100) NOT NULL,
                            FromKey int NOT NULL, PeriodKey int NOT NULL);
        INSERT @row (TableRowId, DocumentId, TableDefId, RowKey, FromKey, PeriodKey)
        SELECT r.Id, f.DocumentId, f.TableDefId, f.RowKey, f.FromKey, r.PeriodKey
          FROM (SELECT DISTINCT DocumentId, TableDefId, RowKey, FromKey, ToKey FROM @found WHERE Marked = 0) AS f
          JOIN doc.TableInstance AS i ON i.DocumentId = f.DocumentId AND i.TableDefId = f.TableDefId AND i.SheetCopyId IS NULL AND i.PeriodKey BETWEEN f.FromKey AND f.ToKey
          JOIN doc.TableRow AS r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey))) ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = f.RowKey
        OPTION (RECOMPILE);

        -- The last entry of each row and column, for each stay: one pass over the journal of a document.
        DECLARE @last TABLE (TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, Id bigint NOT NULL, ChangedAt datetime2(3) NOT NULL, Visit int NULL);
        INSERT @last (TableRowId, ColumnDefId, Id, ChangedAt, Visit)
        SELECT k.TableRowId, k.ColumnDefId, k.Id, k.ChangedAt, k.Visit
          FROM (SELECT c.TableRowId, c.ColumnDefId, c.Id, c.ChangedAt, b.Visit,
                       ROW_NUMBER() OVER (PARTITION BY c.TableRowId, c.ColumnDefId, b.Visit ORDER BY c.Id DESC) AS Nth
                  FROM (SELECT DISTINCT DocumentId FROM @row) AS d
                 INNER LOOP JOIN aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_Cell (DocumentId))) ON c.DocumentId = d.DocumentId
                 INNER HASH JOIN (SELECT DISTINCT ColumnDefId FROM @col) AS e ON e.ColumnDefId = c.ColumnDefId
                 INNER HASH JOIN @row AS r ON r.TableRowId = c.TableRowId
                  LEFT HASH JOIN (SELECT DISTINCT ColumnDefId, Visit, FromTime, ToTime, FirstKey, LastKey FROM @name) AS b
                    ON {EntriesUnderCodesOfToday.CoversSql}) AS k
         WHERE k.Nth = 1
        OPTION (RECOMPILE);

        -- Whose number it is: that of the month that keeps it, or, when it has none there, of the latest month with one.
        DECLARE @typed TABLE (DocumentId bigint NOT NULL, TableDefId int NOT NULL, RowKey nvarchar(100) NOT NULL, FromKey int NOT NULL,
                              Code nvarchar(200) NOT NULL, PeriodKey int NOT NULL);
        INSERT @typed (DocumentId, TableDefId, RowKey, FromKey, Code, PeriodKey)
        SELECT k.DocumentId, k.TableDefId, k.RowKey, k.FromKey, k.Code, k.KeptKey
          FROM (
        SELECT n.DocumentId, n.TableDefId, n.RowKey, n.FromKey, n.Code, kept.PeriodKey AS KeptKey, x.IsTyped,
               ROW_NUMBER() OVER (PARTITION BY n.DocumentId, n.TableDefId, n.RowKey, n.FromKey, n.Code, kept.PeriodKey
                                  ORDER BY x.HasNumber DESC, CASE WHEN n.PeriodKey = kept.PeriodKey THEN 1 ELSE 0 END DESC, n.PeriodKey DESC, n.Doubt DESC) AS Place
          FROM (SELECT r.DocumentId, r.TableDefId, r.RowKey, r.FromKey, e.Code, r.PeriodKey, l.ChangedAt, l.Id, e.Doubt,
                       ROW_NUMBER() OVER (PARTITION BY r.DocumentId, r.TableDefId, r.RowKey, r.FromKey, e.Code, r.PeriodKey, e.Doubt,
                                                       CASE WHEN e.Doubt = 1 THEN l.ColumnDefId END, CASE WHEN e.Doubt = 1 THEN l.Visit END ORDER BY l.Id DESC) AS Nth,
                       SUM(CASE WHEN e.Doubt = 0 THEN 1 ELSE 0 END) OVER (PARTITION BY r.DocumentId, r.TableDefId, r.RowKey, r.FromKey, e.Code, r.PeriodKey
                                                                                ORDER BY l.Id DESC ROWS UNBOUNDED PRECEDING) AS CertainSince
                  FROM @last AS l
                 INNER HASH JOIN @row AS r ON r.TableRowId = l.TableRowId
                 INNER HASH JOIN @col AS e ON e.ColumnDefId = l.ColumnDefId AND ISNULL(e.Visit, -1) = ISNULL(l.Visit, -1) AND (e.[Month] IS NULL OR e.[Month] = r.PeriodKey % 100)) AS n
         INNER HASH JOIN @found AS kept
            ON kept.DocumentId = n.DocumentId AND kept.TableDefId = n.TableDefId AND kept.RowKey = n.RowKey AND kept.FromKey = n.FromKey
           AND kept.Code = n.Code AND kept.Marked = 0 AND (kept.IsMonth = 0 OR kept.PeriodKey = n.PeriodKey)
         INNER LOOP JOIN aud.CellChange AS lc ON lc.ChangedAt = n.ChangedAt AND lc.Id = n.Id AND lc.PeriodKey = n.PeriodKey
         CROSS APPLY (SELECT CASE WHEN DATALENGTH(lc.NewValue) > 0 THEN 1 ELSE 0 END AS HasNumber,
                             CASE WHEN DATALENGTH(lc.NewValue) > 0 AND lc.Origin IN ({CellChangeOrigins.HumanOriginsSql}) THEN 1 ELSE 0 END AS IsTyped) AS x
         WHERE n.Nth = 1 AND (n.Doubt = 0 OR (n.CertainSince = 0 AND x.IsTyped = 1))) AS k
         WHERE k.Place = 1 AND k.IsTyped = 1
        OPTION (RECOMPILE);

        -- In portions, as in KeepHumanCellsSql. A mark set since @found was read meets the key, and the command runs once more (AgainAfterACollisionAsync).
        DECLARE @mark TABLE (Place int IDENTITY(1, 1) NOT NULL PRIMARY KEY, PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL,
                             TableInstanceId bigint NOT NULL, BindingId int NOT NULL, SetByUserId int NOT NULL);
        INSERT @mark (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, BindingId, SetByUserId)
        SELECT f.PeriodKey, f.TableRowId, f.ColumnDefId, f.TableInstanceId, f.BindingId, @user
          FROM @found AS f
         INNER HASH JOIN @typed AS t ON t.DocumentId = f.DocumentId AND t.TableDefId = f.TableDefId AND t.RowKey = f.RowKey AND t.FromKey = f.FromKey AND t.Code = f.Code
                                  AND t.PeriodKey = f.PeriodKey
         WHERE f.Marked = 0
         ORDER BY f.PeriodKey, f.TableRowId, f.ColumnDefId
        OPTION (RECOMPILE);
        DECLARE @from int = 1, @last_mark int = (SELECT MAX(m.Place) FROM @mark AS m), @marked int = 0, @added int, @error int;
        WHILE @from <= @last_mark
        BEGIN
            {InsertMarksSql};
            SELECT @error = @@ERROR, @added = @@ROWCOUNT;
            IF @error <> 0 BREAK;
            SET @marked += @added;
            SET @from += @portion;
        END;
        SELECT @marked AS [Value];
        """;

    /// <inheritdoc />
    public async Task<int> KeepHumanCellsOfProjectAsync(
        int projectId, IReadOnlyCollection<ConvertedCellTarget> cells, IReadOnlyCollection<VersionMigrationMonthColumn>? monthColumns,
        string reason, int userId, DateTime at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var tables = cells.Select(c => c.TableDefId).Distinct().ToList();
        var document = await db.Documents.AsNoTracking().Where(d => d.ProjectId == projectId).MinAsync(d => (long?)d.Id, ct).ConfigureAwait(false);
        if (tables.Count == 0 || document is not { } documentId)
        {
            return 0;
        }

        var today = (await db.ColumnDefs.AsNoTracking().Where(c => tables.Contains(c.TableDefId) && !c.IsDeleted)
                .Select(c => new { c.Id, c.Code, c.IsMonthColumn, c.MonthNumber }).ToListAsync(ct).ConfigureAwait(false))
            .ToDictionary(c => c.Id, c => new ColumnOfToday(c.Code, c.IsMonthColumn ? c.MonthNumber : null));

        // This move is not committed: its own map is given.
        var entries = monthColumns is null
            ? new EntriesUnderCodesOfToday(db, moves)
            : new EntriesUnderCodesOfToday(db, known: EntriesUnderCodesOfToday.MovesOf(monthColumns));
        var renamed = await entries.OfTablesAsync(projectId, documentId, tables, today, ct).ConfigureAwait(false);

        // One command for all documents, with the time limit of the other commands of the move.
        var previousTimeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(DocumentVersionMigrationStore.ApplyCommandTimeoutSeconds);
        try
        {
            return (await AgainAfterACollisionAsync(() => db.Database
                    .SqlQueryRaw<int>(
                        KeepHumanCellsOfProjectSql,
                        CellsParameter(cells),
                        AllVersionsParameter(),
                        new SqlParameter("@projectId", SqlDbType.Int) { Value = projectId },
                        new SqlParameter("@renamed", SqlDbType.NVarChar, -1) { Value = renamed },
                        new SqlParameter("@reason", SqlDbType.NVarChar, 1000) { Value = reason },
                        new SqlParameter("@user", SqlDbType.Int) { Value = userId },
                        new SqlParameter("@at", SqlDbType.DateTime2) { Value = at },
                        new SqlParameter("@portion", SqlDbType.Int) { Value = NormalizedCellStore.CellWriteChunkSize })
                    .ToListAsync(ct)).ConfigureAwait(false))
                .Single();
        }
        finally
        {
            db.Database.SetCommandTimeout(previousTimeout);
        }
    }
}
