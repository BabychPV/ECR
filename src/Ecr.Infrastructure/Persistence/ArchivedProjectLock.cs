using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>F328: the one question "is the year of this document archived" whose answer holds until the end of the transaction.</summary>
/// <remarks>
/// <c>REPEATABLEREAD</c> takes and keeps a shared lock on the row of the project, also under row versioning. The archiving updates this row:
/// if it was first, the question waits for it and sees it; if it comes later, it waits for the write that asked. Shared locks and the
/// <c>UPDLOCK</c> of a move, a creation or a purge don't wait for each other. The order: the locks of the document and those of the periods
/// first, this one after them, as the archiving takes the periods before it writes the project.
/// </remarks>
internal static class ArchivedProjectLock
{
    /// <summary>The project of the document is archived or is being moved to the archive; no document - <c>false</c>.</summary>
    /// <param name="db">Context with an open transaction; without one the lock ends with the question.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<bool> IsArchivedAsync(EcrDbContext db, long documentId, CancellationToken ct)
    {
        var answer = await db.Database
            .SqlQuery<int>($"""
                SELECT CASE WHEN p.Status = {(int)ProjectStatus.Archived} OR p.IsArchiving = 1 THEN 1 ELSE 0 END AS Value
                  FROM doc.Project AS p WITH (REPEATABLEREAD, ROWLOCK, FORCESEEK)
                 WHERE p.Id = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = {documentId})
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return answer.Contains(1);
    }
}
