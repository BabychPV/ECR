using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IOwnerStandInStore"/> over EF Core.</summary>
public sealed class OwnerStandInStore(EcrDbContext db) : IOwnerStandInStore
{
    private static readonly string LockRowsSql = LockWaitGuard.LimitedWait + """
        SELECT s.CreatedAt AS Value FROM doc.OwnerStandIn AS s WITH (XLOCK, ROWLOCK)
         WHERE s.ProjectId = {0} AND s.EndedAt IS NULL AND ({1} = 0 OR s.OwnerUserId = {1})
        """;

    /// <inheritdoc />
    /// <remarks>
    /// One lock for a project, not for an owner: the access mode concerns all the owners of a project, and these actions are short and rare. The rows are
    /// locked by a column that no index holds, so the lock is on the row itself, where a save waits for it, and not on an index.
    /// </remarks>
    public async Task EnterAsync(int projectId, int? ownerUserId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Outside a transaction the lock would be gone at once.");
        }

        var resource = "ecr:owner-stand-in:" + projectId.ToString(CultureInfo.InvariantCulture);
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @got int;
            EXEC @got = sys.sp_getapplock @Resource = {resource}, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = {LockWaitGuard.LockTimeoutMs};
            IF @got < 0 THROW 51222, N'The entries of the project are being changed.', 1;
            """, ct).ConfigureAwait(false);
        await db.Database.SqlQueryRaw<DateTime>(LockRowsSql, projectId, ownerUserId ?? 0).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OwnerStandIn>> ListOverlappingAsync(
        int projectId, int ownerUserId, OwnerStandInTerms terms, int? exceptId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(terms);

        var sameDays = db.OwnerStandIns.AsNoTracking()
            .Where(s => s.ProjectId == projectId && s.OwnerUserId == ownerUserId && s.EndedAt == null && s.Id != (exceptId ?? 0)
                        && s.FirstDay <= terms.LastDay && s.LastDay >= terms.FirstDay);
        if (terms.DocumentIds is { } ids)
        {
            sameDays = sameDays.Where(s => s.AllDocuments || s.Documents.Any(d => ids.Contains(d.DocumentId)));
        }

        return await sameDays.Include(s => s.Documents).OrderBy(s => s.FirstDay).ThenBy(s => s.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<OwnerStandIn?> FindForChangeAsync(int projectId, int id, byte[] baseVersion, CancellationToken ct)
    {
        var entry = await db.OwnerStandIns.Include(s => s.Documents)
            .SingleOrDefaultAsync(s => s.Id == id && s.ProjectId == projectId, ct).ConfigureAwait(false);
        if (entry is not null)
        {
            var row = db.Entry(entry);
            row.Property(s => s.RowVersion).OriginalValue = baseVersion;
            row.Property(s => s.LastDay).IsModified = true;
        }

        return entry;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OwnerStandIn>> ListNotOverAsync(int projectId, DateOnly today, int? id, CancellationToken ct)
        => await db.OwnerStandIns.Include(s => s.Documents)
            .Where(s => s.ProjectId == projectId && s.EndedAt == null && s.LastDay >= today && (id == null || s.Id == id))
            .OrderBy(s => s.Id)
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public void Add(OwnerStandIn entry) => db.OwnerStandIns.Add(entry);
}
