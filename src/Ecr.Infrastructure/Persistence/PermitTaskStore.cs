using System.Text.Json;
using Ecr.Application.Permits;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IPermitTaskStore"/> as one batch of T-SQL: only reading, no database objects of its own.</summary>
/// <remarks>
/// <para>
/// Not a call of "Where used" (<c>PermitStore.FindUsagesAsync</c>): that one answers about one permit, in some twenty commands, a page of the
/// first places with closed and archived months among them, so a permit needed now could be cut off. What the two share is one rule in one
/// place: which columns are the same after moves and renames (<see cref="PermitHistoryUsage.LinkedColumns"/>), and what the reader may see
/// (<c>GetPermitUsagesHandler.ReadablePeriods</c>, asked by the caller).
/// </para>
/// <para>
/// The permits are narrowed first (the end, a renewal), so documents are asked only about the few that remain. A cell is found by the index
/// "period, permit" in the months of the projects that are still worked on. A header value has no index by the permit: the values of these
/// documents are read once, whatever the number of template versions.
/// </para>
/// <para>
/// The last word of a place counts. In a table kept by month it is the latest month that says something: another permit, a permit that was
/// cleared, a deleted row. A row of a later month where no permit was chosen yet says nothing: it still has to get one. Only an open month counts.
/// A template of the year layout keeps the permit of a row in the first month of the year (<see cref="AnnualPeriodRule.IsKeptOnce"/>, and static
/// tables): it is the permit of every month, also after the first one is closed, and a cell of a later month is a leftover nobody reads. Months
/// in rows that were not turned into such a table keep a copy in every month: the first one counts all year, the others for themselves.
/// </para>
/// <para>
/// A copy of a sheet keeps its months apart, and a row of it has its own permit: it follows only cells and history of the same copy. A row added
/// after a month was approved counts like the others: it is no part of that month, but the months after it need its permit.
/// </para>
/// </remarks>
public sealed class PermitTaskStore(EcrDbContext db) : IPermitTaskStore
{
    /// <summary>How the table keeps its months: each apart; once, in the first month; a copy in each, of which the first counts all year.</summary>
    private const string ModeOfTable = """
        CASE WHEN v.Layout <> @yearLayout OR ti.SheetCopyId IS NOT NULL THEN 0 WHEN t.LayoutKind = @monthsInRows THEN 2 ELSE 1 END
        """;

    /// <summary>The month still needs the permit (k, per, u, ti): open and reached by its end, or the first one of a year that is.</summary>
    private const string NeededMonth = """
        ((k.Mode <> 0 AND ti.PeriodKey = per.FirstOfYear AND per.YearOpenUntil >= u.LastDay)
         OR (k.Mode <> 1 AND per.IsOpen = 1 AND per.OpenUntil >= u.LastDay))
        """;

    /// <summary>The document shows the sheet of the instance (ti, sh).</summary>
    private const string ShownSheet = """
        NOT EXISTS (SELECT 1 FROM doc.DocumentSheet AS h JOIN cfg.SheetDef AS hs ON hs.Id = h.SheetDefId
                     WHERE h.DocumentId = ti.DocumentId AND h.IsIncluded = 0
                       AND (h.Id = ti.SheetCopyId OR (ti.SheetCopyId IS NULL AND h.CopyOfId IS NULL AND hs.Code = sh.Code)))
        """;

