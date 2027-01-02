// src/Ecr.Application/Documents/StandIns/OwnerStandInEnding.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Documents.StandIns;

/// <summary>F384: ends entries and writes the journal, inside the transaction of the caller, who has entered already (<see cref="IOwnerStandInStore.EnterAsync"/>).</summary>
public sealed class OwnerStandInEnding(IOwnerStandInStore store, IAuditWriter audit, ICurrentUser currentUser, IClock clock)
{
    /// <summary>Journal: it was ended before the last day.</summary>
    public const string EndedEvent = "OwnerStandInEnded";

    /// <summary>
    /// Ends every entry of the project: its owners no longer decide who sees their documents. The journal only, no letters.
    /// </summary>
    /// <param name="project">Project.</param>
    /// <param name="byUserId">Who changes the project.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task EndAllAsync(StandInProject project, int byUserId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        var today = OwnerStandInRules.Today(project, clock.UtcNow);
        foreach (var entry in await store.ListNotOverAsync(project.Id, today, id: null, ct).ConfigureAwait(false))
        {
            await EndAsync(entry, byUserId, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Ends one entry; saved by the caller.</summary>
    /// <param name="entry">Entry that is not over.</param>
    /// <param name="byUserId">Who ends it.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task EndAsync(OwnerStandIn entry, int byUserId, CancellationToken ct)
    {
        entry.End(byUserId, clock.UtcNow);
        await RecordAsync(EndedEvent, entry, OwnerStandInRules.Terms(entry), after: null, byUserId, ct).ConfigureAwait(false);
    }

    /// <summary>Writes an event of an entry into the journal of access.</summary>
    /// <param name="eventType">Event.</param>
    /// <param name="entry">Entry.</param>
    /// <param name="before">Terms before; <c>null</c> - it was not.</param>
    /// <param name="after">Terms after; <c>null</c> - it is over.</param>
    /// <param name="byUserId">Who did it.</param>
    /// <param name="ct">Cancellation token.</param>
    internal Task RecordAsync(string eventType, OwnerStandIn entry, object? before, object? after, int byUserId, CancellationToken ct)
        => audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow, eventType, entry.StandInUserId, TargetRoleId: null,
                JsonSerializer.Serialize(new
                {
                    standInId = entry.Id,
                    projectId = entry.ProjectId,
                    ownerUserId = entry.OwnerUserId,
                    standInUserId = entry.StandInUserId,
                    before,
                    after,
                }),
                byUserId, currentUser.CorrelationId),
            ct);
}
