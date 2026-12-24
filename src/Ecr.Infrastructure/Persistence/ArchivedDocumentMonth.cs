// src/Ecr.Infrastructure/Persistence/ArchivedDocumentMonth.cs
using Ecr.Domain.Entities.Integration;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Whose is a month of a document while both the live tables and the archive hold something of it: one answer for every reader.</summary>
/// <remarks>
/// Neither side alone tells. A return (<c>arc.usp_RestoreYear</c>) commits the tables, the rows and the cells one after another, so while it is
/// going on, or was cut off, the live part is incomplete; a move (<c>arc.usp_ArchiveYear</c>) that failed leaves a copy in the archive, which gets
/// older while people go on working. The run log decides, as for the page of a table (<see cref="ArchiveAwareCellReader.IsArchivedAsync"/>): the
/// month is the archive's when the last completed run of its project moved it there. A month without a live table needs no log.
/// </remarks>
internal static class ArchivedDocumentMonth
{
    /// <summary>
    /// The question itself, for <c>EXISTS</c> in a statement that has something else to read as well: <c>{0}</c> is the document, <c>{1}</c> the month.
    /// </summary>
    public const string Question = $$"""
        SELECT 1 AS [Value]
          FROM arc.TableInstance AS a
         WHERE a.PeriodKey = {1} AND a.DocumentId = {0}
           AND (NOT EXISTS (SELECT 1 FROM doc.TableInstance AS l WHERE l.PeriodKey = {1} AND l.DocumentId = {0})
                OR (SELECT TOP (1) r.Direction
                      FROM itg.ArchiveRun AS r
                      JOIN doc.Document AS d ON d.ProjectId = r.ProjectId
                     WHERE d.Id = {0} AND r.Status = N'Completed' AND r.FromPeriodKey <= {1} AND r.ToPeriodKey >= {1}
                     ORDER BY r.StartedAt DESC, r.Id DESC) = N'{{ArchiveRun.ToArchive}}')
        """;

    /// <summary>Whether the month of the document is to be read from the archive. One statement.</summary>
    /// <param name="db">Database context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<bool> HoldsAsync(EcrDbContext db, long documentId, int periodKey, CancellationToken ct)
        => (await db.Database
            .SqlQueryRaw<int>("SELECT 1 AS [Value] WHERE EXISTS (" + Question + ")", documentId, periodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false)).Count > 0;
}