    private static readonly string Batch = $"""
        DECLARE @permit TABLE (Id int NOT NULL PRIMARY KEY, RegistryDefId int NOT NULL, Number nvarchar(1000) NOT NULL, EndsOn date NULL);
        INSERT @permit (Id, RegistryDefId, Number, EndsOn)
        SELECT e.Id, e.RegistryDefId, ISNULL(n.ValueString, e.Code),
               CASE WHEN a.EndsOn < e.ValidTo OR e.ValidTo IS NULL THEN a.EndsOn ELSE e.ValidTo END
          FROM OPENJSON(@registries) AS j
          JOIN dic.RegistryEntry AS e ON e.RegistryDefId = CAST(j.[value] AS int) AND e.IsActive = 1 AND e.IsDeleted = 0
         OUTER APPLY (SELECT TOP (1) NULLIF(LTRIM(RTRIM(v.ValueString)), N'') AS ValueString
                        FROM cfg.RegistryFieldDef AS f
                        JOIN dic.RegistryValue AS v ON v.RegistryEntryId = e.Id AND v.RegistryFieldDefId = f.Id
                       WHERE f.RegistryDefId = e.RegistryDefId AND f.SystemRole = @numberRole) AS n
         OUTER APPLY (SELECT TOP (1) CAST(v.ValueDate AS date) AS EndsOn
                        FROM cfg.RegistryFieldDef AS f
                        JOIN dic.RegistryValue AS v ON v.RegistryEntryId = e.Id AND v.RegistryFieldDefId = f.Id
                       WHERE f.RegistryDefId = e.RegistryDefId AND f.SystemRole = @endRole) AS a;

        -- Due, and no renewal of the same number lasts longer than the time that is asked for: one that has ended, or ends soon too, replaces
        -- nothing, and it is not named itself when no document has it. LastDay: the last day in force that open work can need.
        DECLARE @due TABLE (Id int NOT NULL PRIMARY KEY, RegistryDefId int NOT NULL, Number nvarchar(1000) NOT NULL, EndsOn date NOT NULL,
                            LastDay date NOT NULL);
        INSERT @due (Id, RegistryDefId, Number, EndsOn, LastDay)
        SELECT p.Id, p.RegistryDefId, p.Number, p.EndsOn, CASE WHEN p.EndsOn > @today THEN @today ELSE DATEADD(day, -1, p.EndsOn) END
          FROM @permit AS p
         WHERE p.EndsOn <= @lastEnd
           AND NOT EXISTS (SELECT 1 FROM @permit AS x
                            WHERE x.RegistryDefId = p.RegistryDefId AND UPPER(x.Number) = UPPER(p.Number) AND x.Id <> p.Id
                              AND (x.EndsOn IS NULL OR x.EndsOn > @lastEnd));

        DECLARE @place TABLE (PermitId int NOT NULL, DocumentId bigint NOT NULL, PeriodKey int NULL, TableCode nvarchar(100) NULL, ColumnCode nvarchar(100) NULL);
        IF EXISTS (SELECT 1 FROM @due)
        BEGIN
            DECLARE @period TABLE (ProjectId int NOT NULL, PeriodKey int NOT NULL, IsOpen bit NOT NULL, OpenUntil date NOT NULL,
                                   FirstOfYear int NOT NULL, YearOpenUntil date NULL, PRIMARY KEY (ProjectId, PeriodKey));
            INSERT @period (ProjectId, PeriodKey, IsOpen, OpenUntil, FirstOfYear, YearOpenUntil)
            SELECT x.ProjectId, x.PeriodKey, x.IsOpen, x.OpenUntil, x.FirstOfYear, x.YearOpenUntil
              FROM (SELECT per.ProjectId, per.PeriodKey, CASE WHEN per.State <> @closed THEN 1 ELSE 0 END AS IsOpen,
                           MAX(CASE WHEN per.State <> @closed THEN per.PeriodEnd END) OVER (PARTITION BY per.ProjectId) AS OpenUntil,
                           MIN(per.PeriodKey) OVER (PARTITION BY per.ProjectId, per.PeriodKey / 100) AS FirstOfYear,
                           MAX(CASE WHEN per.State <> @closed THEN per.PeriodEnd END) OVER (PARTITION BY per.ProjectId, per.PeriodKey / 100) AS YearOpenUntil
                      FROM OPENJSON(@projects) AS j
                      JOIN doc.Project AS pr ON pr.Id = CAST(j.[value] AS int) AND pr.Status <> @archived
                      JOIN doc.Period AS per ON per.ProjectId = pr.Id) AS x
             WHERE x.OpenUntil IS NOT NULL;
            DECLARE @project TABLE (Id int NOT NULL PRIMARY KEY, OpenUntil date NOT NULL);
            INSERT @project (Id, OpenUntil) SELECT DISTINCT p.ProjectId, p.OpenUntil FROM @period AS p;
            DECLARE @month TABLE (PeriodKey int NOT NULL PRIMARY KEY);
            INSERT @month (PeriodKey) SELECT DISTINCT p.PeriodKey FROM @period AS p;

            -- The header values between the first and the last of these documents, in one read: no index leads from a permit to them, and a look
            -- for every document costs forty times as much.
            DECLARE @from bigint, @to bigint;
            SELECT @from = MIN(d.Id), @to = MAX(d.Id) FROM @project AS pr JOIN doc.Document AS d ON d.ProjectId = pr.Id;
            DECLARE @header TABLE (DocumentId bigint NOT NULL, HeaderFieldDefId int NOT NULL, PermitId int NOT NULL, LastDay date NOT NULL,
                                   PRIMARY KEY (DocumentId, HeaderFieldDefId));
            INSERT @header (DocumentId, HeaderFieldDefId, PermitId, LastDay)
            SELECT hv.DocumentId, hv.HeaderFieldDefId, u.Id, u.LastDay
              FROM @due AS u
             INNER HASH JOIN doc.DocumentHeaderValue AS hv ON hv.ValueRegistryEntryId = u.Id
             WHERE hv.DocumentId BETWEEN @from AND @to;

            -- The header holds the permit and its history names no other one.
            INSERT @place (PermitId, DocumentId)
            SELECT u.PermitId, d.Id
              FROM @header AS u
              JOIN doc.Document AS d ON d.Id = u.DocumentId
              JOIN @project AS pr ON pr.Id = d.ProjectId AND u.LastDay <= pr.OpenUntil
              JOIN cfg.HeaderFieldDef AS hf ON hf.Id = u.HeaderFieldDefId AND hf.IsDeleted = 0
             WHERE NOT EXISTS (SELECT 1 FROM doc.PermitSegment AS g
                                 JOIN cfg.HeaderFieldDef AS gf ON gf.Id = g.HeaderFieldDefId AND gf.Code = hf.Code
                                WHERE g.DocumentId = d.Id AND g.RegistryEntryId <> u.PermitId);

            -- What the histories say of these permits: a header field, or a row.
            DECLARE @history TABLE (Id int NOT NULL PRIMARY KEY, PermitId int NOT NULL, LastDay date NOT NULL, DocumentId bigint NOT NULL,
                                    ProjectId int NOT NULL, ValidFrom date NOT NULL, HeaderFieldDefId int NULL, SheetCopyId bigint NULL,
                                    RowKey nvarchar(100) NULL, ColumnDefId int NULL);
            INSERT @history (Id, PermitId, LastDay, DocumentId, ProjectId, ValidFrom, HeaderFieldDefId, SheetCopyId, RowKey, ColumnDefId)
            SELECT s.Id, u.Id, u.LastDay, d.Id, d.ProjectId, s.ValidFrom, s.HeaderFieldDefId, s.SheetCopyId, s.RowKey, s.ColumnDefId
              FROM doc.PermitSegment AS s
              JOIN @due AS u ON u.Id = s.RegistryEntryId
              JOIN doc.Document AS d ON d.Id = s.DocumentId
              JOIN @project AS pr ON pr.Id = d.ProjectId AND u.LastDay <= pr.OpenUntil;
            INSERT @place (PermitId, DocumentId)
            SELECT s.PermitId, s.DocumentId
              FROM @history AS s
              JOIN cfg.HeaderFieldDef AS hf ON hf.Id = s.HeaderFieldDefId AND hf.IsDeleted = 0
             WHERE NOT EXISTS (SELECT 1 FROM doc.PermitSegment AS g
                                 JOIN cfg.HeaderFieldDef AS gf ON gf.Id = g.HeaderFieldDefId AND gf.Code = hf.Code
                                WHERE g.DocumentId = s.DocumentId AND g.ValidFrom > s.ValidFrom AND g.RegistryEntryId <> s.PermitId);

            -- The cells of live rows that hold these permits, in the months that still need them.
            DECLARE @cell TABLE (PermitId int NOT NULL, DocumentId bigint NOT NULL, ProjectId int NOT NULL, PeriodKey int NOT NULL, SheetCopyId bigint NULL,
                                 RowKey nvarchar(100) NOT NULL, ColumnDefId int NOT NULL, TableCode nvarchar(100) NOT NULL, ColumnCode nvarchar(100) NOT NULL,
                                 Mode tinyint NOT NULL);
            INSERT @cell (PermitId, DocumentId, ProjectId, PeriodKey, SheetCopyId, RowKey, ColumnDefId, TableCode, ColumnCode, Mode)
            SELECT u.Id, d.Id, d.ProjectId, cv.PeriodKey, ti.SheetCopyId, r.RowKey, cv.ColumnDefId, t.Code, c.Code,
                   CASE WHEN k.Mode = 1 OR (k.Mode = 2 AND ti.PeriodKey = per.FirstOfYear) THEN k.Mode ELSE 0 END
              FROM @month AS m
             CROSS JOIN @due AS u
              JOIN doc.CellValue AS cv ON cv.PeriodKey = m.PeriodKey AND cv.ValueRegistryEntryId = u.Id
              JOIN doc.TableRow AS r ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId AND r.IsDeleted = 0
              JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
              JOIN doc.Document AS d ON d.Id = ti.DocumentId
              JOIN @period AS per ON per.ProjectId = d.ProjectId AND per.PeriodKey = cv.PeriodKey
              JOIN cfg.ColumnDef AS c ON c.Id = cv.ColumnDefId AND c.IsDeleted = 0
              JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId AND t.IsDeleted = 0
              JOIN cfg.SheetDef AS sh ON sh.Id = t.SheetDefId AND sh.IsDeleted = 0
              JOIN cfg.TemplateVersion AS v ON v.Id = sh.TemplateVersionId
             CROSS APPLY (SELECT {ModeOfTable} AS Mode) AS k
             WHERE {NeededMonth} AND {ShownSheet};

            {PermitHistoryUsage.LinkedColumns("SELECT x.ColumnDefId FROM @cell AS x UNION SELECT s.ColumnDefId FROM @history AS s WHERE s.ColumnDefId IS NOT NULL", renamedLater: true)}

            -- Neither the history of the row nor a later month of it says that this permit is not needed any more.
            INSERT @place (PermitId, DocumentId, PeriodKey, TableCode, ColumnCode)
            SELECT DISTINCT x.PermitId, x.DocumentId, x.PeriodKey, x.TableCode, x.ColumnCode
              FROM @cell AS x
             WHERE NOT EXISTS (SELECT 1 FROM doc.PermitSegment AS g
                                 JOIN @linked AS l ON l.SourceId = x.ColumnDefId AND l.Id = g.ColumnDefId
                                WHERE g.DocumentId = x.DocumentId AND ISNULL(g.SheetCopyId, 0) = ISNULL(x.SheetCopyId, 0)
                                  AND g.RowKey = x.RowKey AND g.RegistryEntryId <> x.PermitId)
               AND NOT EXISTS (SELECT 1
                                 FROM @period AS p2
                                 JOIN doc.TableInstance AS ti2 ON ti2.PeriodKey = p2.PeriodKey AND ti2.DocumentId = x.DocumentId
                                  AND ISNULL(ti2.SheetCopyId, 0) = ISNULL(x.SheetCopyId, 0)
                                 JOIN doc.TableRow AS r2 ON r2.PeriodKey = ti2.PeriodKey AND r2.TableInstanceId = ti2.Id AND r2.RowKey = x.RowKey
                                 JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = ti2.TableDefId AND c2.IsDeleted = 0
                                 JOIN @linked AS l ON l.SourceId = x.ColumnDefId AND l.Id = c2.Id
                                 LEFT JOIN doc.CellValue AS v2 ON v2.PeriodKey = r2.PeriodKey AND v2.TableRowId = r2.Id AND v2.ColumnDefId = c2.Id
                                WHERE x.Mode <> 1 AND p2.ProjectId = x.ProjectId AND p2.PeriodKey > x.PeriodKey
                                  AND ((x.Mode = 0 AND (r2.IsDeleted = 1 OR v2.IsEmpty = 1))
                                       OR (r2.IsDeleted = 0 AND v2.ValueRegistryEntryId <> x.PermitId)));

            -- The permit is the last one in the history of a row that is still there.
            INSERT @place (PermitId, DocumentId, PeriodKey, TableCode, ColumnCode)
            SELECT DISTINCT u.PermitId, u.DocumentId, ti.PeriodKey, t.Code, c.Code
              FROM @history AS u
              JOIN @period AS per ON per.ProjectId = u.ProjectId
              JOIN doc.TableInstance AS ti ON ti.PeriodKey = per.PeriodKey AND ti.DocumentId = u.DocumentId
               AND ISNULL(ti.SheetCopyId, 0) = ISNULL(u.SheetCopyId, 0)
              JOIN cfg.ColumnDef AS c ON c.TableDefId = ti.TableDefId AND c.IsDeleted = 0
              JOIN @linked AS l ON l.SourceId = u.ColumnDefId AND l.Id = c.Id
              JOIN doc.TableRow AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.RowKey = u.RowKey AND r.IsDeleted = 0
              JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId AND t.IsDeleted = 0
              JOIN cfg.SheetDef AS sh ON sh.Id = t.SheetDefId AND sh.IsDeleted = 0
              JOIN cfg.TemplateVersion AS v ON v.Id = sh.TemplateVersionId
             CROSS APPLY (SELECT {ModeOfTable} AS Mode) AS k
             WHERE {NeededMonth} AND {ShownSheet}
               AND NOT EXISTS (SELECT 1 FROM doc.PermitSegment AS g
                                 JOIN @linked AS gl ON gl.SourceId = u.ColumnDefId AND gl.Id = g.ColumnDefId
                                WHERE g.DocumentId = u.DocumentId AND ISNULL(g.SheetCopyId, 0) = ISNULL(u.SheetCopyId, 0)
                                  AND g.RowKey = u.RowKey AND g.ValidFrom > u.ValidFrom AND g.RegistryEntryId <> u.PermitId)
               AND (k.Mode <> 0
                    OR NOT EXISTS (SELECT 1
                                     FROM @period AS p2
                                     JOIN doc.TableInstance AS ti2 ON ti2.PeriodKey = p2.PeriodKey AND ti2.DocumentId = u.DocumentId
                                      AND ISNULL(ti2.SheetCopyId, 0) = ISNULL(u.SheetCopyId, 0)
                                     JOIN doc.TableRow AS r2 ON r2.PeriodKey = ti2.PeriodKey AND r2.TableInstanceId = ti2.Id AND r2.RowKey = u.RowKey
                                     JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = ti2.TableDefId AND c2.IsDeleted = 0
                                     JOIN @linked AS l2 ON l2.SourceId = u.ColumnDefId AND l2.Id = c2.Id
                                    WHERE p2.ProjectId = u.ProjectId AND p2.PeriodKey > ti.PeriodKey AND r2.IsDeleted = 1));
        END;

        -- Documents of one project, template and owner have the same limits for a reader: one of them stands for all. Who takes part in single
        -- documents has limits of their own in each, and gets every one.
        SELECT CAST(u.Id AS bigint) AS PermitId, u.RegistryDefId, u.Number, u.EndsOn, d.ProjectId, MIN(d.Id) AS DocumentId, pl.PeriodKey, pl.TableCode, pl.ColumnCode
          FROM @place AS pl
          JOIN @due AS u ON u.Id = pl.PermitId
          JOIN doc.Document AS d ON d.Id = pl.DocumentId
         GROUP BY u.Id, u.RegistryDefId, u.Number, u.EndsOn, d.ProjectId, d.TemplateId, d.CreatedByUserId, CASE WHEN @eachDocument = 1 THEN d.Id END,
                  pl.PeriodKey, pl.TableCode, pl.ColumnCode
         ORDER BY u.EndsOn, u.Number, u.Id;
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<PermitTaskPlace>> ListAsync(
        IReadOnlyCollection<int> registryDefIds, IReadOnlyCollection<int> projectIds, DateOnly today, DateOnly lastEnd, bool eachDocument, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        ArgumentNullException.ThrowIfNull(projectIds);

        return await db.Database.SqlQueryRaw<PermitTaskPlace>(
            Batch,
            new SqlParameter("@registries", JsonSerializer.Serialize(registryDefIds)),
            new SqlParameter("@projects", JsonSerializer.Serialize(projectIds)),
            new SqlParameter("@today", today),
            new SqlParameter("@lastEnd", lastEnd),
            new SqlParameter("@eachDocument", eachDocument),
            new SqlParameter("@numberRole", PermitFieldRoles.Number),
            new SqlParameter("@endRole", PermitFieldRoles.ActualEnd),
            new SqlParameter("@closed", (byte)PeriodState.Closed),
            new SqlParameter("@archived", (byte)ProjectStatus.Archived),
            new SqlParameter("@yearLayout", (byte)TemplateLayout.YearWithMonthColumns),
            new SqlParameter("@monthsInRows", (byte)TableLayoutKind.MonthsInRows)).ToListAsync(ct).ConfigureAwait(false);
    }
}
