using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Security;

/// <summary>
/// F384: the entry by which a person writes into a document in place of its owner is the same one when the write is saved as when it was allowed.
/// </summary>
/// <remarks>
/// <see cref="Note"/> remembers by which entry the document was opened to the person; <see cref="HoldAsync"/>, the first step of the transaction, locks the
/// entry to the end of it and asks the same question again. ⛔ The entry is locked by one statement and the owner read by the next: in one statement the owner
/// would be the one from before the wait for the lock. The document isn't locked, two saves of one person would wait for each other; whoever changes its
/// owner or the mode of the project takes the entries first (<see cref="OwnerStandInStore.EnterAsync"/>).
/// </remarks>
internal sealed class StandInGate(EcrDbContext db)
{
    private readonly Dictionary<AccessProfile, Dictionary<long, StandInRight?>> _noted = new(ReferenceEqualityComparer.Instance);

    /// <summary>Remembers the entry for the document as the first question about it saw it; later ones change nothing.</summary>
    public void Note(AccessProfile profile, long documentId, int projectId, int? ownerUserId)
    {
        if (profile.StandIns.Count == 0)
        {
            return;
        }

        if (!_noted.TryGetValue(profile, out var documents))
        {
            _noted[profile] = documents = [];
        }

        documents.TryAdd(documentId, profile.StandInFor(projectId, ownerUserId, documentId));
    }

    /// <summary>The entry that opened the document to the person; <c>null</c> - none did.</summary>
    public StandInRight? RightIn(AccessProfile profile, long documentId)
        => _noted.TryGetValue(profile, out var documents) ? documents.GetValueOrDefault(documentId) : null;

    /// <summary>Locks the entries and checks that they still open the documents.</summary>
    /// <exception cref="ConcurrencyConflictException">An entry was ended or changed, or a document has another owner.</exception>
    /// <exception cref="InvalidOperationException">No transaction, or nobody asked whether the person sees the document.</exception>
    public async Task HoldAsync(AccessProfile profile, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        if (profile.StandIns.Count == 0 || documentIds.Count == 0)
        {
            return;
        }

        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Outside a transaction the lock of the entry would be gone at once.");
        }

        var noted = _noted.GetValueOrDefault(profile);
        var rights = documentIds.Distinct().ToDictionary(
            id => id,
            id => noted is not null && noted.TryGetValue(id, out var right)
                ? right
                : throw new InvalidOperationException(
                    $"Whether the person sees document {id.ToString(CultureInfo.InvariantCulture)} has to be asked before it is written."));

        foreach (var right in rights.Values.OfType<StandInRight>().DistinctBy(r => r.Id).OrderBy(r => r.Id))
        {
            var version = Convert.FromHexString(right.Version);
            var held = await db.Database.SqlQuery<int>($"""
                SET LOCK_TIMEOUT {LockWaitGuard.LockTimeoutMs};
                SELECT s.Id AS Value FROM doc.OwnerStandIn AS s WITH (REPEATABLEREAD, ROWLOCK)
                 WHERE s.Id = {right.Id} AND s.RowVersion = {version} AND s.EndedAt IS NULL
                """).ToListAsync(ct).ConfigureAwait(false);
            if (held.Count == 0)
            {
                throw Ended();
            }
        }

        var ids = rights.Keys.ToList();
        var now = await (from d in db.Documents.AsNoTracking()
                         join p in db.Projects on d.ProjectId equals p.Id
                         where ids.Contains(d.Id)
                         select new { d.Id, d.ProjectId, d.CreatedByUserId, p.DocumentAccessMode })
            .ToDictionaryAsync(d => d.Id, ct)
            .ConfigureAwait(false);
        foreach (var (id, right) in rights)
        {
            var current = now.TryGetValue(id, out var d) && d.DocumentAccessMode == DocumentAccessMode.OwnerScoped
                ? profile.StandInFor(d.ProjectId, d.CreatedByUserId, id)
                : null;
            if (current?.Id != right?.Id)
            {
                throw Ended();
            }
        }
    }

    private static ConcurrencyConflictException Ended()
        => new(
            ErrorCodes.DocumentSubmitted, "The person does not work in place of the owner of the document any more; nothing was saved.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-0409.standInEnded" });
}
