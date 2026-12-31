// src/Ecr.Application/Documents/StandIns/OwnerStandInDtos.cs
using Ecr.Application.Common;

namespace Ecr.Application.Documents.StandIns;

/// <summary>Where an entry is in time, by the days of its project.</summary>
public enum OwnerStandInState
{
    /// <summary>The first day is still to come.</summary>
    Planned = 0,

    /// <summary>Today is one of its days.</summary>
    OnNow = 1,

    /// <summary>The last day has passed.</summary>
    Ended = 2,

    /// <summary>Somebody ended it before the last day.</summary>
    EndedEarly = 3,

    /// <summary>Somebody ended it before the first day.</summary>
    Cancelled = 4,
}

/// <summary>A document chosen in an entry.</summary>
/// <param name="Id">Document.</param>
/// <param name="BusinessKey">Its key.</param>
public sealed record OwnerStandInDocumentDto(long Id, string BusinessKey);

/// <summary>One person works for some days in the documents of one owner in their place.</summary>
/// <param name="Id">Entry.</param>
/// <param name="ProjectId">Project.</param>
/// <param name="ProjectCode">Code of the project.</param>
/// <param name="OwnerUserId">Owner.</param>
/// <param name="OwnerDisplayName">Name of the owner.</param>
/// <param name="StandInUserId">Who works in place of the owner.</param>
/// <param name="StandInDisplayName">Name of that person.</param>
/// <param name="StandInIsActive"><c>false</c> - the account of that person is off.</param>
/// <param name="FirstDay">First day, included, in the time zone of the project.</param>
/// <param name="LastDay">Last day, included.</param>
/// <param name="AllDocuments">All documents of the owner, those that come later too.</param>
/// <param name="Documents">The chosen documents that still belong to the owner; empty for all.</param>
/// <param name="OwnerDocumentCount">How many documents the owner has in the project now; <c>null</c> - for a person who works only in the chosen ones.</param>
/// <param name="MayApprove">The person may approve as well.</param>
/// <param name="State">Where the entry is in time.</param>
/// <param name="CreatedByDisplayName">Who made it.</param>
/// <param name="EndedAt">When it was ended before the last day, UTC.</param>
/// <param name="EndedByDisplayName">Who ended it.</param>
/// <param name="CanChange">The reader may change it.</param>
/// <param name="CanEnd">The reader may end it.</param>
/// <param name="Version">Version for a change.</param>
public sealed record OwnerStandInDto(
    int Id,
    int ProjectId,
    string ProjectCode,
    int OwnerUserId,
    string OwnerDisplayName,
    int StandInUserId,
    string StandInDisplayName,
    bool StandInIsActive,
    DateOnly FirstDay,
    DateOnly LastDay,
    bool AllDocuments,
    IReadOnlyList<OwnerStandInDocumentDto> Documents,
    int? OwnerDocumentCount,
    bool MayApprove,
    OwnerStandInState State,
    string? CreatedByDisplayName,
    DateTime? EndedAt,
    string? EndedByDisplayName,
    bool CanChange,
    bool CanEnd,
    string Version);

/// <summary>An owner for whom the reader may set a person.</summary>
/// <param name="UserId">Owner.</param>
/// <param name="DisplayName">Name.</param>
/// <param name="DocumentCount">How many documents the owner has in the project.</param>
/// <param name="CanAllowApproval">
/// The reader may let the person approve as well: the owner, or who may approve in the whole project; otherwise the page says who can.
/// </param>
public sealed record StandInOwnerDto(int UserId, string DisplayName, int DocumentCount, bool CanAllowApproval);

/// <summary>The entries of a project that the reader may see.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="Today">Today in the time zone of the project.</param>
/// <param name="CanSet">The reader may set somebody here, for one of <paramref name="Owners"/>.</param>
/// <param name="ManagesAll">The reader does it for every owner of the project, not only for their own documents.</param>
/// <param name="OwnerGetsLetter">The owner gets a letter when somebody else sets, changes or ends an entry.</param>
/// <param name="Owners">For whom the reader may set somebody.</param>
/// <param name="Items">Entries: those that are not over first.</param>
/// <param name="Part">There are more than is given.</param>
public sealed record ProjectStandInsDto(
    int ProjectId,
    DateOnly Today,
    bool CanSet,
    bool ManagesAll,
    bool OwnerGetsLetter,
    IReadOnlyList<StandInOwnerDto> Owners,
    IReadOnlyList<OwnerStandInDto> Items,
    ListPart? Part);

/// <summary>A project where the reader may set somebody in their own place.</summary>
/// <param name="ProjectId">Project.</param>
/// <param name="ProjectCode">Code.</param>
/// <param name="Today">Today in its time zone.</param>
/// <param name="DocumentCount">How many documents the reader owns there.</param>
public sealed record MyStandInProjectDto(int ProjectId, string ProjectCode, DateOnly Today, int DocumentCount);

/// <summary>What concerns the reader.</summary>
/// <param name="Projects">Where the reader may set somebody in their own place.</param>
/// <param name="ForMe">Who works, will work or worked in place of the reader.</param>
/// <param name="ByMe">In whose place the reader works now or will work.</param>
/// <param name="Part">There are more entries <paramref name="ForMe"/> than are given.</param>
/// <param name="ByMePart">The same of <paramref name="ByMe"/>.</param>
public sealed record MyStandInsDto(
    IReadOnlyList<MyStandInProjectDto> Projects,
    IReadOnlyList<OwnerStandInDto> ForMe,
    IReadOnlyList<OwnerStandInDto> ByMe,
    ListPart? Part,
    ListPart? ByMePart);

/// <summary>A new entry.</summary>
/// <param name="OwnerUserId">Whose documents.</param>
/// <param name="StandInUserId">Who works in place of the owner.</param>
/// <param name="FirstDay">First day, included.</param>
/// <param name="LastDay">Last day, included.</param>
/// <param name="DocumentIds">The chosen documents; <c>null</c> - all of the owner in the project.</param>
/// <param name="MayApprove">The person may approve as well.</param>
public sealed record CreateOwnerStandInRequest(
    int OwnerUserId, int StandInUserId, DateOnly FirstDay, DateOnly LastDay, IReadOnlyList<long>? DocumentIds, bool MayApprove);

/// <summary>All the terms of an entry as they become.</summary>
/// <param name="FirstDay">First day, included.</param>
/// <param name="LastDay">Last day, included.</param>
/// <param name="DocumentIds">The chosen documents; <c>null</c> - all.</param>
/// <param name="MayApprove">The person may approve as well.</param>
/// <param name="BaseVersion">The version the reader saw.</param>
public sealed record ChangeOwnerStandInRequest(
    DateOnly FirstDay, DateOnly LastDay, IReadOnlyList<long>? DocumentIds, bool MayApprove, string? BaseVersion);
