using Ecr.Application.Security;

namespace Ecr.Application.Documents;

/// <summary>
/// One rule for every text about a source document: its id, key and project are given only to a reader who may view it, by a role in its project or
/// by an assignment in the document (<see cref="DocumentVisibility.RequireInDocumentAsync"/>); others get the month and whom to ask. Issues, "Check", the submission and the approval ask here.
/// </summary>
public static class SourceDocumentNames
{
    /// <summary>The right to view a document.</summary>
    public const string Permission = "Document.View";

    /// <summary>The question for one document: a check names one source. The answer is kept, so it is for one request.</summary>
    /// <param name="access">Access decisions.</param>
    /// <param name="profile">Rights of the reader.</param>
    public static Func<long, CancellationToken, Task<bool>> For(IAccessDecisionService access, AccessProfile profile)
    {
        var known = new Dictionary<long, bool>();
        return async (documentId, ct) =>
        {
            if (!known.TryGetValue(documentId, out var isNamed))
            {
                known[documentId] = isNamed = (await access.CanReadDocumentAsync(profile, documentId, ct).ConfigureAwait(false)).IsAllowed
                    && (await ViewedAsync(access, profile, [documentId], ct).ConfigureAwait(false)).Contains(documentId);
            }

            return isNamed;
        };
    }

    /// <summary>Those of the documents that may be named: asked together, not one by one.</summary>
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
            : await ViewedAsync(
                    access,
                    profile,
                    (await access.CanReadDocumentsAsync(profile, documentIds, ct).ConfigureAwait(false)).Where(d => d.Value.IsAllowed).Select(d => d.Key).ToHashSet(),
                    ct)
                .ConfigureAwait(false);
    }

    /// <summary>Of documents the reader sees, those with the right to view. A role that is valid everywhere asks nothing more of the database.</summary>
    private static async Task<IReadOnlySet<long>> ViewedAsync(
        IAccessDecisionService access, AccessProfile profile, HashSet<long> seen, CancellationToken ct)
    {
        if (seen.Count == 0 || PermissionCheck.IsGranted(profile, Permission))
        {
            return seen;
        }

        var projects = await access.DocumentProjectIdsAsync(seen, ct).ConfigureAwait(false);
        var viewed = projects.Where(d => PermissionCheck.IsGrantedIn(profile, Permission, d.Value)).Select(d => d.Key).ToHashSet();
        if (profile.HasDocumentParticipations)
        {
            long[] rest = [.. projects.Where(d => !viewed.Contains(d.Key) && !profile.DeniesProject(d.Value)).Select(d => d.Key)];
            if (rest.Length > 0)
            {
                viewed.UnionWith(await access.ParticipatingAsync(profile, rest, ct).ConfigureAwait(false));
            }
        }

        return viewed;
    }
}
