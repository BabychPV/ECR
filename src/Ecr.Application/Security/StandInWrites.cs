using Ecr.Application.Ports;

namespace Ecr.Application.Security;

/// <summary>F384: the one way to write into a document as a person, and what the entry of a person in place of the owner gives there.</summary>
public static class StandInWrites
{
    /// <summary>The owner in whose place the person acts in the document, for the journal of the sheet; <c>null</c> - nobody's.</summary>
    /// <param name="access">Access decisions, the ones by which the person saw the document.</param>
    /// <param name="profile">Rights of the person.</param>
    /// <param name="documentId">Document.</param>
    public static int? OwnerInWhosePlace(this IAccessDecisionService access, AccessProfile profile, long documentId)
    {
        ArgumentNullException.ThrowIfNull(access);

        return access.StandInIn(profile, documentId)?.OwnerUserId;
    }

    /// <summary>
    /// The profile for choosing entries of registries in this document: in place of the owner, what the owner may choose too. ⛔ Only for that question.
    /// </summary>
    /// <param name="access">Access decisions, the ones by which the person saw the document.</param>
    /// <param name="profile">Rights of the person.</param>
    /// <param name="documentId">Document.</param>
    public static AccessProfile ForChoosingIn(this IAccessDecisionService access, AccessProfile profile, long documentId)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        return access.StandInIn(profile, documentId) is { } right ? profile.WithChoiceOf(right.Owner) : profile;
    }

    /// <summary><see cref="ForChoosingIn"/> for a caller that has not asked yet whether the person sees the document; that stays with the caller.</summary>
    /// <param name="access">Access decisions.</param>
    /// <param name="profile">Rights of the person.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<AccessProfile> ForChoosingInAsync(
        this IAccessDecisionService access, AccessProfile profile, long documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        if (profile.StandIns.Count > 0)
        {
            await access.CanReadDocumentAsync(profile, documentId, ct).ConfigureAwait(false);
        }

        return access.ForChoosingIn(profile, documentId);
    }

    /// <summary>
    /// <see cref="IUnitOfWork.ExecuteInTransactionAsync"/> that first makes sure that whoever writes in place of the owner still does
    /// (<see cref="IAccessDecisionService.HoldStandInsAsync"/>); the entry can't be ended before the commit. For everybody else it is that method.
    /// </summary>
    /// <param name="uow">Unit of work.</param>
    /// <param name="access">Access decisions, the ones by which the person saw the document.</param>
    /// <param name="profile">Rights the write was allowed by.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="operation">The write.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task WriteDocumentAsync(
        this IUnitOfWork uow, IAccessDecisionService access, AccessProfile profile, long documentId,
        Func<CancellationToken, Task> operation, CancellationToken ct)
        => uow.WriteDocumentsAsync(access, profile, [documentId], operation, ct);

    /// <summary>The same for several documents.</summary>
    /// <param name="uow">Unit of work.</param>
    /// <param name="access">Access decisions.</param>
    /// <param name="profile">Rights the write was allowed by.</param>
    /// <param name="documentIds">Documents.</param>
    /// <param name="operation">The write.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task WriteDocumentsAsync(
        this IUnitOfWork uow, IAccessDecisionService access, AccessProfile profile, IReadOnlyCollection<long> documentIds,
        Func<CancellationToken, Task> operation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uow);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(operation);

        return profile.StandIns.Count == 0
            ? uow.ExecuteInTransactionAsync(operation, ct)
            : uow.ExecuteInTransactionAsync(
                async inner =>
                {
                    await access.HoldStandInsAsync(profile, documentIds, inner).ConfigureAwait(false);
                    await operation(inner).ConfigureAwait(false);
                },
                ct);
    }
}
