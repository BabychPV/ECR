// src/Ecr.Infrastructure/Persistence/TableFillStore.Archive.cs
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>The same counts for a month that lies in the archive: one statement for each of the live ones.</summary>
/// <remarks>
/// A month is the archive's when the document has no live table in it, as for the page of a table
/// (<see cref="RowStore.GetTableInstancesAsync"/>). The cells are compressed by column and a scan of the
/// month reads three columns of them. The index by row (IX_arc_CellValue_Row) does not have <c>IsCalculated</c>, so a seek per row looks every
/// cell up in the compressed table: measured on 6 million cells of a month, 250 ms of CPU and 125,000 pages instead of 31 ms and 1,200.
/// ⛔ The server sometimes takes the seek by itself (4,391 pages for one document of 1,000 entered cells instead of 53), so the scan is
/// named: <c>INDEX(1)</c> is the compressed table. The hash join fixes the order of the joins as it is written.
/// </remarks>
public sealed partial class TableFillStore
{
    /// <summary>Rows by table; nothing when the month is live and just empty.</summary>
    private Task<List<TableRowCountRow>> ArchivedRowCountsAsync(long documentId, int key, CancellationToken ct)
        => db.Database
            .SqlQuery<TableRowCountRow>($"""
                IF EXISTS (SELECT 1 FROM doc.TableInstance l WHERE l.PeriodKey = {key} AND l.DocumentId = {documentId} AND l.SheetCopyId IS NULL)
                SELECT TOP (0) 0 AS TableDefId, 0 AS [RowCount], CAST(0 AS bigint) AS TableInstanceId;
                ELSE
                SELECT t.TableDefId, COUNT(*) AS [RowCount], MAX(t.Id) AS TableInstanceId
                FROM arc.TableInstance t
                JOIN arc.TableRow r ON r.PeriodKey = {key} AND r.TableInstanceId = t.Id AND r.IsDeleted = 0
                WHERE t.SheetCopyId IS NULL AND t.DocumentId = {documentId} AND t.PeriodKey = {key}
                GROUP BY t.TableDefId
                OPTION (RECOMPILE);
                """)
            .ToListAsync(ct);

    /// <summary>Entered cells by table and column, without the rows that are later than the approval.</summary>
    private Task<List<ColumnFillRow>> ArchivedFillAsync(long documentId, int key, string lateJson, CancellationToken ct)
        => db.Database
            .SqlQuery<ColumnFillRow>($"""
                SELECT t.TableDefId, c.ColumnDefId, COUNT(*) AS FilledCells
                FROM arc.TableInstance t
                JOIN arc.TableRow r ON r.PeriodKey = {key} AND r.TableInstanceId = t.Id AND r.IsDeleted = 0
                INNER HASH JOIN arc.CellValue c WITH (INDEX(1)) ON c.PeriodKey = {key} AND c.TableRowId = r.Id AND c.IsCalculated = 0
                WHERE t.SheetCopyId IS NULL AND t.DocumentId = {documentId} AND t.PeriodKey = {key}
                  AND NOT EXISTS (SELECT 1 FROM OPENJSON({lateJson}) x WHERE CAST(x.[value] AS bigint) = r.Id)
                GROUP BY t.TableDefId, c.ColumnDefId
                OPTION (RECOMPILE)
                """)
            .ToListAsync(ct);

    /// <summary>Q-17: entered cells in the archived months that own a column, of the rows of the viewed month.</summary>
    internal Task<List<ForeignFillRow>> ArchivedForeignFillAsync(
        long documentId,
        int key,
        IReadOnlyCollection<(int TableDefId, int PeriodKey)> owners,
        IReadOnlyCollection<long> lateRowIds,
        CancellationToken ct)
    {
        var ownersJson = JsonSerializer.Serialize(owners.Select(o => new { t = o.TableDefId, p = o.PeriodKey }));
        var lateJson = JsonSerializer.Serialize(lateRowIds);
        return db.Database
            .SqlQuery<ForeignFillRow>($"""
                SELECT o.TableDefId, c.ColumnDefId, c.PeriodKey AS OwnerPeriodKey, COUNT(*) AS FilledCells
                FROM OPENJSON({ownersJson}) WITH (TableDefId int '$.t', PeriodKey int '$.p') m
                JOIN arc.TableInstance i ON i.PeriodKey = {key} AND i.DocumentId = {documentId} AND i.TableDefId = m.TableDefId AND i.SheetCopyId IS NULL
                JOIN arc.TableRow v ON v.PeriodKey = {key} AND v.TableInstanceId = i.Id AND v.IsDeleted = 0
                JOIN arc.TableInstance o ON o.PeriodKey = m.PeriodKey AND o.DocumentId = {documentId} AND o.TableDefId = m.TableDefId AND o.SheetCopyId IS NULL
                JOIN arc.TableRow r ON r.PeriodKey = o.PeriodKey AND r.TableInstanceId = o.Id AND r.IsDeleted = 0 AND r.RowKey = v.RowKey
                INNER HASH JOIN arc.CellValue c WITH (INDEX(1)) ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.IsCalculated = 0
                WHERE NOT EXISTS (SELECT 1 FROM OPENJSON({lateJson}) x WHERE CAST(x.[value] AS bigint) = v.Id)
                GROUP BY o.TableDefId, c.ColumnDefId, c.PeriodKey
                OPTION (RECOMPILE)
                """)
            .ToListAsync(ct);
    }
}
