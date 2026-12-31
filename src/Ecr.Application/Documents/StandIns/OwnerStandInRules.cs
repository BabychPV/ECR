// src/Ecr.Application/Documents/StandIns/OwnerStandInRules.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Documents.StandIns;

/// <summary>F384: who sets, changes and ends the entries of people who work in place of an owner, and how the refusals are named.</summary>
internal static class OwnerStandInRules
{
    /// <summary>The reader decides for every owner of the project: the same people who may give a document to another owner.</summary>
    public static bool ManagesAll(AccessProfile profile, int projectId)
        => profile.IsOwnerScoped(projectId)
           && !profile.IsSimulation
           && (profile.AdministersAll
               || (PermissionCheck.IsGrantedIn(profile, AccessProfile.ViewAllPermission, projectId)
                   && profile.ProjectLevelForDocument(projectId, ownerUserId: null) >= GrantLevel.Manage));

    /// <summary>The reader may set or change a person for this owner.</summary>
    public static bool MaySet(AccessProfile profile, int projectId, int ownerUserId)
        => ManagesAll(profile, projectId) || DecidesForThemselves(profile, projectId, ownerUserId);

    /// <summary>The reader may let the person approve: the owner, or who may approve in the whole project.</summary>
    public static bool MayAllowApproval(AccessProfile profile, int projectId, int ownerUserId)
        => !profile.IsSimulation
           && (DecidesForThemselves(profile, projectId, ownerUserId) || profile.ApprovesAnyIn(projectId));

    /// <summary>The reader may end the entry: the owner, the person themselves, or who decides for every owner.</summary>
    public static bool MayEnd(AccessProfile profile, StandInParties parties)
        => !profile.IsSimulation
           && (profile.UserId == parties.OwnerUserId || profile.UserId == parties.StandInUserId || ManagesAll(profile, parties.ProjectId));

    /// <summary>The reader knows that the entry exists.</summary>
    public static bool Sees(AccessProfile profile, StandInParties parties)
        => profile.UserId == parties.OwnerUserId || profile.UserId == parties.StandInUserId || ManagesAll(profile, parties.ProjectId);

    private static bool DecidesForThemselves(AccessProfile profile, int projectId, int ownerUserId)
        => ownerUserId == profile.UserId
           && profile.IsOwnerScoped(projectId)
           && !profile.IsSimulation
           && profile.MayOwnDocumentsIn(projectId);

    /// <summary>The reader still owns documents in the project: only then the page shows who works or worked in their place there.</summary>
    public static bool SeesAsOwner(AccessProfile profile, int projectId)
        => profile.IsOwnerScoped(projectId) && (profile.AdministersAll || profile.MayOwnDocumentsIn(projectId));

    /// <summary>
    /// An entry opens something to the reader now or will: the project is not closed to them, nor to the owner as far as the reader's profile
    /// knows it (it knows the owners of the entries of today only).
    /// </summary>
    public static bool SeesAsStandIn(AccessProfile profile, OwnerStandInDto entry)
        => entry.State switch
        {
            OwnerStandInState.OnNow => profile.StandsInWithin(entry.ProjectId)
                && profile.StandIns.Any(s => s.Id == entry.Id && s.Owner.MayOwnDocumentsIn(entry.ProjectId)),
            OwnerStandInState.Planned => profile.IsOwnerScoped(entry.ProjectId)
                && !profile.DeniesProject(entry.ProjectId)
                && profile.StandIns.All(s => s.OwnerUserId != entry.OwnerUserId || s.Owner.MayOwnDocumentsIn(entry.ProjectId)),
            _ => false,
        };

    /// <summary>Today in the time zone of the project.</summary>
    public static DateOnly Today(StandInProject project, DateTime utcNow)
        => new RoleValidityCalendar(utcNow, [new RoleValidityProject(project.Id, project.TimeZoneId, project.Status)]).TodayIn(project.Id);

