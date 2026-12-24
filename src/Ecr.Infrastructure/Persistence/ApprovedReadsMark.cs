using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-approved-month-mark: the methodologies of an approved sheet are not calculated again, so nobody knows whether their number would be another
/// one today. What is known: data of another month that they read was changed after the approval. That is written down once per approval, and the
/// month is shown as out of date with the approved numbers in place.
/// </summary>
/// <remarks>
/// A journal entry <c>SheetRecalc / ReadDataChangedAfterApproval</c> of sheet, copy and month. It counts while the sheet is approved and only if it is
/// later than the approval; a return ends it by itself, and so does a recalculation of the approved sheet by an administrator.
/// </remarks>
internal static class ApprovedReadsMark
{
    /// <summary>The marks of a document that count now: one seek by the prefix of the document in <c>IX_StructureChange_Recalc</c>.</summary>
    private const string LiveSql = """
        SELECT a.PeriodKey AS PeriodKey, c.CorrelationId AS CorrelationId, MIN(c.ChangedAt) AS Since
          FROM aud.StructureChange AS c
          JOIN wf.ApprovalState AS a
            ON a.DocumentId = @document AND a.SheetDefId = c.EntityId AND a.Status = 2 AND c.ChangedAt >= a.ApprovedAt
           AND c.CorrelationId = CONCAT(@head, CAST(a.SheetDefId AS nvarchar(12)),
                                        CASE WHEN a.SheetCopyId IS NULL THEN N'' ELSE CONCAT(@separator, CAST(a.SheetCopyId AS nvarchar(20))) END,
                                        N':', CAST(a.PeriodKey AS nvarchar(12)))
         WHERE c.EntityType = @entityType AND c.Operation = @operation AND c.CorrelationId LIKE @head + N'%'
           AND NOT EXISTS (SELECT 1 FROM aud.StructureChange AS again
                            WHERE again.EntityType = @entityType AND again.Operation = @again
                              AND again.CorrelationId = c.CorrelationId AND again.ChangedAt >= c.ChangedAt)
         GROUP BY a.PeriodKey, c.CorrelationId
        """;

    /// <summary>An approved sheet of a month with a methodology and without a mark.</summary>
    internal sealed record Target(
        int PeriodKey, int SheetDefId, long? SheetCopyId, int TemplateVersionId, string SheetCode, DateTime ApprovedAt);

    /// <summary>A mark that counts now.</summary>
    internal sealed record Live(int PeriodKey, string CorrelationId, DateTime Since);

    /// <summary>The marked months of a document, each with the first change since its approval.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<Live>> LiveAsync(EcrDbContext db, long documentId, CancellationToken ct)
        => await db.Database
            .SqlQueryRaw<Live>(
                LiveSql,
                new SqlParameter("@document", documentId),
                new SqlParameter("@head", FormattableString.Invariant($"{RecalculationSkips.AuditCorrelationPrefix}{documentId}:")),
                new SqlParameter("@separator", SheetCopyNaming.StateKeySeparator.ToString()),
                new SqlParameter("@entityType", RecalculationSkips.AuditEntityType),
                new SqlParameter("@operation", RecalculationSkips.AuditReadDataChanged),
                new SqlParameter("@again", RecalculationSkips.AuditRecalculatedApproved))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>The approved sheets of a document that a change can still mark; mostly none, for the price of one short query.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<List<Target>> UnmarkedAsync(EcrDbContext db, long documentId, CancellationToken ct)
    {
        var approved = await db.ApprovalStates
            .AsNoTracking()
            .ExceptWorkflowNone(db)
            .Where(a => a.DocumentId == documentId && a.Status == Domain.Enums.DocumentStatus.Approved
                        && db.TableInstances.Any(i => i.DocumentId == documentId && i.PeriodKeyValue == a.PeriodKey && i.SheetCopyId == a.SheetCopyId
                                                      && db.TableDefs.Any(t => t.Id == i.TableDefId && t.SheetDefId == a.SheetDefId)
                                                      && db.CalculationBindings.Any(b => b.IsActive && b.TableDefId == i.TableDefId)))
            .Join(db.SheetDefs, a => a.SheetDefId, s => s.Id, (a, s) => new Target(
                a.PeriodKey, a.SheetDefId, a.SheetCopyId, s.TemplateVersionId, s.Code, a.ApprovedAt ?? DateTime.MinValue))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (approved.Count == 0)
        {
            return approved;
        }

        var marked = (await LiveAsync(db, documentId, ct).ConfigureAwait(false)).Select(m => m.CorrelationId).ToHashSet(StringComparer.Ordinal);
        return [.. approved.Where(t => !marked.Contains(CorrelationOf(documentId, t)))];
    }

