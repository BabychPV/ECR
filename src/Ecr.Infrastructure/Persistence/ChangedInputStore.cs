// src/Ecr.Infrastructure/Persistence/ChangedInputStore.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <inheritdoc cref="IChangedInputStore"/>
/// <remarks>
/// One command. The journal is read from the calculation on, by the index of the document and month; the column of every such edit is looked
/// up, as the freshness of a sheet does. A mark <see cref="CellChangeOrigins.ReadByOtherMonth"/> is written right after the edit it speaks of,
/// under the month that reads the value: the newest edit of the other months of the year not later than the mark is that edit.
/// </remarks>
public sealed class ChangedInputStore(EcrDbContext db) : IChangedInputStore
{
    private static readonly string Sql = $$"""
        WITH Entries AS (
            SELECT cd.TableDefId, c.ChangedAt, c.ChangedByUserId, c.Origin
              FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
              JOIN cfg.ColumnDef AS cd ON cd.Id = c.ColumnDefId
             WHERE c.DocumentId = {0} AND c.PeriodKey = {1} AND c.ChangedAt > {2} AND c.Origin NOT IN ({{CellChangeOrigins.NotInputOriginsSql}})
            UNION ALL
            SELECT rc.TableDefId, rc.ChangedAt, rc.ChangedByUserId, rc.Origin
              FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
             WHERE rc.DocumentId = {0} AND rc.PeriodKey = {1} AND rc.ChangedAt > {2} AND rc.Origin NOT IN ({{CellChangeOrigins.NotInputOriginsSql}})),
        Ranked AS (
            SELECT t.SheetDefId, e.ChangedAt, e.ChangedByUserId, e.Origin,
                   ROW_NUMBER() OVER (PARTITION BY t.SheetDefId, CASE WHEN e.Origin = N'{{CellChangeOrigins.ReadByOtherMonth}}' THEN 1 ELSE 0 END
                                      ORDER BY e.ChangedAt DESC, e.ChangedByUserId) AS N
              FROM Entries AS e
              JOIN cfg.TableDef AS t ON t.Id = e.TableDefId
             WHERE {3} = CAST(0 AS bit) OR t.Id IN (SELECT CAST(j.value AS int) FROM OPENJSON({4}) AS j)),
        Found AS (
            SELECT r.Origin AS Cause,
                   CASE WHEN r.Origin <> N'{{CellChangeOrigins.ReadByOtherMonth}}' THEN {1} ELSE edit.PeriodKey END AS PeriodKey,
                   COALESCE(edit.SheetDefId, r.SheetDefId) AS SheetDefId,
                   COALESCE(edit.ChangedAt, r.ChangedAt) AS ChangedAt,
                   COALESCE(edit.ChangedByUserId, r.ChangedByUserId) AS ByUserId
              FROM Ranked AS r
              OUTER APPLY (
                   SELECT TOP (1) o.PeriodKey, ot.SheetDefId, o.ChangedAt, o.ChangedByUserId
                     FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS k(m)
                    CROSS APPLY (
                          SELECT TOP (1) x.PeriodKey, x.TableDefId, x.ChangedAt, x.ChangedByUserId
                            FROM (SELECT cell.* FROM (
                                    SELECT TOP (1) c.PeriodKey, cd.TableDefId, c.ChangedAt, c.ChangedByUserId
                                      FROM aud.CellChange AS c WITH (FORCESEEK (IX_CellChange_DocPeriodChanged (DocumentId, PeriodKey, ChangedAt)))
                                      JOIN cfg.ColumnDef AS cd ON cd.Id = c.ColumnDefId
                                     WHERE c.DocumentId = {0} AND c.PeriodKey = {1} / 100 * 100 + k.m AND c.ChangedAt <= r.ChangedAt AND c.ChangedAt > {2}
                                       AND c.Origin NOT IN ({{CellChangeOrigins.NotInputOriginsSql}})
                                     ORDER BY c.ChangedAt DESC) AS cell
                                  UNION ALL
                                  SELECT line.* FROM (
                                    SELECT TOP (1) rc.PeriodKey, rc.TableDefId, rc.ChangedAt, rc.ChangedByUserId
                                      FROM aud.RowChange AS rc WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey, ChangedAt)))
                                     WHERE rc.DocumentId = {0} AND rc.PeriodKey = {1} / 100 * 100 + k.m AND rc.ChangedAt <= r.ChangedAt AND rc.ChangedAt > {2}
                                       AND rc.Action <> 3 AND rc.Origin NOT IN ({{CellChangeOrigins.NotInputOriginsSql}})
                                     ORDER BY rc.ChangedAt DESC) AS line) AS x
                           ORDER BY x.ChangedAt DESC) AS o
                     JOIN cfg.TableDef AS ot ON ot.Id = o.TableDefId
                    WHERE r.Origin = N'{{CellChangeOrigins.ReadByOtherMonth}}' AND {1} / 100 * 100 + k.m <> {1}
                    ORDER BY o.ChangedAt DESC) AS edit
             WHERE r.N = 1)
        SELECT f.SheetDefId, f.PeriodKey, f.ChangedAt, f.ByUserId, u.DisplayName AS ByName, f.Cause
          FROM Found AS f
          LEFT JOIN sec.[User] AS u ON u.Id = f.ByUserId
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ChangedInput>> LastBySheetAsync(
        long documentId, int periodKey, DateTime since, IReadOnlyCollection<int>? tableDefIds, CancellationToken ct)
    {
        var found = await db.Database
            .SqlQuery<Row>(FormattableStringFactory.Create(
                Sql, documentId, periodKey, since, tableDefIds is not null, JsonSerializer.Serialize(tableDefIds ?? [])))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return
        [
            .. found
                .Select(f => new ChangedInput(
                    f.SheetDefId, f.PeriodKey, DateTime.SpecifyKind(f.ChangedAt, DateTimeKind.Utc), f.ByUserId is 0 ? null : f.ByUserId, f.ByName, f.Cause))
                .Distinct()
                .OrderByDescending(f => f.ChangedAt).ThenBy(f => f.SheetDefId),
        ];
    }

    private sealed record Row(int SheetDefId, int? PeriodKey, DateTime ChangedAt, int? ByUserId, string? ByName, string Cause);
}