    /// <summary>Where an entry is in time.</summary>
    public static OwnerStandInState StateOf(OwnerStandInRow row, DateTime utcNow)
    {
        if (row.EndedAt is { } ended)
        {
            var day = Today(row.Project, ended);
            return day < row.FirstDay ? OwnerStandInState.Cancelled
                : day <= row.LastDay ? OwnerStandInState.EndedEarly
                : OwnerStandInState.Ended;
        }

        var today = Today(row.Project, utcNow);
        return today < row.FirstDay ? OwnerStandInState.Planned
            : today <= row.LastDay ? OwnerStandInState.OnNow
            : OwnerStandInState.Ended;
    }

    /// <summary>An entry as this reader gets it.</summary>
    public static OwnerStandInDto ToDto(OwnerStandInRow row, AccessProfile profile, DateTime utcNow)
    {
        var state = StateOf(row, utcNow);
        var open = state is OwnerStandInState.Planned or OwnerStandInState.OnNow;
        var parties = new StandInParties(row.Project.Id, row.OwnerUserId, row.StandInUserId);
        var knowsAll = row.AllDocuments || row.OwnerUserId == profile.UserId || ManagesAll(profile, row.Project.Id);
        return new OwnerStandInDto(
            row.Id, row.Project.Id, row.Project.Code, row.OwnerUserId, row.OwnerDisplayName, row.StandInUserId, row.StandInDisplayName,
            row.StandInIsActive, row.FirstDay, row.LastDay, row.AllDocuments,
            [.. row.Documents.Select(d => new OwnerStandInDocumentDto(d.Id, d.BusinessKey))], knowsAll ? row.OwnerDocumentCount : null,
            row.MayApprove, state,
            row.CreatedByDisplayName, row.EndedAt, row.EndedByDisplayName,
            CanChange: open && !IsArchived(row.Project) && row.StandInUserId != profile.UserId && MaySet(profile, row.Project.Id, row.OwnerUserId),
            CanEnd: open && MayEnd(profile, parties),
            VersionOf(row.RowVersion));
    }

    /// <summary>The version a change gives back.</summary>
    public static string VersionOf(byte[] rowVersion) => Convert.ToHexString(rowVersion);

    /// <summary>Nothing is written in it any more.</summary>
    public static bool IsArchived(StandInProject project) => project.Status == ProjectStatus.Archived || project.IsArchiving;

    /// <summary>There is no such entry for this reader.</summary>
    public static NotFoundException NotFound()
        => new(
            ErrorCodes.DocumentNotFound, "The stand-in entry was not found.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-0404.standIn" });

    /// <summary>The reader decides neither for this owner nor for all.</summary>
    public static AccessDeniedException Forbidden()
        => new(
            ErrorCodes.AccessDenied, "Only the owner or who manages the project may do it.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-ACCS-0403.standInForbidden" });

    /// <summary>The reader may not let the person approve.</summary>
    public static AccessDeniedException ApprovalForbidden()
        => new(
            ErrorCodes.AccessDenied, "Only the owner or who may approve in the project may allow the approval.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-ACCS-0403.standInApprovalForbidden" });

    /// <summary>The terms or the people do not fit.</summary>
    public static BusinessRuleException Refused(string key, string text, params (string Name, string Value)[] details)
    {
        var named = new Dictionary<string, object?> { ["messageKey"] = key };
        Add(named, details);
        return new BusinessRuleException(ErrorCodes.DocumentCompositionInvalid, text, named);
    }

    /// <summary>Another change came first, or another person works in these documents on these days.</summary>
    public static ConcurrencyConflictException Conflict(string key, string text, params (string Name, string Value)[] details)
    {
        var named = new Dictionary<string, object?> { ["messageKey"] = key };
        Add(named, details);
        return new ConcurrencyConflictException(ErrorCodes.DocumentSubmitted, text, named);
    }

    /// <summary>A day as it is written in letters and refusals.</summary>
    public static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>What the journal keeps of an entry.</summary>
    public static object Terms(OwnerStandIn entry)
        => new
        {
            firstDay = Day(entry.FirstDay),
            lastDay = Day(entry.LastDay),
            allDocuments = entry.AllDocuments,
            documentIds = entry.Documents.Select(d => d.DocumentId).Order().ToArray(),
            mayApprove = entry.MayApprove,
        };

    private static void Add(Dictionary<string, object?> named, (string Name, string Value)[] details)
    {
        foreach (var (name, value) in details)
        {
            named[name] = value;
        }
    }
}
