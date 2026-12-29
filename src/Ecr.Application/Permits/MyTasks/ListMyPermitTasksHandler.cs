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
public sealed record PermitTasksDto(IReadOnlyList<PermitTaskItemDto> Items, bool HasMore);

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
public sealed class ListMyPermitTasksHandler(
    IPermitTypeStore types,
    IPermitTaskStore store,
    IPermitTaskPlacesCache kept,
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
        var mine = (await types.ListSummariesAsync(ct).ConfigureAwait(false))
            .Where(t => RegistryAccess.CanAccess(profile, RenewPermitHandler.Permission, GrantLevel.Write, t.HeaderRegistryDefId)
                        && RegistryAccess.CanAccess(profile, ListPermitsHandler.Permission, GrantLevel.Read, t.HeaderRegistryDefId))
            .ToDictionary(t => t.HeaderRegistryDefId);
        if (mine.Count == 0 && !PermissionCheck.IsGranted(profile, RenewPermitHandler.Permission)
            && !profile.Grants.Any(g => g.Value >= GrantLevel.Write && g.Key.StartsWith(RegistryGrants, StringComparison.Ordinal)))
        {
            throw RegistryAccess.Denied(RenewPermitHandler.Permission);
        }

        var projects = ListDocumentsHandler.ReadableProjects(profile, GetPermitUsagesHandler.DocumentPermission);
        if (mine.Count == 0 || projects.Count == 0)
        {
            return new PermitTasksDto([], false);
        }

        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        var today = DateOnly.FromDateTime(clock.UtcNow);
        var each = profile.HasDocumentParticipations;
        var question = await QuestionAsync(mine.Keys, projects, today, each, ct).ConfigureAwait(false);
        var startedAt = new DateTimeOffset(DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc));
        Task<PermitTaskPlaces> LookAsync(string step, IReadOnlyCollection<long>? only)
        {
            Task<PermitTaskPlaces> SearchAsync(CancellationToken token)
                => store.LookAsync(mine.Keys, projects, today, today.AddDays(DaysAhead), each, only, token);
            return counter ? kept.GetOrAddAsync(question, only is null ? step : $"{step}:{string.Join(',', only)}", SearchAsync, ct) : SearchAsync(ct);
        }

        const string FirstStep = "first";
        var first = await LookAsync(FirstStep, only: null).ConfigureAwait(false);
        if (!counter)
        {
            // Who has just seen the exact list must not find an older number on the button.
            kept.Replace(question, FirstStep, first, startedAt);
        }

        var seen = new Dictionary<long, PermitTaskPlace>();
        await AddSeenAsync(first.Places).ConfigureAwait(false);

        // What the first look left out matters only for a permit without a seen place, and only until the answer is full.
        List<long> Missing(IEnumerable<long> of)
        {
            var asked = of.ToHashSet();
            var missing = new List<long>();
            var rowsBefore = 0;
            foreach (var permit in first.Order)
            {
                if (seen.ContainsKey(permit))
                {
                    if (++rowsBefore > take)
                    {
                        break;
                    }
                }
                else if (asked.Contains(permit))
                {
                    missing.Add(permit);
                }
            }

            return missing;
        }

        if (counter)
        {
            // Shared searches do not depend on the person: first the permits nobody has a place of yet, then those whose places this person does not see.
            var placed = first.Places.Select(p => p.PermitId).ToHashSet();
            var bare = first.Unfinished.Where(p => !placed.Contains(p)).ToList();
            var others = first.Unfinished.Where(placed.Contains).ToList();
            foreach (var (step, permits) in new[] { ("bare", bare), ("others", others) })
            {
                if (Missing(permits).Count > 0)
                {
                    await AddSeenAsync((await LookAsync(step, permits).ConfigureAwait(false)).Places).ConfigureAwait(false);
                }
            }
        }
        else if (Missing(first.Unfinished) is { Count: > 0 } missing)
        {
            await AddSeenAsync((await LookAsync("rest", missing).ConfigureAwait(false)).Places).ConfigureAwait(false);
        }

        // A permit is named by any of its places that the reader sees; the header is seen by everybody who sees the document. The column is asked by
        // its id: a code that a later version renamed is not known any more, and the place would be hidden from everybody.
        // One document of a permit is asked first, the others only when that one does not answer: a permit may have hundreds.
        async Task AddSeenAsync(IReadOnlyList<PermitTaskPlace> found)
        {
            var places = found.Where(p => !RegistryAccess.IsDeniedIn(profile, p.RegistryDefId, p.ProjectId)).ToLookup(p => p.PermitId);
            foreach (var place in places.SelectMany(p => p).Where(p => p.ColumnDefId is null || p.PeriodKey is null))
            {
                seen.TryAdd(place.PermitId, place);
            }

            foreach (var most in new[] { 1, int.MaxValue })
            {
                var asked = Missing(places.Select(p => p.Key)).SelectMany(p => places[p].Take(most)).ToList();
                if (asked.Count == 0)
                {
                    return;
                }

                var scopes = await access.ReadScopesAsync(profile, [.. asked.Select(p => p.DocumentId).Distinct()], ct).ConfigureAwait(false);
                foreach (var place in asked)
                {
                    if (scopes.TryGetValue(place.DocumentId, out var scope)
                        && scope.InPeriod(new PeriodKey(place.PeriodKey!.Value)).CanReadColumn(place.ColumnDefId!.Value))
                    {
                        seen.TryAdd(place.PermitId, place);
                    }
                }
            }
        }

        var rows = first.Order.Where(seen.ContainsKey).Select(p => seen[p]).Take(take + 1).ToList();
        return new PermitTasksDto(
            [.. rows.Take(take).Select(r => new PermitTaskItemDto(
                r.PermitId, r.Number, mine[r.RegistryDefId].Code, mine[r.RegistryDefId].NameL10n.Values, r.EndsOn, r.EndsOn.DayNumber - today.DayNumber))],
            rows.Count > take);
    }

    /// <summary>
    /// What the kept places are of. A permit that is saved, activated or renewed raises the revision of its registry, so the next number is a new one at once,
    /// in every process.
    /// </summary>
    private async Task<string> QuestionAsync(
        IEnumerable<int> registries, IReadOnlyCollection<int> projects, DateOnly today, bool each, CancellationToken ct)
    {
        int[] sorted = [.. registries.Order()];
        var revisions = await groups.GetDataRevisionsAsync(sorted, ct).ConfigureAwait(false);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{today:yyyyMMdd}|{(each ? 1 : 0)}|{string.Join(',', sorted.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r}:{revisions.GetValueOrDefault(r)}")))}|{string.Join(',', projects.Order())}");
    }
}
