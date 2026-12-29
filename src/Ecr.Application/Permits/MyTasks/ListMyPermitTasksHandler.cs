// src/Ecr.Application/Permits/MyTasks/ListMyPermitTasksHandler.cs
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
    IPermitTypeStore types, IPermitTaskStore store, IAccessDecisionService access, ICurrentUser currentUser, IClock clock)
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
        var places = (await store.ListAsync(
                mine.Keys, projects, today, today.AddDays(DaysAhead), eachDocument: profile.HasDocumentParticipations, ct).ConfigureAwait(false))
            .Where(p => !RegistryAccess.IsDeniedIn(profile, p.RegistryDefId, p.ProjectId))
            .ToList();
        var cells = places.Where(p => p.ColumnDefId is not null).Select(p => p.DocumentId).Distinct().ToList();
        var scopes = cells.Count == 0
            ? new Dictionary<long, DocumentReadScope>()
            : await access.ReadScopesAsync(profile, cells, ct).ConfigureAwait(false);

        // A permit is named by any of its places that the reader sees; the header is seen by everybody who sees the document. The column is asked by
        // its id: a code that a later version renamed is not known any more, and the place would be hidden from everybody.
        bool Seen(PermitTaskPlace place)
            => place is not { ColumnDefId: { } column, PeriodKey: { } period }
               || (scopes.TryGetValue(place.DocumentId, out var scope) && scope.InPeriod(new PeriodKey(period)).CanReadColumn(column));
        var rows = places.Where(Seen).DistinctBy(p => p.PermitId).Take(take + 1).ToList();
        return new PermitTasksDto(
            [.. rows.Take(take).Select(r => new PermitTaskItemDto(
                r.PermitId, r.Number, mine[r.RegistryDefId].Code, mine[r.RegistryDefId].NameL10n.Values, r.EndsOn, r.EndsOn.DayNumber - today.DayNumber))],
            rows.Count > take);
    }
}
