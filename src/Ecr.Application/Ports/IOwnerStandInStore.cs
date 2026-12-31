using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Ports;

/// <summary>F384: entries of people who work in place of an owner (<c>doc.OwnerStandIn</c>), for whoever changes them or the owner.</summary>
public interface IOwnerStandInStore
{
    /// <summary>
    /// The first step of a transaction that adds, changes or ends entries of the project, gives a document to another owner or changes the access mode: one
    /// such at a time in a project, and after the saves that go on by the entries. ⛔ Whatever the decision rests on is read after it.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ownerUserId">Whose entries wait for their saves; <c>null</c> - those of every owner.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task EnterAsync(int projectId, int? ownerUserId, CancellationToken ct);

    /// <summary>
    /// Entries that aren't ended and share a day and a document of the owner with these terms. ⛔ Only after <see cref="EnterAsync"/>: a document has one
    /// stand-in on a day, and the database doesn't know that.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ownerUserId">Owner.</param>
    /// <param name="terms">Days and documents.</param>
    /// <param name="exceptId">The entry that is being changed; <c>null</c> - a new one.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<OwnerStandIn>> ListOverlappingAsync(
        int projectId, int ownerUserId, OwnerStandInTerms terms, int? exceptId, CancellationToken ct);

    /// <summary>The entry with its documents, for a change; <c>null</c> - there is none in the project.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="id">Entry.</param>
    /// <param name="baseVersion">
    /// The version the person saw: the save of another one is refused (409). The row itself is written even when only its documents change, so it always
    /// gets a new version.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public Task<OwnerStandIn?> FindForChangeAsync(int projectId, int id, byte[] baseVersion, CancellationToken ct);

    /// <summary>Entries of the project that were not ended and whose last day has not passed, for ending them. ⛔ Only after <see cref="EnterAsync"/>.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="today">Today in the project.</param>
    /// <param name="id">Only this one; <c>null</c> - all.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<OwnerStandIn>> ListNotOverAsync(int projectId, DateOnly today, int? id, CancellationToken ct);

    /// <summary>Adds an entry; saved by the unit of work.</summary>
    /// <param name="entry">Entry.</param>
    public void Add(OwnerStandIn entry);
}
