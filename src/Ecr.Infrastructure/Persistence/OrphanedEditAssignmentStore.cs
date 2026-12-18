// src/Ecr.Infrastructure/Persistence/OrphanedEditAssignmentStore.cs
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IOrphanedEditAssignmentStore"/> над <see cref="EcrDbContext"/> (один запит).</summary>
/// <remarks>
/// ⚠ «Вимкнений» = <c>IsActive = 0</c>; тимчасове блокування (<c>LockedUntil</c>) сюди не входить — воно минає саме.
/// Видалений користувач неможливий: FK <c>DelegatedByUserId</c> → <c>sec.User</c>.
/// </remarks>
public sealed class OrphanedEditAssignmentStore(EcrDbContext db) : IOrphanedEditAssignmentStore
{
    /// <inheritdoc />
    public Task<int> CountAsync(DateTime utcNow, CancellationToken ct)
        => Query(utcNow).CountAsync(ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<OrphanedEditAssignment>> ListAsync(DateTime utcNow, int limit, CancellationToken ct)
    {
        var rows = await Query(utcNow)
            .OrderBy(x => x.DocumentId).ThenBy(x => x.Id)
            .Take(limit)
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(r => new OrphanedEditAssignment(r.Id, r.DocumentId, r.ProjectId, r.IssuerUserId, r.OwnerUserId, r.OwnerActive))];
    }

    private IQueryable<Row> Query(DateTime utcNow)
        => from a in db.EditAssignments.AsNoTracking()
           join issuer in db.Users.AsNoTracking() on a.DelegatedByUserId equals issuer.Id
           join d in db.Documents.AsNoTracking() on a.DocumentId equals d.Id
           join owner in db.Users.AsNoTracking() on d.CreatedByUserId equals owner.Id
           where !issuer.IsActive && (a.ExpiresAt == null || a.ExpiresAt > utcNow)
           select new Row { Id = a.Id, DocumentId = a.DocumentId, ProjectId = d.ProjectId, IssuerUserId = a.DelegatedByUserId, OwnerUserId = d.CreatedByUserId, OwnerActive = owner.IsActive };

    private sealed class Row
    {
        public long Id { get; init; }

        public long DocumentId { get; init; }

        public int ProjectId { get; init; }

        public int IssuerUserId { get; init; }

        public int OwnerUserId { get; init; }

        public bool OwnerActive { get; init; }
    }
}
