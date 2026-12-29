// src/Ecr.Infrastructure/Persistence/CellFillers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="ICellFillers"/>: one command over the settings, no data of documents is read.</summary>
public sealed class CellFillers(EcrDbContext db) : ICellFillers
{
    private sealed record Found(int ColumnDefId, string Column, string? RowKey, int Kind, string? AskedRow);

    /// <summary>Name of the lock, with the table after it.</summary>
    private const string Resource = "ecr.cell-fillers:";

    private sealed record Shared(string Column, string? RowKey, int Formulas, int Bindings, int Mappings, int Windows, int Events);

    /// <inheritdoc />
    public async Task HoldAsync(IReadOnlyCollection<int> columnDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columnDefIds);
        var table = await db.ColumnDefs.AsNoTracking().Where(c => columnDefIds.Contains(c.Id)).MinAsync(c => (int?)c.TableDefId, ct).ConfigureAwait(false);
        if (table is { } id)
        {
            await PublicationOrder
                .EnterAsync(db, Resource + id.ToString(CultureInfo.InvariantCulture), "Exclusive", LockWaitGuard.MessageKey, ct)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SharedCell>> SharedOfSourceAsync(int sourceEntityId, CancellationToken ct)
    {
        // The events make rows with keys of their own: only the time windows of the column can meet them.
        var shared = await db.Database
            .SqlQuery<Shared>(
                $"""
                SELECT c.Code AS [Column], own.RowKey, n.Formulas, n.Bindings, n.Mappings, n.Windows, n.Events
                  FROM (SELECT b.ColumnDefId, b.RowKey
                          FROM ext.EntityFieldMap AS a
                          JOIN ext.CellSourceBinding AS b ON b.EntityFieldMapId = a.Id AND b.IsActive = 1
                         WHERE a.SourceEntityId = {sourceEntityId}
                        UNION
                        SELECT m.TargetColumnDefId, m.TargetRowKey
                          FROM ext.EntityFieldMap AS m
                         WHERE m.SourceEntityId = {sourceEntityId} AND m.IsActive = 1
                           AND m.TargetColumnDefId IS NOT NULL AND m.TargetRowKey IS NOT NULL
                        UNION
                        SELECT t.TargetColumnDefId, CAST(NULL AS nvarchar(100))
                          FROM ext.SourceEventMap AS e
                          JOIN ext.SourceEventFieldMap AS t ON t.SourceEventMapId = e.Id
                         WHERE e.SourceEntityId = {sourceEntityId} AND e.IsActive = 1) AS own
                  JOIN cfg.ColumnDef AS c ON c.Id = own.ColumnDefId AND c.IsDeleted = 0
                 CROSS APPLY (
                       SELECT CASE WHEN own.RowKey IS NOT NULL
                                    AND (c.DataType IN ({(byte)CellDataType.Formula}, {(byte)CellDataType.Calculated})
                                         OR EXISTS (SELECT 1
                                                      FROM cfg.FormulaDef AS f
                                                      LEFT JOIN cfg.RowDef AS r ON r.Id = f.RowDefId
                                                     WHERE f.TableDefId = c.TableDefId AND f.IsDeleted = 0
                                                       AND (f.RowDefId IS NULL OR (r.RowKey = own.RowKey AND r.IsDeleted = 0))
                                                       AND (f.ColumnDefId = c.Id
                                                            OR (f.ColumnDefId IS NULL
                                                                AND c.DataType IN ({(byte)CellDataType.Int}, {(byte)CellDataType.Decimal})))))
                                   THEN 1 ELSE 0 END AS Formulas,
                              (SELECT COUNT(*) FROM ext.CellSourceBinding AS b
                                WHERE b.ColumnDefId = c.Id AND b.RowKey = own.RowKey AND b.IsActive = 1) AS Bindings,
                              (SELECT COUNT(*) FROM ext.EntityFieldMap AS m
                                WHERE m.TargetColumnDefId = c.Id AND m.TargetRowKey = own.RowKey AND m.IsActive = 1) AS Mappings,
                              (SELECT COUNT(*) FROM ext.RowWindowMap AS w
                                WHERE w.TableDefId = c.TableDefId AND w.TargetColumnDefId = c.Id AND w.IsActive = 1) AS Windows,
                              CASE WHEN own.RowKey IS NULL THEN 1 ELSE 0 END AS Events) AS n
                 WHERE n.Formulas + n.Bindings + n.Mappings + n.Windows + n.Events > 1
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return
        [
            .. shared
                .OrderBy(s => s.Column, StringComparer.Ordinal)
                .ThenBy(s => s.RowKey, StringComparer.Ordinal)
                .Select(s => new SharedCell(
                    s.Column, s.RowKey,
                    [
                        .. Enumerable.Repeat(CellFillerKind.Formula, s.Formulas),
                        .. Enumerable.Repeat(CellFillerKind.Binding, s.Bindings),
                        .. Enumerable.Repeat(CellFillerKind.Mapping, s.Mappings),
                        .. Enumerable.Repeat(CellFillerKind.RowWindow, s.Windows),
                        .. Enumerable.Repeat(CellFillerKind.Events, s.Events),
                    ])),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellFiller>> FindAsync(IReadOnlyCollection<int> columnDefIds, string? rowKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columnDefIds);
        var found = await FoundAsync(columnDefIds.Select(c => (c, rowKey)), ct).ConfigureAwait(false);
        return [.. found.Select(f => new CellFiller(f.ColumnDefId, f.Column, f.RowKey, (CellFillerKind)f.Kind))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellFiller>> FindCellsAsync(IReadOnlyCollection<(int ColumnDefId, string RowKey)> cells, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);
        var found = await FoundAsync(cells.Select(c => (c.ColumnDefId, (string?)c.RowKey)), ct).ConfigureAwait(false);
        return [.. found.Select(f => new CellFiller(f.ColumnDefId, f.Column, f.AskedRow, (CellFillerKind)f.Kind))];
    }

    private async Task<List<Found>> FoundAsync(IEnumerable<(int ColumnDefId, string? RowKey)> cells, CancellationToken ct)
    {
        var ids = JsonSerializer.Serialize(cells.Select(c => new { c = c.ColumnDefId, r = c.RowKey }));

        // A formula of a row without a column writes the numbers of its row (FormulaOutputs.TotalsOfRows).
        // A mapping counts in any state: a paused one can be started again. A binding that was removed does not come back.
        var found = await db.Database
            .SqlQuery<Found>(
                $"""
                SELECT c.Id AS ColumnDefId, c.Code AS [Column], w.RowKey, w.Kind, asked.RowKey AS AskedRow
                  FROM (SELECT DISTINCT x.c AS Id, x.r AS RowKey FROM OPENJSON({ids}) WITH (c int, r nvarchar(100)) AS x) AS asked
                  JOIN cfg.ColumnDef AS c ON c.Id = asked.Id
                 CROSS APPLY (
                       SELECT CAST(NULL AS nvarchar(100)) AS RowKey, {(int)CellFillerKind.Formula} AS Kind
                        WHERE c.DataType IN ({(byte)CellDataType.Formula}, {(byte)CellDataType.Calculated})
                           OR (asked.RowKey IS NOT NULL
                               AND EXISTS (SELECT 1
                                             FROM cfg.FormulaDef AS f
                                             LEFT JOIN cfg.RowDef AS r ON r.Id = f.RowDefId
                                            WHERE f.TableDefId = c.TableDefId AND f.IsDeleted = 0
                                              AND (f.RowDefId IS NULL OR (r.RowKey = asked.RowKey AND r.IsDeleted = 0))
                                              AND (f.ColumnDefId = c.Id
                                                   OR (f.ColumnDefId IS NULL
                                                       AND c.DataType IN ({(byte)CellDataType.Int}, {(byte)CellDataType.Decimal})))))
                       UNION ALL
                       SELECT MIN(b.RowKey), {(int)CellFillerKind.Binding}
                         FROM ext.CellSourceBinding AS b
                        WHERE b.ColumnDefId = c.Id AND b.IsActive = 1 AND (asked.RowKey IS NULL OR b.RowKey = asked.RowKey)
                       HAVING COUNT(*) > 0
                       UNION ALL
                       SELECT MIN(m.TargetRowKey), {(int)CellFillerKind.Mapping}
                         FROM ext.EntityFieldMap AS m
                        WHERE m.TargetColumnDefId = c.Id AND m.TargetRowKey IS NOT NULL AND (asked.RowKey IS NULL OR m.TargetRowKey = asked.RowKey)
                       HAVING COUNT(*) > 0
                       UNION ALL
                       SELECT CAST(NULL AS nvarchar(100)), {(int)CellFillerKind.RowWindow}
                        WHERE EXISTS (SELECT 1 FROM ext.RowWindowMap AS n WHERE n.TableDefId = c.TableDefId AND n.TargetColumnDefId = c.Id)
                       UNION ALL
                       SELECT CAST(NULL AS nvarchar(100)), {(int)CellFillerKind.Events}
                        WHERE asked.RowKey IS NULL
                          AND EXISTS (SELECT 1
                                        FROM ext.SourceEventMap AS e
                                        JOIN ext.SourceEventFieldMap AS t ON t.SourceEventMapId = e.Id
                                       WHERE e.TableDefId = c.TableDefId AND t.TargetColumnDefId = c.Id)) AS w
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. found.OrderBy(f => f.Kind)];
    }
}
