using System.Data;
using System.Text.Json;
using Ecr.Application.Permits;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// F354: the same question for everybody at once. The batch is the one of the reader's own question; only the steps that ask one cell after another are
/// replaced: with all cells known, the server chooses the joins by their real number (100,000 cells were 35 pages each, one lookup after another).
/// </summary>
public sealed partial class PermitTaskStore
{
    /// <summary>All projects that are still worked on.</summary>
    private const string AllProjects = "FROM (SELECT p.Id, p.PeriodKind FROM doc.Project AS p WHERE p.Status <> @archived) AS pr";

    /// <summary>The cells of all permits first, by the index; then their rows, tables and documents.</summary>
    private const string CellsAtOnce = $"""
        DECLARE @hit TABLE (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, PermitId int NOT NULL,
                            PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId));
        INSERT @hit (PeriodKey, TableRowId, ColumnDefId, PermitId)
        SELECT cv.PeriodKey, cv.TableRowId, cv.ColumnDefId, u.Id
          FROM @due AS u
         CROSS JOIN (SELECT DISTINCT p.PeriodKey FROM @period AS p WHERE p.IsOpen = 1 OR (p.PeriodKey = p.FirstOfYear AND p.YearOpenUntil IS NOT NULL)) AS m
         INNER LOOP JOIN doc.CellValue AS cv ON cv.PeriodKey = m.PeriodKey AND cv.ValueRegistryEntryId = u.Id;
        INSERT @cell (PermitId, DocumentId, ProjectId, PeriodKey, SheetCopyId, RowKey, ColumnDefId, Mode)
        SELECT u.Id, d.Id, d.ProjectId, cv.PeriodKey, ti.SheetCopyId, r.RowKey, cv.ColumnDefId,
               CASE WHEN k.Mode = 2 AND ti.PeriodKey <> per.FirstOfYear THEN 0 ELSE k.Mode END
          FROM @hit AS cv
          JOIN @due AS u ON u.Id = cv.PermitId
          JOIN doc.TableRow AS r ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId AND r.IsDeleted = 0
          JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
          JOIN doc.Document AS d ON d.Id = ti.DocumentId
          JOIN @period AS per ON per.ProjectId = d.ProjectId AND per.PeriodKey = cv.PeriodKey
          JOIN cfg.ColumnDef AS c ON c.Id = cv.ColumnDefId AND c.IsDeleted = 0
          JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId AND t.IsDeleted = 0
          JOIN cfg.SheetDef AS sh ON sh.Id = t.SheetDefId AND sh.IsDeleted = 0
          JOIN cfg.TemplateVersion AS v ON v.Id = sh.TemplateVersionId
         CROSS APPLY (SELECT {ModeOfTable} AS Mode) AS k
         WHERE {NeededMonth} AND NOT EXISTS (
               SELECT 1 FROM doc.DocumentSheet AS h JOIN cfg.SheetDef AS hs ON hs.Id = h.SheetDefId
                WHERE h.DocumentId = ti.DocumentId AND h.IsIncluded = 0
                  AND (h.Id = ti.SheetCopyId OR (ti.SheetCopyId IS NULL AND h.CopyOfId IS NULL AND hs.Code = sh.Code)))
        OPTION (RECOMPILE);
        """;

    /// <summary>
    /// The checks of <see cref="ChecksOfEach"/> for all rows together, one after the other. A history and a later month name the project by their own
    /// document: joined by the column alone, every project of a template would meet the rows of all.
    /// </summary>
    private const string ChecksAtOnce = """
        DELETE x
          FROM @cell AS x
         WHERE EXISTS (SELECT 1
                         FROM doc.PermitSegment AS g
                         JOIN doc.Document AS gd ON gd.Id = g.DocumentId
                         JOIN @linked AS l ON l.ProjectId = gd.ProjectId AND l.Id = g.ColumnDefId
                        WHERE g.TableDefId IS NOT NULL AND g.DocumentId = x.DocumentId AND l.SourceId = x.ColumnDefId AND g.RowKey = x.RowKey
                          AND ISNULL(g.SheetCopyId, 0) = ISNULL(x.SheetCopyId, 0) AND g.RegistryEntryId <> x.PermitId)
        OPTION (RECOMPILE);
        DELETE x
          FROM @cell AS x
         WHERE x.Mode IN (0, 2)
           AND EXISTS (SELECT 1
                         FROM doc.TableInstance AS ti2
                         JOIN doc.Document AS d2 ON d2.Id = ti2.DocumentId
                         JOIN @period AS p2 ON p2.ProjectId = d2.ProjectId AND p2.PeriodKey = ti2.PeriodKey
                         JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = ti2.TableDefId AND c2.IsDeleted = 0
                         JOIN @linked AS l ON l.ProjectId = d2.ProjectId AND l.Id = c2.Id
                         JOIN doc.TableRow AS r2 ON r2.PeriodKey = ti2.PeriodKey AND r2.TableInstanceId = ti2.Id
                         LEFT JOIN doc.CellValue AS v2 ON v2.PeriodKey = r2.PeriodKey AND v2.TableRowId = r2.Id AND v2.ColumnDefId = c2.Id
                        WHERE ti2.DocumentId = x.DocumentId AND l.SourceId = x.ColumnDefId AND r2.RowKey = x.RowKey AND ti2.PeriodKey > x.PeriodKey
                          AND ISNULL(ti2.SheetCopyId, 0) = ISNULL(x.SheetCopyId, 0)
                          AND ((x.Mode = 0 AND (r2.IsDeleted = 1 OR v2.IsEmpty = 1))
                               OR (r2.IsDeleted = 0 AND v2.ValueRegistryEntryId <> x.PermitId)))
        OPTION (RECOMPILE);
        INSERT @place (PermitId, DocumentId, PeriodKey, ColumnDefId)
        SELECT DISTINCT x.PermitId, x.DocumentId, x.PeriodKey, x.ColumnDefId FROM @cell AS x;
        """;

