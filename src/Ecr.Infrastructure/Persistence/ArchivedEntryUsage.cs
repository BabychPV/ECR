// src/Ecr.Infrastructure/Persistence/ArchivedEntryUsage.cs
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Where the archived years use an entry of a list: cells, parts of a month and the history of a row. The ONE place that asks <c>arc.*</c>
/// this question: the check before a deletion and every "where used" add it to what they find in the live tables.
/// </summary>
/// <remarks>
/// The rules are those of the live tables (<see cref="PermitHistoryUsage"/>): a deleted row uses nothing, and a permit of the history of a row
/// is used where the row stands in a month in which the permit is in force. The archive has no index by entry: a question scans the compressed
/// column of the entries, so a caller asks once for all its entries.
/// </remarks>
internal static class ArchivedEntryUsage
{
    /// <summary>An entry and a document that uses it.</summary>
    internal sealed record EntryDocument(long EntryId, long DocumentId);

    /// <summary>A place: a cell (<c>Kind</c> 0), a part of a month (1) or a permit of the history of a row in one month (2).</summary>
    internal sealed record Place(
        byte Kind, long Id, long DocumentId, int PeriodKey, int TableDefId, string RowKey, int Ordinal, int ColumnDefId, DateOnly? ValidFrom);

    /// <summary>Values in the archive that name one of the entries, deleted rows included: they hold the entry as a live cell does.</summary>
    public static Task<int> CountAsync(EcrDbContext db, IReadOnlyCollection<long> entryIds, CancellationToken ct)
        => db.Database
            .SqlQuery<int>($"""
                SELECT CAST(ISNULL(SUM(n), 0) AS int) AS Value
                  FROM (SELECT COUNT_BIG(*) AS n FROM arc.CellValue AS c
                         WHERE c.ValueRegistryEntryId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({JsonSerializer.Serialize(entryIds)}) AS j)
                         UNION ALL
                        SELECT COUNT_BIG(*) FROM arc.CellPermitPart AS p
                         WHERE p.RegistryEntryId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({JsonSerializer.Serialize(entryIds)}) AS j)) AS used
                """)
            .SingleAsync(ct);

    /// <summary>The documents whose archived months use the entries, each pair once.</summary>
    public static Task<List<EntryDocument>> DocumentsAsync(EcrDbContext db, IReadOnlyCollection<long> entryIds, CancellationToken ct)
        => entryIds.Count == 0
            ? Task.FromResult(new List<EntryDocument>())
            : db.Database
                .SqlQuery<EntryDocument>($"""
                    WITH e AS (SELECT DISTINCT CAST(j.[value] AS int) AS Id FROM OPENJSON({JsonSerializer.Serialize(entryIds)}) AS j)
                    SELECT CAST(e.Id AS bigint) AS EntryId, i.DocumentId AS DocumentId
                      FROM e
                      JOIN arc.CellValue AS c ON c.ValueRegistryEntryId = e.Id
                      JOIN arc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId AND r.IsDeleted = 0
                      JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                     UNION
                    SELECT CAST(e.Id AS bigint), p.DocumentId
                      FROM e
                      JOIN arc.CellPermitPart AS p ON p.RegistryEntryId = e.Id
                      JOIN arc.TableInstance AS i ON i.PeriodKey = p.PeriodKey AND i.DocumentId = p.DocumentId AND i.TableDefId = p.TableDefId
                                                 AND ISNULL(i.SheetCopyId, 0) = ISNULL(p.SheetCopyId, 0)
                      JOIN arc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = p.RowKey AND r.IsDeleted = 0
                     UNION
                    SELECT CAST(e.Id AS bigint), s.DocumentId
                      FROM e
                      JOIN doc.PermitSegment AS s ON s.RegistryEntryId = e.Id AND s.HeaderFieldDefId IS NULL
                      JOIN doc.Document AS d ON d.Id = s.DocumentId
                      JOIN doc.Period AS pe ON pe.ProjectId = d.ProjectId AND s.ValidFrom <= pe.PeriodEnd
                      JOIN arc.TableInstance AS i ON i.PeriodKey = pe.PeriodKey AND i.DocumentId = s.DocumentId AND i.TableDefId = s.TableDefId
                                                 AND ISNULL(i.SheetCopyId, 0) = ISNULL(s.SheetCopyId, 0)
                      JOIN arc.TableRow AS r ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = s.RowKey AND r.IsDeleted = 0
                     WHERE NOT EXISTS (SELECT 1 FROM doc.PermitSegment AS n
                                        WHERE n.DocumentId = s.DocumentId AND n.HeaderFieldDefId IS NULL AND n.TableDefId = s.TableDefId
                                          AND ISNULL(n.SheetCopyId, 0) = ISNULL(s.SheetCopyId, 0) AND n.RowKey = s.RowKey
                                          AND n.ColumnDefId = s.ColumnDefId AND n.ValidFrom > s.ValidFrom AND n.ValidFrom <= pe.PeriodStart)
                    """)
                .ToListAsync(ct);

    /// <summary>Whether a cell of the archive holds a value of the column.</summary>
    public static async Task<bool> HasCellsAsync(EcrDbContext db, int tableDefId, int columnDefId, CancellationToken ct)
        => await db.Database
            .SqlQuery<int>($"""
                SELECT CASE WHEN EXISTS (SELECT 1 FROM arc.CellValue AS c WHERE c.TableDefId = {tableDefId} AND c.ColumnDefId = {columnDefId})
                            THEN 1 ELSE 0 END AS Value
                """)
            .SingleAsync(ct)
            .ConfigureAwait(false) == 1;
}
