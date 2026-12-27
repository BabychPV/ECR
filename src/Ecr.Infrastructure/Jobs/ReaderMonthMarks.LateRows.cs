// src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.LateRows.cs
using System.Text.Json;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <content>A21: a value typed into a row added after the approval of a month is no part of that month (<see cref="Application.Security.LateRowRule"/>).</content>
public sealed partial class ReaderMonthMarks
{
    /// <summary>The writer does not say which row it wrote.</summary>
    private const long UnknownRow = 0;

    /// <summary>
    /// Those of the months that have none of the rows: the sheet of each row is approved there, and the approval is older than the row and than its mirror in
    /// the month. An approval with an unknown mark, a row of the template and a row that is not found leave the month out of the answer.
    /// </summary>
    /// <remarks>Price: one command, and only when a mark is about to be written; the rows and the months are sought by their keys.</remarks>
    private async Task<HashSet<int>> MonthsWithoutAsync(
        long documentId, List<int> months, IReadOnlyCollection<(int PeriodKey, long RowId)> rows, CancellationToken ct)
        => (await db.Database
            .SqlQuery<int>(
                $"""
                SELECT m.PeriodKey AS Value
                  FROM OPENJSON({JsonSerializer.Serialize(months)}) WITH (PeriodKey int '$') AS m
                 WHERE NOT EXISTS (
                       SELECT 1
                         FROM OPENJSON({JsonSerializer.Serialize(rows.Select(r => new { P = r.PeriodKey, R = r.RowId }))}) WITH (P int, R bigint) AS w
                         LEFT JOIN doc.TableRow AS r ON r.PeriodKey = w.P AND r.Id = w.R
                         LEFT JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                         LEFT JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
                        WHERE NOT EXISTS (
                              SELECT 1
                                FROM wf.ApprovalState AS a
                                JOIN cfg.SheetDef AS s ON s.Id = a.SheetDefId
                                JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId AND v.WorkflowMode <> {(byte)WorkflowMode.None}
                               WHERE a.DocumentId = {documentId} AND a.PeriodKey = m.PeriodKey AND a.SheetDefId = t.SheetDefId
                                 AND a.Status = {(byte)DocumentStatus.Approved}
                                 AND (a.SheetCopyId = i.SheetCopyId OR (a.SheetCopyId IS NULL AND i.SheetCopyId IS NULL))
                                 AND r.RowDefId IS NULL AND r.Id > a.ApprovedRowMark
                                 AND NOT EXISTS (
                                     SELECT 1
                                       FROM doc.TableInstance AS o
                                       JOIN doc.TableRow AS h ON h.PeriodKey = o.PeriodKey AND h.TableInstanceId = o.Id
                                      WHERE o.PeriodKey = m.PeriodKey AND o.DocumentId = {documentId} AND o.TableDefId = i.TableDefId
                                        AND (o.SheetCopyId = i.SheetCopyId OR (o.SheetCopyId IS NULL AND i.SheetCopyId IS NULL))
                                        AND h.RowKey = r.RowKey AND h.IsDeleted = 0 AND h.Id <= a.ApprovedRowMark)))
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false))
            .ToHashSet();
}
