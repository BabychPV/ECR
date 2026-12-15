using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Notifications;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P2): останні листи про архів над <c>sys_ecr.ArchiveNotice</c> (таблиця поза моделлю EF,
/// <c>08-system-tables.sql</c>).
/// </summary>
/// <remarks>
/// ⚠ Сирий SQL іде через <c>EcrDbContext.Database</c>: у транзакції викликача (позначка архіву), власного коміту немає.
/// Прав окремо не треба — звичайна таблиця (<c>db_datareader</c>/<c>db_datawriter</c> служби).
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

    /// <summary>Рядок таблиці (для <c>SqlQuery</c>).</summary>
    private sealed class Row
    {
        public byte[] BlockersHash { get; set; } = [];

        public DateTime SentAt { get; set; }
    }
}
