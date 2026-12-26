using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;

namespace Ecr.Application.Workflow;

/// <summary>
/// Since when the numbers of an approved sheet hold what was entered: the start of their calculation, written down with the approval. The runs cannot be
/// asked later, the next one replaces them.
/// </summary>
/// <remarks>
/// The approval is named by its own id and moment, so a move of the document to another template version does not lose it, and a second approval of the
/// sheet does not take the moment of the first. One confirmed with old numbers has <see cref="OutOfDateRecord"/> instead.
/// The approval of a copy of a sheet has none: no methodology calculates a copy, so its approval counts from its own moment.
/// </remarks>
public static class ApprovedNumbersRecord
{
    /// <summary><c>aud.StructureChange.Operation</c>; the entity type is <see cref="RecalculationSkips.AuditEntityType"/>.</summary>
    public const string Operation = "ApprovedNumbers";

    /// <summary>The beginning of <c>CorrelationId</c>; the id of the approval follows it.</summary>
    public const string CorrelationPrefix = "sheet-approval:";

    /// <summary>Name of the moment in <c>NewJson</c>.</summary>
    public const string SinceKey = "since";

    /// <summary>As exact as the start of a run in the database.</summary>
    private const string Format = "yyyy-MM-ddTHH:mm:ss.fff";

    /// <summary>The record of an approval that was just given.</summary>
    /// <param name="approval">The approval, with its last step passed.</param>
    /// <param name="templateVersionId">Template version of the month.</param>
    /// <param name="since">Start of the calculation of its numbers, UTC.</param>
    /// <param name="approvedAt">Moment of the approval, UTC.</param>
    /// <param name="userId">Who approved.</param>
    public static StructureChangeRecord Of(ApprovalState approval, int templateVersionId, DateTime since, DateTime approvedAt, int userId)
    {
        ArgumentNullException.ThrowIfNull(approval);
        return new(
            approvedAt,
            templateVersionId,
            RecalculationSkips.AuditEntityType,
            approval.SheetDefId,
            ChangeClass.Safe,
            Operation,
            OldJson: null,
            NewJson: JsonSerializer.Serialize(new Dictionary<string, string> { [SinceKey] = since.ToString(Format, CultureInfo.InvariantCulture) }),
            ChangeReason: null,
            ChangedByUserId: userId,
            CorrelationId: string.Create(CultureInfo.InvariantCulture, $"{CorrelationPrefix}{approval.Id}"));
    }
}
