// src/Ecr.Application/Permits/MyTasks/ListMyPermitTasksHandler.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Permits.MyTasks;

/// <summary>F295: the permits the caller has to replace, the most urgent first.</summary>
/// <param name="Items">The permits: the ended ones first, then by the day of the end.</param>
/// <param name="HasMore">There are more than <paramref name="Items"/>.</param>
/// <param name="IsPartial">Only for the number on a button: the search is not finished, <paramref name="Items"/> are certain and there may be more.</param>
public sealed record PermitTasksDto(IReadOnlyList<PermitTaskItemDto> Items, bool HasMore, bool IsPartial = false);

/// <summary>A permit that documents use and nothing follows.</summary>
/// <param name="Id">The permit.</param>
/// <param name="Number">Its number.</param>
/// <param name="TypeCode">Code of its type.</param>
/// <param name="TypeNameL10n">Name of its type.</param>
/// <param name="EndsOn">The first day it is not in force.</param>
/// <param name="EndsInDays">Days until then; zero or less - it has ended.</param>
public sealed record PermitTaskItemDto(
    long Id, string Number, string TypeCode, IReadOnlyDictionary<string, string> TypeNameL10n, DateOnly EndsOn, int EndsInDays);

/// <summary>
/// F295: "Permits to renew" of "My tasks". Asked only of who may renew a permit (<see cref="RenewPermitHandler"/>) and open it: somebody
/// who only reads permits can do nothing about the end of one.
/// </summary>
/// <remarks>
/// ⚠ A partial answer ("N+" on the button) may hint that there is a permit the reader does not see: that something may exist, never its number or name.
/// ⚠ The number may be up to five minutes older than the documents; the list is always exact. It never counts what a document that the reader has handed over
/// needs: then the number is what the list says.
/// </remarks>
public sealed class ListMyPermitTasksHandler(
    IPermitTypeStore types,
    IPermitTaskStore store,
    IPermitTaskPlacesCache kept,
    IPermitTaskSearch search,
    IPermitGroupStore groups,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock)
{
    /// <summary>
    /// How long before the end a permit becomes a task. The Permits page warns earlier (<c>EndingSoonDays</c> of the client): there it is a
    /// mark to look at, here it is work to do.
    /// </summary>
    public const int DaysAhead = 30;

    /// <summary>Rows of an answer when the caller doesn't say.</summary>
    public const int DefaultLimit = 50;

    /// <summary>Rows of an answer at most.</summary>
    public const int MaxLimit = 200;

    /// <summary>Resources of the grants on registries. Who may write another registry than those of permits gets an empty list, not a refusal.</summary>
    private static readonly string RegistryGrants = $"{ResourceKind.Registry}:";

    /// <summary>Reads the tasks of the caller.</summary>
    /// <param name="limit">How many rows, 1..200.</param>
    /// <param name="counter">Only the number is shown: the places may be a few minutes old.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="AccessDeniedException">The caller may not change permits, or may not open them.</exception>
    public async Task<PermitTasksDto> HandleAsync(int? limit, bool counter, CancellationToken ct)
    {
        // The page of a permit is opened by the right itself, not by a grant on one registry.
        var profile = await PermissionCheck.RequireAsync(access, currentUser, ListPermitsHandler.Permission, ct).ConfigureAwait(false);
        var all = await types.ListSummariesAsync(ct).ConfigureAwait(false);
        var mine = all
            .Where(t => RegistryAccess.CanAccess(profile, RenewPermitHandler.Permission, GrantLevel.Write, t.HeaderRegistryDefId)
                        && RegistryAccess.CanAccess(profile, ListPermitsHandler.Permission, GrantLevel.Read, t.HeaderRegistryDefId))
            .ToDictionary(t => t.HeaderRegistryDefId);
        if (mine.Count == 0 && !PermissionCheck.IsGranted(profile, RenewPermitHandler.Permission)
            && !profile.Grants.Any(g => g.Value >= GrantLevel.Write && g.Key.StartsWith(RegistryGrants, StringComparison.Ordinal)))
        {
            throw RegistryAccess.Denied(RenewPermitHandler.Permission);
        }

        var projects = ListDocumentsHandler.ReadableProjects(profile, GetPermitUsagesHandler.DocumentPermission);

        // Where people see only their own documents, the owner of a document is told of the permits in it; who takes part in it is not.
        var owned = ListDocumentsHandler.OwnedProjects(profile, GetPermitUsagesHandler.DocumentPermission);
        if (mine.Count == 0 || (projects.Count == 0 && owned.Count == 0))
        {
            return new PermitTasksDto([], false);
        }

        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        var today = DateOnly.FromDateTime(clock.UtcNow);
        var lastEnd = today.AddDays(DaysAhead);
        var each = profile.HasDocumentParticipations;
        int[] registries = [.. all.Select(t => t.HeaderRegistryDefId).Distinct().Order()];
        var state = await StateAsync(registries, ct).ConfigureAwait(false);
        var question = string.Create(
            CultureInfo.InvariantCulture,
            $"{today:yyyyMMdd}|{(each ? 1 : 0)}|{string.Join(',', mine.Keys.Order())}|{string.Join(',', projects.Order())}");
        PermitTaskOwn? own = null;
        if (owned.Count > 0)
        {
            own = new PermitTaskOwn(profile.UserId, owned);
            question += string.Create(CultureInfo.InvariantCulture, $"|{own.OwnerId}:{string.Join(',', owned.Order())}");
        }

        var startedAt = new DateTimeOffset(DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc));
        Task<PermitTaskPlaces> SearchAsync(IReadOnlyCollection<long>? only, CancellationToken token)
            => store.LookAsync(mine.Keys, projects, own, today, lastEnd, each, only, token);

        if (!counter)
        {
            return await AnswerExactlyAsync().ConfigureAwait(false);
        }

        // F354: the look at these projects alone, while few ask; then, or when it is not enough for this reader, the places shared by everybody.
        var look = await LookAsync().ConfigureAwait(false);
        PermitTaskView? certain = null;
        if (look is not null)
        {
            var ofOwn = NewView();
            certain = ofOwn;
            var isCurrent = await ofOwn.AddAsync(look.Index, look.Order, take, ct).ConfigureAwait(false);
            if (ofOwn.IsOwnOutdated)
            {
                return await AnswerExactlyAsync().ConfigureAwait(false);
            }

            if (!isCurrent)
            {
                kept.Forget(look.Index);
            }
            else if (ofOwn.Missing(look.Unfinished, look.Order, take).Count == 0)
            {
                return Answer(ofOwn);
            }
        }

        PermitTaskIndex? outdated = null;
        while (true)
        {
            var shared = await kept.GetSharedAsync(new PermitTaskQuestion(registries, today, lastEnd), state, search, outdated, ct).ConfigureAwait(false);
            if (shared is null)
            {
                // The shared search has just given up: from then on each reader has a look of their own, this one too.
                if (look is null && await LookAsync().ConfigureAwait(false) is { } alone)
                {
                    var ofAlone = NewView();
                    var isAll = await ofAlone.AddAsync(alone.Index, alone.Order, take, ct).ConfigureAwait(false)
                                && ofAlone.Missing(alone.Unfinished, alone.Order, take).Count == 0;
                    return ofAlone.IsOwnOutdated ? await AnswerExactlyAsync().ConfigureAwait(false) : Answer(ofAlone, isPartial: !isAll);
                }

                return Answer(certain ?? NewView(), isPartial: true);
            }

            var ofShared = NewView();
            var isWhole = await ofShared.AddAsync(shared, [.. shared.Permits.Select(p => p.Id)], take, ct).ConfigureAwait(false);
            if (ofShared.IsOwnOutdated)
            {
                return await AnswerExactlyAsync().ConfigureAwait(false);
            }

            if (isWhole || outdated is not null)
            {
                return Answer(ofShared, isPartial: !isWhole);
            }

            (certain, outdated) = (ofShared, shared);
        }

        PermitTaskView NewView() => new(profile, access, mine.Keys.ToHashSet(), projects, owned);

        Task<PermitTaskLook?> LookAsync() => kept.GetOwnAsync(
            question,
            state,
            async token =>
            {
                var found = await SearchAsync(only: null, token).ConfigureAwait(false);
                return new PermitTaskLook(PermitTaskIndex.Of(found.Places), found.Unfinished, found.Order);
            },
            ct);

        // The list; the number too, when a document of the reader has been handed over since the places were found. That is one look, and it is kept: whoever has
        // seen the exact answer must not find an older number on the button.
        async Task<PermitTasksDto> AnswerExactlyAsync()
        {
            var exact = await ExactAsync().ConfigureAwait(false);
            kept.Replace(question, state, exact.Look, startedAt);
            return Answer(exact.Seen);
        }

        async Task<(PermitTaskView Seen, PermitTaskLook Look)> ExactAsync()
        {
            var first = await SearchAsync(only: null, ct).ConfigureAwait(false);
            var view = NewView();
            await view.AddAsync(PermitTaskIndex.Of(first.Places), first.Order, take, ct).ConfigureAwait(false);

            // What the first look left out matters only for a permit without a seen place, and only until the answer is full.
            if (view.Missing(first.Unfinished, first.Order, take) is not { Count: > 0 } missing)
            {
                return (view, new PermitTaskLook(PermitTaskIndex.Of(first.Places), first.Unfinished, first.Order));
            }

            var rest = await SearchAsync(missing, ct).ConfigureAwait(false);
            await view.AddAsync(PermitTaskIndex.Of(rest.Places), first.Order, take, ct).ConfigureAwait(false);
            var looked = missing.ToHashSet();
            return (view, new PermitTaskLook(
                PermitTaskIndex.Of(first.Places.Where(p => !looked.Contains(p.PermitId)).Concat(rest.Places)),
                [.. first.Unfinished.Where(p => !looked.Contains(p))],
                first.Order));
        }

        PermitTasksDto Answer(PermitTaskView view, bool isPartial = false)
        {
            var rows = view.InOrder.Take(take + 1).ToList();
            return new PermitTasksDto(
                [.. rows.Take(take).Select(r => new PermitTaskItemDto(
                    r.Id, r.Number, mine[r.RegistryDefId].Code, mine[r.RegistryDefId].NameL10n.Values, r.EndsOn, r.EndsOn.DayNumber - today.DayNumber))],
                rows.Count > take,
                isPartial);
        }
    }

    /// <summary>
    /// A permit that is saved, activated or renewed raises the revision of its registry: what is kept then serves one more minute, in every process.
    /// </summary>
    private async Task<string> StateAsync(int[] registries, CancellationToken ct)
    {
        var revisions = await groups.GetDataRevisionsAsync(registries, ct).ConfigureAwait(false);
        return string.Join(',', registries.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r}:{revisions.GetValueOrDefault(r)}")));
    }
}
