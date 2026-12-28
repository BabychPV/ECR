using System.Text.Json;
using Ecr.Application.Permits;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IPermitTaskStore"/> as one batch of T-SQL: only reading, no database objects of its own.</summary>
/// <remarks>
/// The permits are narrowed first (the end, a renewal), so documents are asked only about the few that remain. A cell is found by the index
/// "period, permit" in the periods of the projects that are still worked on: closed years are not touched. A header value has no index by the
/// permit: the documents of these projects are looked through once, by the key, and only for the header fields that hold a permit.
/// <para>
/// A template of the year layout keeps the permit of a row once, in the first month of the year (<see cref="AnnualPeriodRule.IsKeptOnce"/>): that
/// cell is the permit of every month, and a cell of the same row in a later month is a leftover nobody reads. A copy of a sheet keeps its months
/// apart, and a row of it has its own permit: it follows only cells and history of the same copy.
/// </para>
/// <para>
/// A row added after a month was approved counts like the others: it is no part of that month, but the months after it need its permit.
/// </para>
/// </remarks>
public sealed class PermitTaskStore(EcrDbContext db) : IPermitTaskStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<PermitTaskRow>> ListAsync(
        IReadOnlyCollection<int> registryDefIds, IReadOnlyCollection<int> projectIds, DateOnly today, DateOnly lastEnd, int take, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        ArgumentNullException.ThrowIfNull(projectIds);

        var registries = JsonSerializer.Serialize(registryDefIds);
        var projects = JsonSerializer.Serialize(projectIds);
        var year = (byte)TemplateLayout.YearWithMonthColumns;
        var (perPeriod, inColumns) = ((byte)TableLayoutKind.PerPeriodInstance, (byte)TableLayoutKind.MonthsInColumns);
        return await db.Database.SqlQuery<PermitTaskRow>(
            $"""
            DECLARE @today date = {today}, @lastEnd date = {lastEnd};
            DECLARE @permit TABLE (Id int NOT NULL PRIMARY KEY, RegistryDefId int NOT NULL, Number nvarchar(1000) NOT NULL, EndsOn date NULL);
            INSERT @permit (Id, RegistryDefId, Number, EndsOn)
            SELECT e.Id, e.RegistryDefId, ISNULL(n.ValueString, e.Code),
                   CASE WHEN a.EndsOn < e.ValidTo OR e.ValidTo IS NULL THEN a.EndsOn ELSE e.ValidTo END
              FROM OPENJSON({registries}) AS j
              JOIN dic.RegistryEntry AS e ON e.RegistryDefId = CAST(j.[value] AS int) AND e.IsActive = 1 AND e.IsDeleted = 0
             OUTER APPLY (SELECT TOP (1) NULLIF(LTRIM(RTRIM(v.ValueString)), N'') AS ValueString
                            FROM cfg.RegistryFieldDef AS f
                            JOIN dic.RegistryValue AS v ON v.RegistryEntryId = e.Id AND v.RegistryFieldDefId = f.Id
                           WHERE f.RegistryDefId = e.RegistryDefId AND f.SystemRole = {PermitFieldRoles.Number}) AS n
             OUTER APPLY (SELECT TOP (1) CAST(v.ValueDate AS date) AS EndsOn
                            FROM cfg.RegistryFieldDef AS f
                            JOIN dic.RegistryValue AS v ON v.RegistryEntryId = e.Id AND v.RegistryFieldDefId = f.Id
                           WHERE f.RegistryDefId = e.RegistryDefId AND f.SystemRole = {PermitFieldRoles.ActualEnd}) AS a;

            -- Due, and no renewal of the same number is active. LastDay: the last day in force that work which is still open can need.
            DECLARE @due TABLE (Id int NOT NULL PRIMARY KEY, RegistryDefId int NOT NULL, Number nvarchar(1000) NOT NULL, EndsOn date NOT NULL,
                                LastDay date NOT NULL);
            INSERT @due (Id, RegistryDefId, Number, EndsOn, LastDay)
            SELECT p.Id, p.RegistryDefId, p.Number, p.EndsOn, CASE WHEN p.EndsOn > @today THEN @today ELSE DATEADD(day, -1, p.EndsOn) END
              FROM @permit AS p
             WHERE p.EndsOn <= @lastEnd
               AND NOT EXISTS (SELECT 1 FROM @permit AS x
                                WHERE x.RegistryDefId = p.RegistryDefId AND UPPER(x.Number) = UPPER(p.Number) AND x.Id <> p.Id
                                  AND (x.EndsOn IS NULL OR x.EndsOn > p.EndsOn));

            DECLARE @project TABLE (Id int NOT NULL PRIMARY KEY, OpenUntil date NOT NULL);
            DECLARE @month TABLE (PeriodKey int NOT NULL PRIMARY KEY);
            DECLARE @place TABLE (PermitId int NOT NULL);
            IF EXISTS (SELECT 1 FROM @due)
            BEGIN
                INSERT @project (Id, OpenUntil)
                SELECT pr.Id, MAX(per.PeriodEnd)
                  FROM OPENJSON({projects}) AS j
                  JOIN doc.Project AS pr ON pr.Id = CAST(j.[value] AS int) AND pr.Status <> {(byte)ProjectStatus.Archived}
                  JOIN doc.Period AS per ON per.ProjectId = pr.Id AND per.State <> {(byte)PeriodState.Closed}
                 GROUP BY pr.Id;
                INSERT @month (PeriodKey) SELECT DISTINCT per.PeriodKey FROM @project AS pr JOIN doc.Period AS per ON per.ProjectId = pr.Id;

                -- The header holds the permit and its history names no other one.
                INSERT @place (PermitId)
                SELECT hv.ValueRegistryEntryId
                  FROM OPENJSON({registries}) AS j
                  JOIN cfg.HeaderFieldDef AS hf ON hf.LookupRegistryDefId = CAST(j.[value] AS int) AND hf.IsDeleted = 0
                 CROSS JOIN @project AS pr
                  JOIN doc.Document AS d ON d.ProjectId = pr.Id
                  JOIN doc.DocumentHeaderValue AS hv ON hv.DocumentId = d.Id AND hv.HeaderFieldDefId = hf.Id
                  JOIN @due AS u ON u.Id = hv.ValueRegistryEntryId AND u.LastDay <= pr.OpenUntil
                 WHERE NOT EXISTS (SELECT 1 FROM doc.PermitSegment AS g
                                    WHERE g.DocumentId = d.Id AND g.HeaderFieldDefId = hv.HeaderFieldDefId AND g.RegistryEntryId <> u.Id);

                -- The permit is the last one in the history of a header field, or of a row that is still there.
                INSERT @place (PermitId)
                SELECT s.RegistryEntryId
                  FROM doc.PermitSegment AS s
                  JOIN @due AS u ON u.Id = s.RegistryEntryId
                  JOIN doc.Document AS d ON d.Id = s.DocumentId
                  JOIN @project AS pr ON pr.Id = d.ProjectId AND u.LastDay <= pr.OpenUntil
                 WHERE NOT EXISTS (SELECT 1 FROM doc.PermitSegment AS g
                                    WHERE g.DocumentId = s.DocumentId AND g.ValidFrom > s.ValidFrom AND g.RegistryEntryId <> s.RegistryEntryId
                                      AND EXISTS (SELECT g.HeaderFieldDefId, g.TableDefId, g.SheetCopyId, g.RowKey, g.ColumnDefId
                                                  INTERSECT
                                                  SELECT s.HeaderFieldDefId, s.TableDefId, s.SheetCopyId, s.RowKey, s.ColumnDefId))
                   AND (s.HeaderFieldDefId IS NOT NULL
                        OR EXISTS (SELECT 1
                                     FROM cfg.TableDef AS t
                                     JOIN @month AS m ON 1 = 1
                                     JOIN doc.Period AS per ON per.ProjectId = d.ProjectId AND per.PeriodKey = m.PeriodKey
                                     JOIN doc.TableInstance AS ti ON ti.PeriodKey = m.PeriodKey AND ti.DocumentId = s.DocumentId
                                      AND ISNULL(ti.SheetCopyId, 0) = ISNULL(s.SheetCopyId, 0)
                                     JOIN cfg.TableDef AS t2 ON t2.Id = ti.TableDefId AND t2.Code = t.Code
                                     JOIN doc.TableRow AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.RowKey = s.RowKey
                                      AND r.IsDeleted = 0
                                     JOIN cfg.SheetDef AS sh ON sh.Id = t2.SheetDefId
                                     JOIN cfg.TemplateVersion AS v ON v.Id = sh.TemplateVersionId
                                    WHERE t.Id = s.TableDefId
                                      AND (per.PeriodEnd >= u.LastDay
                                           OR (v.Layout = {year} AND ti.SheetCopyId IS NULL AND t2.LayoutKind IN ({perPeriod}, {inColumns})))));
            END;

            SELECT TOP ({take}) CAST(u.Id AS bigint) AS Id, u.RegistryDefId, u.Number, u.EndsOn
              FROM @due AS u
             WHERE EXISTS (
                   SELECT 1 FROM @place AS pl WHERE pl.PermitId = u.Id
                   UNION ALL
                   -- A live row holds the permit; neither its history nor a later month of the same row names another one.
                   SELECT 1
                     FROM @month AS m
                     JOIN doc.CellValue AS cv ON cv.PeriodKey = m.PeriodKey AND cv.ValueRegistryEntryId = u.Id
                     JOIN doc.TableRow AS r ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId AND r.IsDeleted = 0
                     JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
                     JOIN doc.Document AS d ON d.Id = ti.DocumentId
                     JOIN @project AS pr ON pr.Id = d.ProjectId AND u.LastDay <= pr.OpenUntil
                     JOIN doc.Period AS per ON per.ProjectId = d.ProjectId AND per.PeriodKey = cv.PeriodKey
                     JOIN cfg.ColumnDef AS c ON c.Id = cv.ColumnDefId
                     JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId
                     JOIN cfg.SheetDef AS sh ON sh.Id = t.SheetDefId
                     JOIN cfg.TemplateVersion AS v ON v.Id = sh.TemplateVersionId
                    CROSS APPLY (SELECT CASE WHEN v.Layout = {year} AND ti.SheetCopyId IS NULL AND t.LayoutKind IN ({perPeriod}, {inColumns})
                                             THEN 1 ELSE 0 END AS Once) AS k
                    WHERE ((k.Once = 0 AND (u.EndsOn > @today OR per.PeriodEnd >= u.LastDay))
                           OR (k.Once = 1 AND NOT EXISTS (SELECT 1 FROM doc.Period AS f
                                                           WHERE f.ProjectId = d.ProjectId AND f.PeriodKey < cv.PeriodKey
                                                             AND f.PeriodKey / 100 = cv.PeriodKey / 100)))
                      AND NOT EXISTS (SELECT 1 FROM doc.PermitSegment AS g
                                        JOIN cfg.TableDef AS gt ON gt.Id = g.TableDefId AND gt.Code = t.Code
                                        JOIN cfg.ColumnDef AS gc ON gc.Id = g.ColumnDefId AND gc.Code = c.Code
                                       WHERE g.DocumentId = d.Id AND ISNULL(g.SheetCopyId, 0) = ISNULL(ti.SheetCopyId, 0)
                                         AND g.RowKey = r.RowKey AND g.RegistryEntryId <> u.Id)
                      AND NOT EXISTS (SELECT 1
                                        FROM @month AS m2
                                        JOIN doc.TableInstance AS ti2 ON ti2.PeriodKey = m2.PeriodKey AND ti2.DocumentId = d.Id
                                         AND ISNULL(ti2.SheetCopyId, 0) = ISNULL(ti.SheetCopyId, 0)
                                        JOIN cfg.TableDef AS t2 ON t2.Id = ti2.TableDefId AND t2.Code = t.Code
                                        JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = t2.Id AND c2.Code = c.Code
                                        JOIN doc.TableRow AS r2 ON r2.PeriodKey = ti2.PeriodKey AND r2.TableInstanceId = ti2.Id AND r2.RowKey = r.RowKey
                                         AND r2.IsDeleted = 0
                                        JOIN doc.CellValue AS v2 ON v2.PeriodKey = r2.PeriodKey AND v2.TableRowId = r2.Id AND v2.ColumnDefId = c2.Id
                                       WHERE k.Once = 0 AND m2.PeriodKey > cv.PeriodKey AND v2.ValueRegistryEntryId IS NOT NULL AND v2.ValueRegistryEntryId <> u.Id))
             ORDER BY u.EndsOn, u.Number, u.Id;
            """).ToListAsync(ct).ConfigureAwait(false);
    }
}
