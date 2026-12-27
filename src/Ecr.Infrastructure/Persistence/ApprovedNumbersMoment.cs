using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The one place that says since when the numbers of an approved sheet hold what they read: since the start of their calculation, which the approval
/// has written down (<see cref="ApprovedNumbersRecord"/>, or <see cref="OutOfDateRecord"/> for one confirmed with old numbers, whose mark stays). An
/// approval from before that was written, and one of a copy of a sheet, says so for its own moment.
/// </summary>
/// <remarks>
/// The moment is the one the person was told, kept in the history of the approval, so a later run that replaces the last calculation of the sheet
/// does not take it away. ⚠ It is as good as what was known at the approval: one that was not known then is not known here.
/// </remarks>
internal static class ApprovedNumbersMoment
{
    private const int ApproveAction = (int)ApprovalAction.Approve;

    /// <summary>
    /// SQL expression: when the numbers were calculated that the approval was confirmed with; the creation of the document if that was not known,
    /// <c>NULL</c> - the approval was not confirmed with old numbers, or is from before that was recorded.
    /// </summary>
    /// <param name="approval">Alias of <c>wf.ApprovalState</c>, approved, or of a table with its <c>DocumentId</c>, <c>PeriodKey</c>, <c>SheetDefId</c>,
    /// <c>SheetCopyId</c> and <c>ApprovedAt</c>. It goes into the text of the statement: a constant of the code only.</param>
    public static string OfOldNumbers(string approval) => $"""
        (SELECT TOP (1) CASE WHEN k.facts IS NOT NULL
                             THEN ISNULL(TRY_CONVERT(datetime2(3), JSON_VALUE(k.facts, '$.{OutOfDateRecord.CalculatedAtKey}'), 127),
                                         (SELECT d.CreatedAt FROM doc.Document AS d WHERE d.Id = {approval}.DocumentId)) END
           FROM wf.ApprovalEvent e
           CROSS APPLY (SELECT CASE WHEN e.Reason LIKE N'{OutOfDateRecord.Word}=%' THEN SUBSTRING(e.Reason, LEN(N'{OutOfDateRecord.Word}=') + 1, 4000) END AS txt) q
           CROSS APPLY (SELECT CASE WHEN ISJSON(q.txt) = 1 THEN q.txt END AS facts) k
          WHERE e.DocumentId = {approval}.DocumentId AND e.PeriodKey = {approval}.PeriodKey AND e.SheetDefId = {approval}.SheetDefId
            AND (e.SheetCopyId = {approval}.SheetCopyId OR (e.SheetCopyId IS NULL AND {approval}.SheetCopyId IS NULL))
            AND e.Action = {ApproveAction} AND e.At = {approval}.ApprovedAt   -- one moment for both: only this event is read
          ORDER BY e.Id DESC)
        """;

    /// <summary>
    /// Whether the numbers of an approval are of the run with this start. The two may be a millisecond apart: what is kept as text is cut
    /// (<see cref="Application.Calculations.SheetMoments"/>), the database rounds. Nothing else of a document starts that near.
    /// </summary>
    /// <param name="moment">Since when the numbers of the approval hold what they read.</param>
    /// <param name="startedAt">Start of a run; <c>null</c> - not known.</param>
    public static bool IsStart(DateTime moment, DateTime? startedAt)
        => startedAt is { } start && Math.Abs(moment.Ticks - start.Ticks) <= TimeSpan.TicksPerMillisecond;

    /// <summary>The approvals of a document with that moment, to be joined into a LINQ query: the same text, so the readers cannot differ.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    public static IQueryable<ApprovalMoment> OfDocument(EcrDbContext db, long documentId) => Of(db, "a.DocumentId = {0}", documentId);

    /// <summary>The same for all documents of a project, in one query.</summary>
    /// <param name="db">Context.</param>
    /// <param name="projectId">Project.</param>
    public static IQueryable<ApprovalMoment> OfProject(EcrDbContext db, int projectId)
        => Of(db, "a.DocumentId IN (SELECT p.Id FROM doc.Document AS p WHERE p.ProjectId = {0})", projectId);

    private static IQueryable<ApprovalMoment> Of(EcrDbContext db, string which, object id)
        => db.Database.SqlQuery<ApprovalMoment>(FormattableStringFactory.Create(
            $$"""
            SELECT a.Id AS Id, COALESCE(o.Since, r.Since, a.ApprovedAt) AS Since, COALESCE(o.Since, r.CalculationsSince, a.ApprovedAt) AS CalculationsSince
              FROM wf.ApprovalState AS a
             CROSS APPLY (SELECT {{OfOldNumbers("a")}} AS Since) AS o
             OUTER APPLY (SELECT TOP (1) TRY_CONVERT(datetime2(3), JSON_VALUE(c.NewJson, '$.{{ApprovedNumbersRecord.SinceKey}}'), 126) AS Since,
                                 TRY_CONVERT(datetime2(3), JSON_VALUE(c.NewJson, '$.{{ApprovedNumbersRecord.CalculationsSinceKey}}'), 126) AS CalculationsSince
                            FROM aud.StructureChange AS c
                           WHERE o.Since IS NULL AND c.EntityType = N'{{RecalculationSkips.AuditEntityType}}'
                             AND c.Operation = N'{{ApprovedNumbersRecord.Operation}}'
                             AND c.CorrelationId = CONCAT(N'{{ApprovedNumbersRecord.CorrelationPrefix}}', a.Id)
                             -- The same moment written twice: one may be cut to the millisecond, the other rounded.
                             AND c.ChangedAt BETWEEN DATEADD(millisecond, -1, a.ApprovedAt) AND DATEADD(millisecond, 1, a.ApprovedAt)
                           ORDER BY c.ChangedAt DESC, c.Id DESC) AS r
             WHERE {{which}}
            """,
            id));

    /// <summary>An approval and since when its numbers hold what they read; <c>null</c> - its moment is not known.</summary>
    internal sealed class ApprovalMoment
    {
        public long Id { get; init; }

        public DateTime? Since { get; init; }

        /// <summary>
        /// Since when what a calculation writes is a change: the approval has judged every one that was committed before it, and one that commits later has a
        /// later moment (<see cref="ApprovalOrder"/>). If one was open at the approval, the approval has written an earlier moment down: the start of the
        /// calculation of its numbers. Of an approval with old numbers the same as <see cref="Since"/>: it was told that they are old, and that stays true.
        /// </summary>
        public DateTime? CalculationsSince { get; init; }
    }
}