    /// <summary>A column of a month whose value was changed, and when last.</summary>
    internal sealed record Change(int PeriodKey, int ColumnDefId, DateTime LastAt);

    private const string ChangedCellsSql =
        "SELECT c.PeriodKey AS PeriodKey, c.ColumnDefId AS ColumnDefId, MAX(c.ChangedAt) AS LastAt FROM aud.CellChange AS c "
        + "WHERE c.DocumentId = @document AND c.PeriodKey >= @from AND c.PeriodKey < @to AND c.ChangedAt >= @since "
        + "AND c.Origin NOT IN (N'" + CellChangeOrigins.CalcError + "', N'" + CellChangeOrigins.CalcErrorResolved + "') "
        + "GROUP BY c.PeriodKey, c.ColumnDefId";

    /// <summary>
    /// What the journal of cell changes holds since the earliest approval, in the months before the approved ones: typed, imported and collected
    /// values, and the numbers that formulas really changed (a recalculation writes only a value that differs).
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="targets">Sheets out of <see cref="UnmarkedAsync"/>; not empty.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<List<Change>> ChangedCellsAsync(
        EcrDbContext db, long documentId, IReadOnlyCollection<Target> targets, CancellationToken ct)
        => await db.Database
            .SqlQueryRaw<Change>(
                ChangedCellsSql,
                new SqlParameter("@document", documentId),
                new SqlParameter("@from", targets.Min(t => t.PeriodKey) / 100 * 100),
                new SqlParameter("@to", targets.Max(t => t.PeriodKey)),
                new SqlParameter("@since", System.Data.SqlDbType.DateTime2) { Value = targets.Min(t => t.ApprovedAt) })
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>Marks the sheets.</summary>
    /// <param name="audit">Journal.</param>
    /// <param name="clock">Clock.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="targets">Sheets out of <see cref="UnmarkedAsync"/>.</param>
    /// <param name="userId">Who changed the data; 0 - the system.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task WriteAsync(
        IAuditWriter audit, IClock clock, long documentId, IEnumerable<Target> targets, int userId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var entries = targets
            .Select(t => new StructureChangeRecord(
                now, t.TemplateVersionId, RecalculationSkips.AuditEntityType, t.SheetDefId, Domain.Enums.ChangeClass.Safe,
                RecalculationSkips.AuditReadDataChanged, OldJson: null,
                JsonSerializer.Serialize(new
                {
                    documentId, sheetDefId = t.SheetDefId, sheetCopyId = t.SheetCopyId, sheetCode = t.SheetCode, periodKey = t.PeriodKey,
                    reason = "readDataChanged",
                }),
                ChangeReason: "read-data-changed", userId, CorrelationOf(documentId, t)))
            .ToList();
        if (entries.Count > 0)
        {
            await audit.WriteStructureChangesAsync(entries, ct).ConfigureAwait(false);
        }
    }

    private static string CorrelationOf(long documentId, Target t)
        => RecalculationSkips.AuditCorrelation(documentId, t.SheetDefId, t.PeriodKey, t.SheetCopyId);
}
