// src/Ecr.Application/Security/StandInRight.cs
using Ecr.Domain.Enums;

namespace Ecr.Application.Security;

/// <summary>
/// One entry in force today by which a person works in the documents of one owner in place of them, in a project where owners see only
/// their own documents: fills in, submits, returns for editing; with <paramref name="MayApprove"/> approves as well.
/// </summary>
/// <param name="Id">The entry.</param>
/// <param name="Version">Version of the entry: a changed one makes another profile.</param>
/// <param name="ProjectId">Project of the documents.</param>
/// <param name="OwnerUserId">Whose documents.</param>
/// <param name="DocumentIds">The chosen documents; <c>null</c> - all that the owner has.</param>
/// <param name="MayApprove">The entry says that the person may approve too.</param>
/// <param name="LastDay">Last day, included; days run in the time zone of the project.</param>
/// <param name="Owner">
/// The owner's own profile as it is now, without entries of this kind: it is the limit, the person never gets more than the owner has.
/// </param>
public sealed record StandInRight(
    int Id, string Version, int ProjectId, int OwnerUserId, IReadOnlySet<long>? DocumentIds, bool MayApprove, DateOnly LastDay,
    AccessProfile Owner)
{
    /// <summary>Whether the entry is about this document.</summary>
    /// <param name="projectId">Project of the document.</param>
    /// <param name="ownerUserId">Its owner; <c>null</c> - not known, then no.</param>
    /// <param name="documentId">The document; <c>null</c> - not known, then no.</param>
    public bool Covers(int projectId, int? ownerUserId, long? documentId)
        => projectId == ProjectId
           && ownerUserId is { } owner && owner == OwnerUserId
           && documentId is { } document && (DocumentIds is null || DocumentIds.Contains(document));

    /// <summary>
    /// The level in the place of the decision: what the owner has there now, at most <see cref="GrantLevel.Submit"/>. Where the owner
    /// may submit with a lower level by a permission of their own, the person may as well.
    /// </summary>
    /// <param name="context">Conditions of the decision in a document that the entry covers.</param>
    public GrantLevel LevelAt(CellAccessContext context)
    {
        var level = EditRules.Effective(
            Owner, context with { ParticipationLevel = GrantLevel.None, ParticipatesInDocument = false, OwnRightsOnly = false });
        return EditRules.MeetsSubmit(Owner, context.ProjectId, level) ? GrantLevel.Submit : level;
    }
}

/// <summary>Where a write meets a handover to somebody else. Nothing has a default: a caller that forgets the place does not compile.</summary>
/// <param name="Document">Project, document and owner.</param>
/// <param name="SheetDefId">Sheet.</param>
/// <param name="TableDefId">Table.</param>
/// <param name="ColumnDefId">Column; 0 - the row as a whole.</param>
public readonly record struct ExclusivePlace((int ProjectId, long? DocumentId, int? OwnerUserId) Document, int SheetDefId, int TableDefId, int ColumnDefId);
