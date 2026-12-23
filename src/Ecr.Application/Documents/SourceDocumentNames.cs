using Ecr.Application.Security;

namespace Ecr.Application.Documents;

/// <summary>
/// One rule for every text about a source document: its id, key and project are given only to a reader who may open it; others get the
/// month and whom to ask. Issues, "Check", the submission and the approval ask here.
/// </summary>
public static class SourceDocumentNames
{
    /// <summary>The question for one document.</summary>
    /// <param name="access">Access decisions.</param>
    /// <param name="profile">Rights of the reader.</param>
    public static Func<long, CancellationToken, Task<bool>> For(IAccessDecisionService access, AccessProfile profile)
        => async (documentId, ct) => (await access.CanReadDocumentAsync(profile, documentId, ct).ConfigureAwait(false)).IsAllowed;

    /// <summary>Those of the documents that may be named: the number of commands doesn't depend on their number.</summary>
    /// <param name="access">Access decisions.</param>
    /// <param name="profile">Rights of the reader.</param>
    /// <param name="documentIds">Source documents.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<IReadOnlySet<long>> OfAsync(
        IAccessDecisionService access, AccessProfile profile, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(documentIds);

        return documentIds.Count == 0
            ? new HashSet<long>()
            : (await access.CanReadDocumentsAsync(profile, documentIds, ct).ConfigureAwait(false))
                .Where(d => d.Value.IsAllowed).Select(d => d.Key).ToHashSet();
    }
}
