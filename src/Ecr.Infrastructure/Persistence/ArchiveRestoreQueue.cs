using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ project-window (етап 7, порція 2, P8a): черга повернень року з архіву над <c>itg.ArchiveTransferRequest</c> (таблиця поза
/// моделлю EF, <c>08-system-tables.sql</c>).
/// </summary>
/// <remarks>
/// ⚠ Сирий SQL іде через <c>EcrDbContext.Database</c>: у транзакції викликача, власного коміту немає. Прав окремо не треба —
/// звичайна таблиця (<c>db_datareader</c>/<c>db_datawriter</c> служби). <c>arc.*</c> не чіпається.
/// </remarks>
public sealed class ArchiveRestoreQueue(EcrDbContext db) : IArchiveRestoreQueue
{
    private const string Restore = "Restore";

    /// <summary>Межа читання черги за ніч (правило 6): запитів повернення — одиниці.</summary>
    private const int MaxPending = 500;

    /// <inheritdoc />
    public async Task<ArchiveRestoreRequest?> FindPendingAsync(int projectId, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQuery<Row>(
                $"""
                 SELECT Id, Year, ProjectId, RequestedBy, Reason, WindowOffsetDays, CreatedAt, Attempts
                   FROM itg.ArchiveTransferRequest WITH (UPDLOCK, HOLDLOCK)
                  WHERE ProjectId = {projectId} AND Direction = {Restore} AND Status = {ArchiveRestoreStatus.Pending}
                 """)
            // ⚠ P8b: без OrderBy EF попереджає RowLimitingOperationWithoutOrderBy (у тестах — виняток, EfWarningGuard).
            .OrderBy(r => r.Id)
            .Take(1)
            .ToListAsync(ct).ConfigureAwait(false);
        return rows.Count == 0
            ? null
            : rows[0].ToRequest(DateTime.SpecifyKind(rows[0].CreatedAt, DateTimeKind.Utc));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ArchiveRestoreRequest>> ListPendingAsync(CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQuery<Row>(
                $"""
                 SELECT Id, Year, ProjectId, RequestedBy, Reason, WindowOffsetDays, CreatedAt, Attempts
                   FROM itg.ArchiveTransferRequest
                  WHERE Direction = {Restore} AND Status = {ArchiveRestoreStatus.Pending}
                 """)
            .OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)
            .Take(MaxPending)
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(r => r.ToRequest(DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc)))];
    }

    /// <inheritdoc />
    public async Task<long> EnqueueAsync(ArchiveRestoreRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        // ⚠ INSERT … OUTPUT не компонується (Take обгорнув би його в підзапит) — читається потоком, рівно один рядок.
        var ids = db.Database
            .SqlQuery<long>(
                $"""
                 INSERT itg.ArchiveTransferRequest (Year, Direction, ProjectId, RequestedBy, Reason, WindowOffsetDays, Status, CreatedAt)
                 OUTPUT inserted.Id AS Value
                 VALUES ({request.Year}, {Restore}, {request.ProjectId}, {request.RequestedBy}, {request.Reason},
                         {request.WindowOffsetDays}, {ArchiveRestoreStatus.Pending}, {request.CreatedAt})
                 """)
            .AsAsyncEnumerable();
        await foreach (var id in ids.WithCancellation(ct).ConfigureAwait(false))
        {
            return id;
        }

        throw new InvalidOperationException("INSERT itg.ArchiveTransferRequest returned no Id.");
    }

    /// <inheritdoc />
    public async Task<bool> CompleteAsync(long id, string status, DateTime at, string? errorCode, CancellationToken ct)
    {
        var changed = await db.Database
            .ExecuteSqlAsync(
                $"""
                 UPDATE itg.ArchiveTransferRequest
                    SET Status = {status}, DoneAt = {at}, Error = COALESCE({errorCode}, Error),
                        Attempts = Attempts + CASE WHEN {status} = {ArchiveRestoreStatus.Failed} THEN 1 ELSE 0 END
                  WHERE Id = {id} AND Status = {ArchiveRestoreStatus.Pending}
                 """,
                ct)
            .ConfigureAwait(false);
        return changed == 1;
    }

    /// <inheritdoc />
    public async Task<bool> RetryAsync(long id, string errorCode, CancellationToken ct)
    {
        var changed = await db.Database
            .ExecuteSqlAsync(
                $"""
                 UPDATE itg.ArchiveTransferRequest SET Attempts = Attempts + 1, Error = {errorCode}
                  WHERE Id = {id} AND Status = {ArchiveRestoreStatus.Pending}
                 """,
                ct)
            .ConfigureAwait(false);
        return changed == 1;
    }

    /// <summary>Рядок таблиці (для <c>SqlQuery</c>).</summary>
    private sealed class Row
    {
        public long Id { get; set; }

        public int Year { get; set; }

        public int ProjectId { get; set; }

        public int RequestedBy { get; set; }

        public string Reason { get; set; } = string.Empty;

        public int? WindowOffsetDays { get; set; }

        public DateTime CreatedAt { get; set; }

        public int Attempts { get; set; }

        /// <summary>Запит; <paramref name="createdAtUtc"/> — <see cref="CreatedAt"/> з <c>Kind = Utc</c> (ставить викликач, L3-01).</summary>
        /// <param name="createdAtUtc">Момент створення, UTC.</param>
        public ArchiveRestoreRequest ToRequest(DateTime createdAtUtc)
            => new(Id, Year, ProjectId, RequestedBy, Reason, WindowOffsetDays, createdAtUtc, Attempts);
    }
}
