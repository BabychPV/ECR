// src/Ecr.Infrastructure/Persistence/TableFillStore.Archive.cs
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>The same counts for a month that lies in the archive.</summary>
/// <remarks>
/// Whether a month is the archive's: <see cref="ArchivedDocumentMonth"/>. The cells are compressed by column and a scan of the
/// month reads three columns of them. The index by row (IX_arc_CellValue_Row) does not have <c>IsCalculated</c>, so a seek per row looks every
/// cell up in the compressed table: measured on 6 million cells of a month, 250 ms of CPU and 125,000 pages instead of 31 ms and 1,200.
/// ⛔ The server sometimes takes the seek by itself (4,391 pages for one document of 1,000 entered cells instead of 53), so the scan is
/// named: <c>INDEX(1)</c> is the compressed table. The hash join fixes the order of the joins as it is written.
/// </remarks>
public sealed partial class TableFillStore
{
    /// <summary>
    /// Whether an approval of the document in the year has late columns: the last column of both branches. Approvals stay where they are when the
    /// year goes to the archive, so there it is the same question and the same answer.
    /// </summary>
    private const string HasLateColumns = """
        CAST(CASE WHEN EXISTS (SELECT 1 FROM wf.ApprovalState AS a JOIN wf.ApprovedLateColumn AS m ON m.ApprovalStateId = a.Id
                                WHERE a.DocumentId = {0} AND a.PeriodKey >= {1} / 100 * 100 AND a.PeriodKey < {1} / 100 * 100 + 100)
                  THEN 1 ELSE 0 END AS bit) AS HasLateColumns
        """;

    /// <summary>Rows by table: the branch for a month of the archive in the statement of the live counts. <c>{0}</c> document, <c>{1}</c> month.</summary>
    private const string ArchivedRowCounts = """
        SELECT t.TableDefId, COUNT(*) AS [RowCount], MAX(t.Id) AS TableInstanceId, CAST(1 AS bit) AS IsArchived,
        """ + "\n" + HasLateColumns + """

        FROM arc.TableInstance t
        JOIN arc.TableRow r ON r.PeriodKey = {1} AND r.TableInstanceId = t.Id AND r.IsDeleted = 0
        WHERE t.SheetCopyId IS NULL AND t.DocumentId = {0} AND t.PeriodKey = {1}
        GROUP BY t.TableDefId
        OPTION (RECOMPILE);
        """;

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