    /// <summary>
    /// The permits, then for each of them only what the rights are decided by. The document that stands for the others is the same for all permits, so the
    /// limits of a reader are asked for few documents. A document with an assignment stands for itself alone: who takes part in it has limits of their own.
    /// </summary>
    private const string PermitsAndPlaces = """
        SELECT CAST(u.Id AS bigint), u.RegistryDefId, u.Number, u.EndsOn
          FROM @due AS u
         WHERE EXISTS (SELECT 1 FROM @place AS pl WHERE pl.PermitId = u.Id)
         ORDER BY u.EndsOn, u.Number, u.Id;
        SELECT CAST(g.PermitId AS bigint), g.ProjectId, g.PeriodKey, g.ColumnDefId,
               MIN(MIN(g.DocumentId)) OVER (PARTITION BY g.ProjectId, g.TemplateId, g.CreatedByUserId, g.Own),
               CASE WHEN g.Own IS NULL THEN g.CreatedByUserId END
          FROM (SELECT pl.PermitId, pl.PeriodKey, pl.ColumnDefId, d.Id AS DocumentId, d.ProjectId, d.TemplateId, d.CreatedByUserId,
                       CASE WHEN EXISTS (SELECT 1 FROM doc.EditAssignment AS a WHERE a.DocumentId = d.Id) THEN d.Id END AS Own
                  FROM @place AS pl
                  JOIN doc.Document AS d ON d.Id = pl.DocumentId) AS g
         GROUP BY g.PermitId, g.ProjectId, g.TemplateId, g.CreatedByUserId, g.Own, g.PeriodKey, g.ColumnDefId
        OPTION (RECOMPILE);
        """;

    private static readonly string BatchOfAll = Compose(AllProjects, CellsAtOnce, ChecksAtOnce, PermitsAndPlaces);

    /// <inheritdoc />
    public Task<PermitTaskIndex> SearchAllAsync(IReadOnlyCollection<int> registryDefIds, DateOnly today, DateOnly lastEnd, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryDefIds);
        return db.Database.CreateExecutionStrategy().ExecuteAsync(token => ReadAllAsync(registryDefIds, today, lastEnd, token), ct);
    }

    private async Task<PermitTaskIndex> ReadAllAsync(IReadOnlyCollection<int> registryDefIds, DateOnly today, DateOnly lastEnd, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = CommandOfAll(registryDefIds, today, lastEnd);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var index = new PermitTaskIndex.Builder();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                index.AddPermit(reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetFieldValue<DateOnly>(3));
            }

            await reader.NextResultAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                index.AddPlace(
                    reader.GetInt64(0),
                    new PermitTaskPlaceKind(reader.GetInt32(1), reader.GetInt64(4), Number(reader, 2), Number(reader, 3), Number(reader, 5)));
            }

            return index.Build();

            static int? Number(SqlDataReader row, int column) => row.IsDBNull(column) ? null : row.GetInt32(column);
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The command of <see cref="SearchAllAsync"/> on the connection of the context.</summary>
    internal SqlCommand CommandOfAll(IReadOnlyCollection<int> registryDefIds, DateOnly today, DateOnly lastEnd)
    {
        var command = ((SqlConnection)db.Database.GetDbConnection()).CreateCommand();
        command.CommandText = BatchOfAll;
        command.CommandTimeout = db.Database.GetCommandTimeout() ?? command.CommandTimeout;
        command.Parameters.Add("@registries", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(registryDefIds);
        command.Parameters.Add("@only", SqlDbType.NVarChar, -1).Value = DBNull.Value;
        command.Parameters.Add("@most", SqlDbType.Int).Value = int.MaxValue;
        command.Parameters.Add("@today", SqlDbType.Date).Value = today;
        command.Parameters.Add("@lastEnd", SqlDbType.Date).Value = lastEnd;
        command.Parameters.AddRange(Constants());
        return command;
    }

    /// <summary>The values of the program that both batches name.</summary>
    private static SqlParameter[] Constants() =>
    [
        new("@numberRole", PermitFieldRoles.Number),
        new("@endRole", PermitFieldRoles.ActualEnd),
        new("@closed", (byte)PeriodState.Closed),
        new("@archived", (byte)ProjectStatus.Archived),
        new("@yearLayout", (byte)TemplateLayout.YearWithMonthColumns),
        new("@monthsInRows", (byte)TableLayoutKind.MonthsInRows),

        // Named: a constant zero without the name is taken for the type of the parameter, not for its value.
        new("@monthsInColumns", value: (byte)TableLayoutKind.MonthsInColumns),
        new("@perPeriod", (byte)TableLayoutKind.PerPeriodInstance),
        new("@monthly", value: (byte)PeriodKind.Monthly),
    ];
}
