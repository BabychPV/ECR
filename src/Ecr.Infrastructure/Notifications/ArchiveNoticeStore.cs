using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Notifications;

/// <summary>
/// ✎ project-window (stage 7, portion 2, P2): the latest archive emails over <c>sys_ecr.ArchiveNotice</c> (a table outside the EF model,
/// <c>08-system-tables.sql</c>).
/// </summary>
/// <remarks>
/// ⚠ Raw SQL goes through <c>EcrDbContext.Database</c>: in the caller's transaction (the archive mark), there is no commit of its own.
/// Separate permissions are not needed — an ordinary table (<c>db_datareader</c>/<c>db_datawriter</c> of the service).
/// </remarks>
public sealed class ArchiveNoticeStore(EcrDbContext db) : IArchiveNoticeStore
{
    /// <inheritdoc />
    public async Task<ArchiveNotice?> FindAsync(int projectId, ArchiveNoticeKind kind, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQuery<Row>(
                $"""
                 SELECT BlockersHash, SentAt FROM sys_ecr.ArchiveNotice WITH (UPDLOCK, HOLDLOCK)
                  WHERE ProjectId = {projectId} AND Kind = {(byte)kind}
                 """)
            .ToListAsync(ct).ConfigureAwait(false);
        return rows.Count == 0 ? null : new ArchiveNotice(rows[0].BlockersHash, DateTime.SpecifyKind(rows[0].SentAt, DateTimeKind.Utc));
    }

    /// <inheritdoc />
    public Task SaveAsync(int projectId, ArchiveNoticeKind kind, ArchiveNotice notice, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notice);
        return db.Database.ExecuteSqlAsync(
            $"""
             UPDATE sys_ecr.ArchiveNotice SET BlockersHash = {notice.BlockersHash}, SentAt = {notice.SentAt}
              WHERE ProjectId = {projectId} AND Kind = {(byte)kind};
             IF @@ROWCOUNT = 0
                 INSERT sys_ecr.ArchiveNotice (ProjectId, Kind, BlockersHash, SentAt)
                 VALUES ({projectId}, {(byte)kind}, {notice.BlockersHash}, {notice.SentAt});
             """,
            ct);
    }

    /// <inheritdoc />
    public Task ClearAsync(int projectId, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"DELETE FROM sys_ecr.ArchiveNotice WHERE ProjectId = {projectId}", ct);

    /// <summary>Table row (for <c>SqlQuery</c>).</summary>
    private sealed class Row
    {
        public byte[] BlockersHash { get; set; } = [];

        public DateTime SentAt { get; set; }
    }
}
