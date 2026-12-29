// src/Ecr.Application/Ports/IPermitTaskStore.cs
namespace Ecr.Application.Ports;

/// <summary>F295: the permits that documents still need and nothing follows, for "My tasks".</summary>
public interface IPermitTaskStore
{
    /// <summary>
    /// The places of documents that need a permit of <paramref name="registryDefIds"/> which has ended or ends by <paramref name="lastEnd"/> and
    /// has no replacement; the earliest end first. One command for any number of permits.
    /// </summary>
    /// <remarks>
    /// Needed: the permit is the last word of a header field or of a live row in a document of <paramref name="projectIds"/>, whose project is not
    /// archived and has an open period that the end of the permit concerns. Replacement: an active permit of the same type and number that lasts
    /// longer than <paramref name="lastEnd"/> (what "Renew" makes, once activated), or another permit that follows this one in the same place.
    /// <para>What the reader may not see below the project is NOT left out here: the caller asks it by the places.</para>
    /// </remarks>
    /// <param name="registryDefIds">Header registries of the permit types.</param>
    /// <param name="projectIds">Projects whose documents the reader sees.</param>
    /// <param name="today">The day the end is compared with.</param>
    /// <param name="lastEnd">The latest end that is asked for.</param>
    /// <param name="eachDocument">
    /// Every document apart; <c>false</c> - one stands for all of the same project, template and owner, whose limits are the same.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<PermitTaskPlace>> ListAsync(
        IReadOnlyCollection<int> registryDefIds, IReadOnlyCollection<int> projectIds, DateOnly today, DateOnly lastEnd, bool eachDocument, CancellationToken ct);

    /// <summary>
    /// The same question in two steps, because one place that the reader sees is enough for a permit. First without <paramref name="only"/>: a few
    /// places of each permit. Then with the permits that are still without a seen place, all of them from <see cref="PermitTaskPlaces.Unfinished"/>:
    /// every place of these.
    /// </summary>
    /// <param name="registryDefIds">As in <see cref="ListAsync"/>.</param>
    /// <param name="projectIds">As in <see cref="ListAsync"/>.</param>
    /// <param name="today">As in <see cref="ListAsync"/>.</param>
    /// <param name="lastEnd">As in <see cref="ListAsync"/>.</param>
    /// <param name="eachDocument">As in <see cref="ListAsync"/>.</param>
    /// <param name="only"><c>null</c> - the first look at all permits; otherwise all places of these permits.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PermitTaskPlaces> LookAsync(
        IReadOnlyCollection<int> registryDefIds, IReadOnlyCollection<int> projectIds, DateOnly today, DateOnly lastEnd, bool eachDocument,
        IReadOnlyCollection<long>? only, CancellationToken ct);

    /// <summary>
    /// F354: the places of <see cref="ListAsync"/> in all projects that are still worked on, for everybody at once. What a reader may see of them is decided
    /// for each reader: ⛔ the answer itself goes to nobody and into no log.
    /// </summary>
    /// <param name="registryDefIds">Header registries of all permit types.</param>
    /// <param name="today">As in <see cref="ListAsync"/>.</param>
    /// <param name="lastEnd">As in <see cref="ListAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PermitTaskIndex> SearchAllAsync(IReadOnlyCollection<int> registryDefIds, DateOnly today, DateOnly lastEnd, CancellationToken ct);
}

/// <summary>What a look found.</summary>
/// <param name="Places">Places that need a permit replaced, the earliest end first.</param>
/// <param name="Unfinished">Permits that may have more places than these, or a first one; any other permit has been looked at in full.</param>
/// <param name="Order">The permits of both lists, the earliest end first.</param>
public sealed record PermitTaskPlaces(IReadOnlyList<PermitTaskPlace> Places, IReadOnlyList<long> Unfinished, IReadOnlyList<long> Order);

/// <summary>
/// F352, F354: places kept for a few minutes for the number on the button of "My tasks", which every page asks for. Places only: what a person may see of
/// them is asked anew each time.
/// </summary>
/// <remarks>
/// A few sets of projects are looked at one by one, that is cheap. When more of them ask, one search over all projects answers everybody. A change of a
/// permit (<c>state</c>) lets what is kept serve one more minute: who made it asks for the exact list.
/// </remarks>
public interface IPermitTaskPlacesCache
{
    /// <summary>
    /// The kept look at the projects and permit types of one reader, or a new one. <c>null</c> - ask for the shared places
    /// (<see cref="GetSharedAsync"/>): they are kept already, or enough different sets have asked to make them worth it.
    /// </summary>
    /// <param name="question">Day, registries and projects of the reader.</param>
    /// <param name="state">Data revisions of all permit registries.</param>
    /// <param name="look">The look.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PermitTaskLook?> GetOwnAsync(string question, string state, Func<CancellationToken, Task<PermitTaskLook>> look, CancellationToken ct);

    /// <summary>The kept places of all projects, or a search for them: once, however many people ask.</summary>
    /// <param name="day">The day the ends are compared with.</param>
    /// <param name="state">As in <see cref="GetOwnAsync"/>.</param>
    /// <param name="search">The search.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PermitTaskIndex> GetSharedAsync(DateOnly day, string state, Func<CancellationToken, Task<PermitTaskIndex>> search, CancellationToken ct);

    /// <summary>Somebody has just read the exact list: the number of that question must not be an older one.</summary>
    /// <param name="question">As in <see cref="GetOwnAsync"/>.</param>
    /// <param name="state">As in <see cref="GetOwnAsync"/>, read before the list.</param>
    /// <param name="found">What they found.</param>
    /// <param name="startedAt">When their search began.</param>
    public void Replace(string question, string state, PermitTaskLook found, DateTimeOffset startedAt);

    /// <summary>A document that stood for others is gone: these places are not kept any longer.</summary>
    /// <param name="found">The places.</param>
    public void Forget(PermitTaskIndex found);
}

/// <summary>A place that needs a permit replaced.</summary>
/// <param name="PermitId">The record of the permit.</param>
/// <param name="RegistryDefId">The header registry of its type.</param>
/// <param name="Number">Permit number.</param>
/// <param name="EndsOn">The first day it is not in force.</param>
/// <param name="ProjectId">Project of the document.</param>
/// <param name="DocumentId">Document, for all that have the same limits.</param>
/// <param name="PeriodKey">Period of the cell; <c>null</c> - a header field.</param>
/// <param name="ColumnDefId">Column of the cell, in the version of that period; <c>null</c> - a header field.</param>
/// <param name="SharedOwnerId">Owner of all documents that <paramref name="DocumentId"/> stands for; <c>null</c> - it stands for itself alone.</param>
public sealed record PermitTaskPlace(
    long PermitId, int RegistryDefId, string Number, DateOnly EndsOn, int ProjectId, long DocumentId, int? PeriodKey, int? ColumnDefId,
    int? SharedOwnerId = null);
