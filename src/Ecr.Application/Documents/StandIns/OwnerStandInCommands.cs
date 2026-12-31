// src/Ecr.Application/Documents/StandIns/OwnerStandInCommands.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.StandIns;

/// <summary>F384: sets, changes and ends the entry of a person who works some days in place of an owner.</summary>
/// <remarks>
/// ⛔ Each change is one transaction that starts with <see cref="IOwnerStandInStore.EnterAsync"/>; the facts it rests on (the mode, the owner of the
/// documents, other entries) are read after it. The journal and the letter to the owner are written in the same transaction.
/// </remarks>
public sealed class OwnerStandInCommands(
    IOwnerStandInStore store,
    IOwnerStandInQuery query,
    IEditAssignmentManagementStore people,
    IAccessDecisionService access,
    IUnitOfWork uow,
    ICurrentUser currentUser,
    IClock clock,
    OwnerStandInEnding ending,
    OwnerStandInReader reader,
    OwnerStandInNotifier letters)
{
    /// <summary>Journal: a person was set.</summary>
    public const string SetEvent = "OwnerStandInSet";

    /// <summary>Journal: the days, the documents or the approval were changed.</summary>
    public const string ChangedEvent = "OwnerStandInChanged";

    /// <summary>Sets a person in place of an owner.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="request">Whom, when and where.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<OwnerStandInDto> SetAsync(int projectId, CreateOwnerStandInRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = await ProfileAsync(ct).ConfigureAwait(false);
        await ProjectVisibility.RequireKnownAsync(access, profile, projectId, ct).ConfigureAwait(false);
        _ = await OpenProjectAsync(projectId, ct).ConfigureAwait(false);
        RequireMaySet(profile, projectId, request.OwnerUserId);
        if (request.MayApprove)
        {
            RequireMayAllowApproval(profile, projectId, request.OwnerUserId);
        }

        var terms = new OwnerStandInTerms(request.FirstDay, request.LastDay, request.DocumentIds, request.MayApprove);
        var id = 0;
        await EditAssignmentAccess.InTransactionAsync(uow, async inner =>
        {
            await store.EnterAsync(projectId, request.OwnerUserId, inner).ConfigureAwait(false);
            var project = await OpenProjectAsync(projectId, inner).ConfigureAwait(false);
            var entry = OwnerStandIn.Create(
                projectId, request.OwnerUserId, request.StandInUserId, terms, profile.UserId, OwnerStandInRules.Today(project, clock.UtcNow),
                clock.UtcNow);
            await RequirePeopleAsync(projectId, request.OwnerUserId, request.StandInUserId, inner).ConfigureAwait(false);
            await RequireFreeAsync(projectId, request.OwnerUserId, terms, exceptId: null, inner).ConfigureAwait(false);

            store.Add(entry);
            await uow.SaveChangesAsync(inner).ConfigureAwait(false);
            id = entry.Id;
            await ending.RecordAsync(SetEvent, entry, before: null, OwnerStandInRules.Terms(entry), profile.UserId, inner).ConfigureAwait(false);
            await letters.QueueAsync(OwnerStandInLetter.Set, entry, project, profile.UserId, inner).ConfigureAwait(false);
            await uow.SaveChangesAsync(inner).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return await reader.OneAsync(profile, id, ct).ConfigureAwait(false);
    }

    /// <summary>Changes the days, the documents or the approval of an entry that is not over.</summary>
    /// <param name="id">Entry.</param>
    /// <param name="request">All the terms as they become.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<OwnerStandInDto> ChangeAsync(int id, ChangeOwnerStandInRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = await ProfileAsync(ct).ConfigureAwait(false);
        var parties = await RequirePartiesAsync(profile, id, ct).ConfigureAwait(false);
        if (parties.StandInUserId != profile.UserId)
        {
            RequireMaySet(profile, parties.ProjectId, parties.OwnerUserId);
        }

        var terms = new OwnerStandInTerms(request.FirstDay, request.LastDay, request.DocumentIds, request.MayApprove);
        await EditAssignmentAccess.InTransactionAsync(uow, async inner =>
        {
            await store.EnterAsync(parties.ProjectId, parties.OwnerUserId, inner).ConfigureAwait(false);
            var entry = await store.FindForChangeAsync(parties.ProjectId, id, VersionIn(request.BaseVersion), inner).ConfigureAwait(false)
                        ?? throw OwnerStandInRules.NotFound();

            // The entry is held, so what is read here is the last one: the screen of the person may be older.
            if (!string.Equals(OwnerStandInRules.VersionOf(entry.RowVersion), request.BaseVersion?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw OwnerStandInRules.Conflict("err.ECR-DOC-0409.standInStale", "The entry was changed after it was opened.");
            }

            var before = OwnerStandInRules.Terms(entry);
            var widens = entry.WidensApproval(terms);
            var project = await OpenProjectAsync(parties.ProjectId, inner).ConfigureAwait(false);
            entry.Change(terms, profile.UserId, OwnerStandInRules.Today(project, clock.UtcNow));
            if (widens)
            {
                RequireMayAllowApproval(profile, parties.ProjectId, parties.OwnerUserId);
            }

            await RequirePeopleAsync(parties.ProjectId, parties.OwnerUserId, parties.StandInUserId, inner).ConfigureAwait(false);
            await RequireFreeAsync(parties.ProjectId, parties.OwnerUserId, terms, id, inner).ConfigureAwait(false);

            await ending.RecordAsync(ChangedEvent, entry, before, OwnerStandInRules.Terms(entry), profile.UserId, inner).ConfigureAwait(false);
            await letters.QueueAsync(OwnerStandInLetter.Changed, entry, project, profile.UserId, inner).ConfigureAwait(false);
            await uow.SaveChangesAsync(inner).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return await reader.OneAsync(profile, id, ct).ConfigureAwait(false);
    }

    /// <summary>Ends an entry now; one that is over already stays as it is.</summary>
    /// <param name="id">Entry.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<OwnerStandInDto> EndAsync(int id, CancellationToken ct)
    {
        var profile = await ProfileAsync(ct).ConfigureAwait(false);
        var parties = await RequirePartiesAsync(profile, id, ct).ConfigureAwait(false);
        if (!OwnerStandInRules.MayEnd(profile, parties))
        {
            throw OwnerStandInRules.Forbidden();
        }

        await EditAssignmentAccess.InTransactionAsync(uow, async inner =>
        {
            await store.EnterAsync(parties.ProjectId, parties.OwnerUserId, inner).ConfigureAwait(false);
            var project = await query.FindProjectAsync(parties.ProjectId, inner).ConfigureAwait(false)
                          ?? throw OwnerStandInRules.NotFound();
            var today = OwnerStandInRules.Today(project, clock.UtcNow);
            var entry = (await store.ListNotOverAsync(parties.ProjectId, today, id, inner).ConfigureAwait(false)).SingleOrDefault();
            if (entry is null)
            {
                return;
            }

            await ending.EndAsync(entry, profile.UserId, inner).ConfigureAwait(false);
            await letters.QueueAsync(OwnerStandInLetter.Ended, entry, project, profile.UserId, inner).ConfigureAwait(false);
            await uow.SaveChangesAsync(inner).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        return await reader.OneAsync(profile, id, ct).ConfigureAwait(false);
    }

    /// <summary>The project as it is now: owners decide in it, and it is not in the archive.</summary>
    private async Task<StandInProject> OpenProjectAsync(int projectId, CancellationToken ct)
    {
        var project = await query.FindProjectAsync(projectId, ct).ConfigureAwait(false) ?? throw ProjectVisibility.NotFound(projectId);
        if (project.Mode != DocumentAccessMode.OwnerScoped)
        {
            throw OwnerStandInRules.Refused("err.ECR-DOC-0422.standInNotHere", "In this project owners do not decide who sees their documents.");
        }

        return OwnerStandInRules.IsArchived(project)
            ? throw OwnerStandInRules.Refused("err.ECR-DOC-0422.standInArchived", "The project is in the archive.")
            : project;
    }

    /// <summary>The owner has access by roles of their own, and nothing closes the project to the person.</summary>
    /// <remarks>
    /// The server knows the Windows groups only of who is signed in: while the owner is away, a role that comes from a group is not seen, and the person
    /// would have nothing to stand in for. So the roles given to the owner directly decide, also when the owner asks.
    /// </remarks>
    private async Task RequirePeopleAsync(int projectId, int ownerUserId, int standInUserId, CancellationToken ct)
    {
        var users = await people.GetUsersAsync([ownerUserId, standInUserId], ct).ConfigureAwait(false);
        var owner = users.GetValueOrDefault(ownerUserId);
        var ownRights = owner is { IsActive: true } ? await access.BuildProfileByOwnRolesAsync(ownerUserId, ct).ConfigureAwait(false) : null;
        if (ownRights?.MayOwnDocumentsIn(projectId) != true)
        {
            throw OwnerStandInRules.Refused(
                "err.ECR-DOC-0422.standInOwnerNoRole", "The owner has no role in the project given directly.",
                ("owner", owner?.DisplayName ?? "#" + ownerUserId.ToString(CultureInfo.InvariantCulture)));
        }

        var person = users.GetValueOrDefault(standInUserId);
        var rights = person is { IsActive: true }
            ? await EditAssignmentAccess.TryBuildProfileAsync(access, standInUserId, ct).ConfigureAwait(false)
            : null;
        if (rights is null || rights.DeniesProject(projectId))
        {
            throw OwnerStandInRules.Refused("err.ECR-DOC-0422.standInPersonInvalid", "This person cannot work in the project.");
        }
    }

    /// <summary>The chosen documents are of the owner, and nobody else works in them on these days.</summary>
    private async Task RequireFreeAsync(int projectId, int ownerUserId, OwnerStandInTerms terms, int? exceptId, CancellationToken ct)
    {
        if (terms.DocumentIds is { } chosen)
        {
            var ids = chosen.Distinct().ToList();
            if (await query.CountOwnedAsync(projectId, ownerUserId, ids, ct).ConfigureAwait(false) != ids.Count)
            {
                throw OwnerStandInRules.Refused("err.ECR-DOC-0422.standInOtherDocuments", "Some chosen documents are not of this owner.");
            }
        }

        var others = await store.ListOverlappingAsync(projectId, ownerUserId, terms, exceptId, ct).ConfigureAwait(false);
        if (others.Count > 0)
        {
            var other = others[0];
            var names = await people.GetUsersAsync([other.StandInUserId], ct).ConfigureAwait(false);
            throw OwnerStandInRules.Conflict(
                "err.ECR-DOC-0409.standInOverlap", "Another person works in these documents on these days.",
                ("standIn", names.GetValueOrDefault(other.StandInUserId)?.DisplayName ?? string.Empty),
                ("firstDay", OwnerStandInRules.Day(other.FirstDay)), ("lastDay", OwnerStandInRules.Day(other.LastDay)));
        }
    }

    private async Task<StandInParties> RequirePartiesAsync(AccessProfile profile, int id, CancellationToken ct)
        => await query.FindPartiesAsync(id, ct).ConfigureAwait(false) is { } parties && OwnerStandInRules.Sees(profile, parties)
            ? parties
            : throw OwnerStandInRules.NotFound();

    private static void RequireMaySet(AccessProfile profile, int projectId, int ownerUserId)
    {
        if (!OwnerStandInRules.MaySet(profile, projectId, ownerUserId))
        {
            throw OwnerStandInRules.Forbidden();
        }
    }

    private static void RequireMayAllowApproval(AccessProfile profile, int projectId, int ownerUserId)
    {
        if (!OwnerStandInRules.MayAllowApproval(profile, projectId, ownerUserId))
        {
            throw OwnerStandInRules.ApprovalForbidden();
        }
    }

    private static byte[] VersionIn(string? text)
    {
        try
        {
            return Convert.FromHexString(text?.Trim() ?? string.Empty);
        }
        catch (FormatException)
        {
            return [];
        }
    }

    private async Task<AccessProfile> ProfileAsync(CancellationToken ct)
        => await access.BuildProfileAsync(EditAssignmentAccess.RequireUser(currentUser), ct).ConfigureAwait(false);
}
