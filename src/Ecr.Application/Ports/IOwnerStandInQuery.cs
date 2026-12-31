using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>F384: what the pages and the letters show about people who work in place of owners.</summary>
public interface IOwnerStandInQuery
{
    /// <summary>The facts of the project that decide about its entries; <c>null</c> - there is no such project.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<StandInProject?> FindProjectAsync(int projectId, CancellationToken ct);

    /// <summary>The project, the owner and the person of an entry; <c>null</c> - there is no such entry.</summary>
    /// <param name="id">Entry.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<StandInParties?> FindPartiesAsync(int id, CancellationToken ct);

    /// <summary>Entries, those that are not over first, then the latest; at most <paramref name="take"/>.</summary>
    /// <param name="filter">Which ones.</param>
    /// <param name="take">The most rows.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<OwnerStandInRow>> ListAsync(OwnerStandInFilter filter, int take, CancellationToken ct);

    /// <summary>People who own documents in the project, by name.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ownerUserId">Only this one; <c>null</c> - all.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<StandInOwnerRow>> ListOwnersAsync(int projectId, int? ownerUserId, CancellationToken ct);

    /// <summary>Projects where owners see only their own documents and this person owns some, by code.</summary>
    /// <param name="userId">Person.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<StandInOwnProject>> ListOwnProjectsAsync(int userId, CancellationToken ct);

    /// <summary>How many of the documents are in the project and belong to the owner.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ownerUserId">Owner.</param>
    /// <param name="documentIds">Documents, without repeats.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int> CountOwnedAsync(int projectId, int ownerUserId, IReadOnlyCollection<long> documentIds, CancellationToken ct);

    /// <summary>When these people worked in these documents in place of their present owners, ended entries too; one statement.</summary>
    /// <param name="userIds">People, without repeats.</param>
    /// <param name="documentIds">Documents, without repeats.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<StandInTime>> ListTimesAsync(
        IReadOnlyCollection<int> userIds, IReadOnlyCollection<long> documentIds, CancellationToken ct);
}

/// <summary>A time in which a person works in a document in place of its owner.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="StandInUserId">The person.</param>
/// <param name="OwnerDisplayName">Name of the owner.</param>
/// <param name="FirstDay">First day in the time zone of the project.</param>
/// <param name="LastDay">Last day, included.</param>
/// <param name="CreatedAt">When the entry was made, UTC.</param>
/// <param name="EndedAt">When it was ended before the last day, UTC; <c>null</c> - it was not.</param>
/// <param name="TimeZoneId">Time zone of the project.</param>
public sealed record StandInTime(
    long DocumentId, int StandInUserId, string OwnerDisplayName, DateOnly FirstDay, DateOnly LastDay, DateTime CreatedAt, DateTime? EndedAt, string TimeZoneId)
{
    /// <summary>Whether the moment is in it.</summary>
    /// <param name="utc">Moment, UTC.</param>
    public bool Holds(DateTime utc)
        => utc >= CreatedAt && (EndedAt is not { } ended || utc < ended)
           && Security.RoleValidityCalendar.DateIn(TimeZoneId, utc) is var day && day >= FirstDay && day <= LastDay;
}

/// <summary>A project as entries need it.</summary>
/// <param name="Id">Project.</param>
/// <param name="Code">Code.</param>
/// <param name="Mode">Who sees the documents.</param>
/// <param name="Status">State of the project.</param>
/// <param name="IsArchiving">It is being archived.</param>
/// <param name="TimeZoneId">The time zone of its days.</param>
public sealed record StandInProject(
    int Id, string Code, DocumentAccessMode Mode, ProjectStatus Status, bool IsArchiving, string TimeZoneId);

/// <summary>Whom an entry is about.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="OwnerUserId">Owner.</param>
/// <param name="StandInUserId">Who works in place of the owner.</param>
public sealed record StandInParties(int ProjectId, int OwnerUserId, int StandInUserId);

/// <summary>Which entries; the parts are joined by "and".</summary>
/// <param name="Id">One entry.</param>
/// <param name="ProjectId">Of the project.</param>
/// <param name="OwnerUserId">Of the owner.</param>
/// <param name="StandInUserId">Of the person who works in place of an owner.</param>
/// <param name="NotOver">Neither ended nor past; the last day may be yesterday in some time zone.</param>
public sealed record OwnerStandInFilter(
    int? Id = null, int? ProjectId = null, int? OwnerUserId = null, int? StandInUserId = null, bool NotOver = false);

/// <summary>A person who owns documents in the project.</summary>
/// <param name="UserId">Person.</param>
/// <param name="DisplayName">Name.</param>
/// <param name="DocumentCount">How many documents.</param>
public sealed record StandInOwnerRow(int UserId, string DisplayName, int DocumentCount);

/// <summary>A project where the person owns documents.</summary>
/// <param name="Project">Project.</param>
/// <param name="DocumentCount">How many documents.</param>
public sealed record StandInOwnProject(StandInProject Project, int DocumentCount);

/// <summary>A chosen document that still belongs to the owner.</summary>
/// <param name="Id">Document.</param>
/// <param name="BusinessKey">Its key.</param>
public sealed record StandInDocumentRow(long Id, string BusinessKey);

/// <summary>An entry with the names.</summary>
public sealed record OwnerStandInRow
{
    /// <summary>Entry.</summary>
    public required int Id { get; init; }

    /// <summary>Project of the documents.</summary>
    public required StandInProject Project { get; init; }

    /// <summary>Owner.</summary>
    public required int OwnerUserId { get; init; }

    /// <summary>Name of the owner.</summary>
    public required string OwnerDisplayName { get; init; }

    /// <summary>How many documents the owner has in the project now.</summary>
    public required int OwnerDocumentCount { get; init; }

    /// <summary>Who works in place of the owner.</summary>
    public required int StandInUserId { get; init; }

    /// <summary>Name of that person.</summary>
    public required string StandInDisplayName { get; init; }

    /// <summary>The account of that person works.</summary>
    public required bool StandInIsActive { get; init; }

    /// <summary>First day, included.</summary>
    public required DateOnly FirstDay { get; init; }

    /// <summary>Last day, included.</summary>
    public required DateOnly LastDay { get; init; }

    /// <summary>All documents of the owner.</summary>
    public required bool AllDocuments { get; init; }

    /// <summary>The chosen ones that still belong to the owner; empty for all.</summary>
    public required IReadOnlyList<StandInDocumentRow> Documents { get; init; }

    /// <summary>The person may approve as well.</summary>
    public required bool MayApprove { get; init; }

    /// <summary>Who made the entry; <c>null</c> - the account is gone.</summary>
    public required string? CreatedByDisplayName { get; init; }

    /// <summary>When it was ended before the last day, UTC; <c>null</c> - it was not.</summary>
    public required DateTime? EndedAt { get; init; }

    /// <summary>Who ended it.</summary>
    public required string? EndedByDisplayName { get; init; }

    /// <summary>Version.</summary>
    public required byte[] RowVersion { get; init; }
}
