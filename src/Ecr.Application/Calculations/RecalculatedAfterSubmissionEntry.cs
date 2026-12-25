// src/Ecr.Application/Calculations/RecalculatedAfterSubmissionEntry.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;

namespace Ecr.Application.Calculations;

/// <summary>
/// The entry of the journal behind the mark "recalculated after submission" of a sheet and month, whoever changed the number: a job, or the
/// submission of another month of the year.
/// </summary>
public static class RecalculatedAfterSubmissionEntry
{
    /// <summary>One entry.</summary>
    /// <param name="now">Time.</param>
    /// <param name="templateVersionId">Version the sheet belongs to.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="sheetCode">Its code.</param>
    /// <param name="sheetCopyId">Copy of the sheet; <c>null</c> - the original.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">The submitted month.</param>
    /// <param name="changedByUserId">Who asked for it; 0 - the system.</param>
    /// <param name="source">What changed the number.</param>
    public static StructureChangeRecord Of(
        DateTime now, int templateVersionId, int sheetDefId, string sheetCode, long? sheetCopyId, long documentId, int periodKey,
        int changedByUserId, string source)
        => new(
            now,
            TemplateVersionId: templateVersionId,
            EntityType: RecalculationSkips.AuditEntityType,
            EntityId: sheetDefId,
            ChangeClass: ChangeClass.Safe,
            Operation: RecalculationSkips.AuditRecalculatedAfterSubmission,
            OldJson: null,
            NewJson: JsonSerializer.Serialize(new
            {
                documentId,
                sheetDefId,
                sheetCopyId,
                sheetCode,
                periodKey,
                state = nameof(DocumentStatus.Submitted),
                reason = "recalculatedAfterSubmission",
                source,
            }),
            ChangeReason: "recalc-after-submission",
            ChangedByUserId: changedByUserId,
            CorrelationId: RecalculationSkips.AuditCorrelation(documentId, sheetDefId, periodKey, sheetCopyId));
}
