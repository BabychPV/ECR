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
    /// <param name="own">Projects of which only the documents of one owner are asked about; <c>null</c> - none.</param>
    /// <param name="today">As in <see cref="ListAsync"/>.</param>
    /// <param name="lastEnd">As in <see cref="ListAsync"/>.</param>
    /// <param name="eachDocument">As in <see cref="ListAsync"/>.</param>
    /// <param name="only"><c>null</c> - the first look at all permits; otherwise all places of these permits.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PermitTaskPlaces> LookAsync(
        IReadOnlyCollection<int> registryDefIds, IReadOnlyCollection<int> projectIds, PermitTaskOwn? own, DateOnly today, DateOnly lastEnd, bool eachDocument,
        IReadOnlyCollection<long>? only, CancellationToken ct);
}

/// <summary>The documents of one owner, in projects where people work with their own documents.</summary>
/// <param name="OwnerId">The owner.</param>
/// <param name="ProjectIds">The projects; none of them is among those asked about in full.</param>
public sealed record PermitTaskOwn(int OwnerId, IReadOnlyCollection<int> ProjectIds);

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
    /// (<see cref="GetSharedAsync"/>): they are kept already, or enough different sets have asked to make them worth it, or the turn of this look did not come.
    /// </summary>
    /// <param name="question">Day, registries and projects of the reader.</param>
    /// <param name="state">Data revisions of all permit registries.</param>
    /// <param name="look">The look.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PermitTaskLook?> GetOwnAsync(string question, string state, Func<CancellationToken, Task<PermitTaskLook>> look, CancellationToken ct);

    /// <summary>
    /// The kept places of all projects. The search for them goes on by itself, also when nobody waits any longer; the answer is replaced only by a whole one,
    /// and a new search begins before the old answer ends.
    /// </summary>
    /// <param name="question">What everybody asks; the day of it is the key.</param>
    /// <param name="state">As in <see cref="GetOwnAsync"/>.</param>
    /// <param name="search">The search.</param>
    /// <param name="outdated">An answer that names a document which is gone or has another owner now: a newer one is asked for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>null</c> - there is none yet: the search takes longer than a reader waits, or it has failed.</returns>
    public Task<PermitTaskIndex?> GetSharedAsync(
        PermitTaskQuestion question, string state, IPermitTaskSearch search, PermitTaskIndex? outdated, CancellationToken ct);

    /// <summary>Somebody has just read the exact list: the number of that question must not be an older one.</summary>
    /// <param name="question">As in <see cref="GetOwnAsync"/>.</param>
    /// <param name="state">As in <see cref="GetOwnAsync"/>, read before the list.</param>
    /// <param name="found">What they found.</param>
    /// <param name="startedAt">When their search began.</param>
    public void Replace(string question, string state, PermitTaskLook found, DateTimeOffset startedAt);

    /// <summary>A document that stood for others is gone: this look is not kept any longer.</summary>
    /// <param name="found">Its places.</param>
    public void Forget(PermitTaskIndex found);
}

/// <summary>
/// F354: the search for the places of all projects that are still worked on, for everybody at once, in parts of a few seconds. Each part has a connection of
/// its own, so it needs nothing of the request that has started it. ⛔ What it finds goes to nobody and into no log: what a reader may see of it is decided
/// for each reader.
/// </summary>
public interface IPermitTaskSearch
{
    /// <summary>The permits that end by then without a renewal, the earliest end first, in parts that cost about the same: by their uses, not by their number.</summary>
    /// <param name="question">What is asked.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<IReadOnlyList<long>>> SplitAsync(PermitTaskQuestion question, CancellationToken ct);

    /// <summary>The permits of one part that documents need replaced, and where.</summary>
    /// <param name="question">What is asked.</param>
    /// <param name="permits">The part.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<PermitTaskPart> SearchAsync(PermitTaskQuestion question, IReadOnlyList<long> permits, CancellationToken ct);
}

/// <summary>What everybody asks.</summary>
/// <param name="RegistryDefIds">Header registries of all permit types.</param>
/// <param name="Today">The day the end is compared with.</param>
/// <param name="LastEnd">The latest end that is asked for.</param>
public sealed record PermitTaskQuestion(IReadOnlyCollection<int> RegistryDefIds, DateOnly Today, DateOnly LastEnd);

/// <summary>A place that needs a permit replaced.</summary>
/// <param name="PermitId">The record of the permit.</param>
/// <param name="RegistryDefId">The header registry of its type.</param>
/// <param name="Number">Permit number.</param>
/// <param name="EndsOn">The first day it is not in force.</param>
/// <param name="ProjectId">Project of the document.</param>
/// <param name="DocumentId">Document, for all that have the same limits.</param>
/// <param name="PeriodKey">Period of the cell; <c>null</c> - a header field.</param>
/// <param name="ColumnDefId">Column of the cell, in the version of that period; <c>null</c> - a header field.</param>
/// <param name="OwnerId">Owner of the document, and of all that it stands for.</param>
/// <param name="IsShared">It stands for others too; otherwise for itself alone.</param>
public sealed record PermitTaskPlace(
    long PermitId, int RegistryDefId, string Number, DateOnly EndsOn, int ProjectId, long DocumentId, int? PeriodKey, int? ColumnDefId,
    int OwnerId = 0, bool IsShared = false);
