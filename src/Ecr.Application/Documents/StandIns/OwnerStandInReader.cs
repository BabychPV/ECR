// src/Ecr.Application/Documents/StandIns/OwnerStandInReader.cs
using Ecr.Application.Common;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;

namespace Ecr.Application.Documents.StandIns;

/// <summary>F384: what a person sees of the people who work in place of owners.</summary>
public sealed class OwnerStandInReader(
    IOwnerStandInQuery query,
    IEditAssignmentManagementStore people,
    IAccessDecisionService access,
    OwnerStandInNotifier letters,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>The most entries in one answer.</summary>
    public const int MaxItems = 200;

    /// <summary>Who works in place of the reader, and in whose place the reader works.</summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task<MyStandInsDto> MineAsync(CancellationToken ct)
    {
        var profile = await ProfileAsync(ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        var projects = await query.ListOwnProjectsAsync(profile.UserId, ct).ConfigureAwait(false);
        var forMe = await query.ListAsync(new OwnerStandInFilter(OwnerUserId: profile.UserId), MaxItems + 1, ct).ConfigureAwait(false);
        var byMe = await query.ListAsync(new OwnerStandInFilter(StandInUserId: profile.UserId, NotOver: true), MaxItems + 1, ct).ConfigureAwait(false);

        return new MyStandInsDto(
            [.. projects
                .Where(p => !OwnerStandInRules.IsArchived(p.Project) && OwnerStandInRules.MaySet(profile, p.Project.Id, profile.UserId))
                .Select(p => new MyStandInProjectDto(p.Project.Id, p.Project.Code, OwnerStandInRules.Today(p.Project, now), p.DocumentCount))],
            [.. forMe.Take(MaxItems).Select(r => OwnerStandInRules.ToDto(r, profile, now))],
            [.. byMe.Take(MaxItems).Select(r => OwnerStandInRules.ToDto(r, profile, now)).Where(Works)],
            ListPart.Open(MaxItems, forMe.Count > MaxItems),
            ListPart.Open(MaxItems, byMe.Count > MaxItems));

        // An entry of today opens nothing when the owner has no access any more: then it is not shown as work.
        bool Works(OwnerStandInDto entry)
            => entry.State == OwnerStandInState.Planned
               || (entry.State == OwnerStandInState.OnNow
                   && profile.StandsInWithin(entry.ProjectId)
                   && profile.StandIns.Any(s => s.Id == entry.Id && s.Owner.MayOwnDocumentsIn(entry.ProjectId)));
    }

    /// <summary>The entries of a project: all of them for who manages it, their own for an owner.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<ProjectStandInsDto> OfProjectAsync(int projectId, CancellationToken ct)
    {
        var profile = await ProfileAsync(ct).ConfigureAwait(false);
        await ProjectVisibility.RequireKnownAsync(access, profile, projectId, ct).ConfigureAwait(false);
        var all = OwnerStandInRules.ManagesAll(profile, projectId);
        if (!all && !OwnerStandInRules.MaySet(profile, projectId, profile.UserId))
        {
            throw OwnerStandInRules.Forbidden();
        }

        var project = await query.FindProjectAsync(projectId, ct).ConfigureAwait(false) ?? throw ProjectVisibility.NotFound(projectId);
        var now = clock.UtcNow;
        int? only = all ? null : profile.UserId;
        var owners = await query.ListOwnersAsync(projectId, only, ct).ConfigureAwait(false);
        var rows = await query.ListAsync(new OwnerStandInFilter(ProjectId: projectId, OwnerUserId: only), MaxItems + 1, ct).ConfigureAwait(false);

        return new ProjectStandInsDto(
            projectId, OwnerStandInRules.Today(project, now), CanSet: !OwnerStandInRules.IsArchived(project), all,
            await letters.SendsAsync(ct).ConfigureAwait(false),
            [.. owners.Select(o => new StandInOwnerDto(
                o.UserId, o.DisplayName, o.DocumentCount, OwnerStandInRules.MayAllowApproval(profile, projectId, o.UserId)))],
            [.. rows.Take(MaxItems).Select(r => OwnerStandInRules.ToDto(r, profile, now))],
            ListPart.Open(MaxItems, rows.Count > MaxItems));
    }

    /// <summary>One entry as the reader gets it.</summary>
    /// <param name="profile">The reader.</param>
    /// <param name="id">Entry.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<OwnerStandInDto> OneAsync(AccessProfile profile, int id, CancellationToken ct)
    {
        var rows = await query.ListAsync(new OwnerStandInFilter(Id: id), 1, ct).ConfigureAwait(false);
        return rows is [var row] ? OwnerStandInRules.ToDto(row, profile, clock.UtcNow) : throw OwnerStandInRules.NotFound();
    }

    /// <summary>People by a part of the name, for who may set somebody in the project. The reader and the owner are never among them.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ownerUserId">Whose documents.</param>
    /// <param name="text">At least two characters.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<EditAssignmentCandidatesDto> CandidatesAsync(int projectId, int ownerUserId, string? text, CancellationToken ct)
    {
        var profile = await ProfileAsync(ct).ConfigureAwait(false);
        await ProjectVisibility.RequireKnownAsync(access, profile, projectId, ct).ConfigureAwait(false);
        if (!OwnerStandInRules.MaySet(profile, projectId, ownerUserId))
        {
            throw OwnerStandInRules.Forbidden();
        }

        return await EditAssignmentCandidateSearch.FindAsync(people, text, [profile.UserId, ownerUserId], ct).ConfigureAwait(false);
    }

    private async Task<AccessProfile> ProfileAsync(CancellationToken ct)
        => await access.BuildProfileAsync(EditAssignmentAccess.RequireUser(currentUser), ct).ConfigureAwait(false);
}
