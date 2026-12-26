using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ project-window (stage 7, portion 2, P8a): the queue of year restores from the archive over <c>itg.ArchiveTransferRequest</c> (a table outside the
/// EF model, <c>08-system-tables.sql</c>).
/// </summary>
/// <remarks>
/// ⚠ Raw SQL goes through <c>EcrDbContext.Database</c>: in the caller's transaction, there is no commit of its own. No separate permissions needed —
/// an ordinary table (<c>db_datareader</c>/<c>db_datawriter</c> of the service). <c>arc.*</c> is not touched.
/// </remarks>
public sealed class ArchiveRestoreQueue(EcrDbContext db) : IArchiveRestoreQueue
{
    private const string Restore = "Restore";

    /// <summary>The queue read bound per night (rule 6): restore requests are a handful.</summary>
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
            // ⚠ P8b: without OrderBy EF warns RowLimitingOperationWithoutOrderBy (in tests — an exception, EfWarningGuard).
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
        // ⚠ INSERT … OUTPUT is not composable (Take would wrap it in a subquery) — read as a stream, exactly one row.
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

    /// <inheritdoc />
    public async Task<bool> IsReturnUnfinishedAsync(int year, CancellationToken ct)
        => await db.Database
            .SqlQuery<int>(
                $"""
                 SELECT CASE WHEN EXISTS (
                            SELECT 1 FROM itg.ArchiveTransferRequest AS r
                             WHERE r.Year = {year} AND r.Direction = {Restore} AND r.Status <> {ArchiveRestoreStatus.Done}
                               AND (r.Attempts > 0 OR r.Status = {ArchiveRestoreStatus.Pending})
                               AND NOT EXISTS (SELECT 1 FROM itg.ArchiveTransferRequest AS d
                                                WHERE d.Year = r.Year AND d.Direction = r.Direction AND d.Status = {ArchiveRestoreStatus.Done}
                                                  AND d.Id > r.Id)) THEN 1 ELSE 0 END AS Value
                 """)
            .SingleAsync(ct).ConfigureAwait(false) == 1;

    /// <summary>Table row (for <c>SqlQuery</c>).</summary>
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

        /// <summary>A request; <paramref name="createdAtUtc"/> — <see cref="CreatedAt"/> with <c>Kind = Utc</c> (set by the caller, L3-01).</summary>
        /// <param name="createdAtUtc">Creation moment, UTC.</param>
        public ArchiveRestoreRequest ToRequest(DateTime createdAtUtc)
            => new(Id, Year, ProjectId, RequestedBy, Reason, WindowOffsetDays, createdAtUtc, Attempts);
    }
}
