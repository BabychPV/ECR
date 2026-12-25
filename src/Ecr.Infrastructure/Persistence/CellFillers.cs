// src/Ecr.Infrastructure/Persistence/CellFillers.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="ICellFillers"/>: one command over the settings, no data of documents is read.</summary>
public sealed class CellFillers(EcrDbContext db) : ICellFillers
{
    private sealed record Found(int ColumnDefId, string Column, string? RowKey, int Kind);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellFiller>> FindAsync(IReadOnlyCollection<int> columnDefIds, string? rowKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columnDefIds);
        var ids = JsonSerializer.Serialize(columnDefIds);

        // A formula of a row without a column writes the numbers of its row (FormulaOutputs.TotalsOfRows).
        // A mapping counts in any state: a paused one can be started again. A binding that was removed does not come back.
        var found = await db.Database
            .SqlQuery<Found>(
                $"""
                SELECT c.Id AS ColumnDefId, c.Code AS [Column], w.RowKey, w.Kind
                  FROM (SELECT DISTINCT CAST([value] AS int) AS Id FROM OPENJSON({ids})) AS asked
                  JOIN cfg.ColumnDef AS c ON c.Id = asked.Id
                 CROSS APPLY (
                       SELECT CAST(NULL AS nvarchar(100)) AS RowKey, {(int)CellFillerKind.Formula} AS Kind
                        WHERE c.DataType IN ({(byte)CellDataType.Formula}, {(byte)CellDataType.Calculated})
                           OR ({rowKey} IS NOT NULL
                               AND EXISTS (SELECT 1
                                             FROM cfg.FormulaDef AS f
                                             LEFT JOIN cfg.RowDef AS r ON r.Id = f.RowDefId
                                            WHERE f.TableDefId = c.TableDefId AND f.IsDeleted = 0
                                              AND (f.RowDefId IS NULL OR (r.RowKey = {rowKey} AND r.IsDeleted = 0))
                                              AND (f.ColumnDefId = c.Id
                                                   OR (f.ColumnDefId IS NULL
                                                       AND c.DataType IN ({(byte)CellDataType.Int}, {(byte)CellDataType.Decimal})))))
                       UNION ALL
                       SELECT MIN(b.RowKey), {(int)CellFillerKind.Binding}
                         FROM ext.CellSourceBinding AS b
                        WHERE b.ColumnDefId = c.Id AND b.IsActive = 1 AND ({rowKey} IS NULL OR b.RowKey = {rowKey})
                       HAVING COUNT(*) > 0
                       UNION ALL
                       SELECT MIN(m.TargetRowKey), {(int)CellFillerKind.Mapping}
                         FROM ext.EntityFieldMap AS m
                        WHERE m.TargetColumnDefId = c.Id AND m.TargetRowKey IS NOT NULL AND ({rowKey} IS NULL OR m.TargetRowKey = {rowKey})
                       HAVING COUNT(*) > 0
                       UNION ALL
                       SELECT CAST(NULL AS nvarchar(100)), {(int)CellFillerKind.RowWindow}
                        WHERE EXISTS (SELECT 1 FROM ext.RowWindowMap AS n WHERE n.TableDefId = c.TableDefId AND n.TargetColumnDefId = c.Id)
                       UNION ALL
                       SELECT CAST(NULL AS nvarchar(100)), {(int)CellFillerKind.Events}
                        WHERE {rowKey} IS NULL
                          AND EXISTS (SELECT 1
                                        FROM ext.SourceEventMap AS e
                                        JOIN ext.SourceEventFieldMap AS t ON t.SourceEventMapId = e.Id
                                       WHERE e.TableDefId = c.TableDefId AND t.TargetColumnDefId = c.Id)) AS w
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. found.OrderBy(f => f.Kind).Select(f => new CellFiller(f.ColumnDefId, f.Column, f.RowKey, (CellFillerKind)f.Kind))];
    }
}
