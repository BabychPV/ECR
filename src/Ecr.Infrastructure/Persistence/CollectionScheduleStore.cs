// src/Ecr.Infrastructure/Persistence/CollectionScheduleStore.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="ICollectionScheduleStore"/> over <see cref="EcrDbContext"/>.</summary>
public sealed class CollectionScheduleStore(EcrDbContext db) : ICollectionScheduleStore
{
    /// <summary>
    /// The list ceiling is the same as at startup (<c>MaxCollectionSchedules</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ The number is repeated, not borrowed: <c>Ecr.Api</c> references
    /// <c>Ecr.Infrastructure</c>, not the other way round. A mismatch is not silent:
    /// a screen that shows more than startup sets is immediately visible by
    /// <c>lastError</c> in the rows above the ceiling.
    /// </remarks>
    public const int MaxSchedules = 1_000;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ScheduledSourceEntity>> ListAsync(string? dataSourceCode, CancellationToken ct)
        => await (from s in db.CollectionSchedules.AsNoTracking()
                  join e in db.SourceEntities.AsNoTracking() on s.SourceEntityId equals e.Id
                  join d in db.DataSources.AsNoTracking() on e.DataSourceId equals d.Id
                  where dataSourceCode == null || d.Code == dataSourceCode
                  orderby e.Code
                  select new ScheduledSourceEntity(s, e.Code, e.DisplayName, d.Id, d.Code, e.SourceKind, e.Kind, e.IsActive))
            .Take(MaxSchedules)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ WITHOUT <c>AsNoTracking</c>: this schedule is about to be edited. Also on the joined
    /// sets: it turns tracking off for the WHOLE query, and the edit silently
    /// does not reach the database (verified by the row version test).
    /// </remarks>
    public async Task<ScheduledSourceEntity?> FindAsync(int collectionScheduleId, CancellationToken ct)
        => await (from s in db.CollectionSchedules
                  join e in db.SourceEntities on s.SourceEntityId equals e.Id
                  join d in db.DataSources on e.DataSourceId equals d.Id
                  where s.Id == collectionScheduleId
                  select new ScheduledSourceEntity(s, e.Code, e.DisplayName, d.Id, d.Code, e.SourceKind, e.Kind, e.IsActive))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ A left join, not two queries: an entity without a schedule is the
    /// ordinary creation case, not "not found".
    /// </remarks>
    public async Task<SourceEntityScheduling?> FindSourceEntityAsync(int sourceEntityId, CancellationToken ct)
        => await (from e in db.SourceEntities.AsNoTracking()
                  where e.Id == sourceEntityId
                  join d in db.DataSources.AsNoTracking() on e.DataSourceId equals d.Id
                  join s in db.CollectionSchedules.AsNoTracking() on e.Id equals s.SourceEntityId into schedules
                  from s in schedules.DefaultIfEmpty()
                  select new SourceEntityScheduling(
                      e.Code, e.DisplayName, s == null ? null : s.Id, d.Id, d.Code, e.SourceKind, e.Kind, e.IsActive))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CollectionSchedule>> FindDependentsAsync(int collectionScheduleId, CancellationToken ct)
        => await db.CollectionSchedules
            .Where(s => s.DependsOnScheduleId == collectionScheduleId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>How many ms to wait for the dependency lock (15 s by default).</summary>
    public int DependencyLockTimeoutMs { get; init; } = 15000;

    /// <inheritdoc />
    public async Task LockDependenciesAsync(int dataSourceId, CancellationToken ct)
    {
        // A transactional application lock per connection: two simultaneous `PUT A→B` and `PUT B→A` do not see each
        // other under RCSI, so without the lock both would pass the cycle check (the same technique as in UserStore).
        var result = new Microsoft.Data.SqlClient.SqlParameter("@rc", System.Data.SqlDbType.Int)
        {
            Direction = System.Data.ParameterDirection.Output,
        };
        await db.Database.ExecuteSqlRawAsync(
            "EXEC @rc = sp_getapplock @Resource = @res, @LockMode = N'Exclusive', "
            + "@LockOwner = N'Transaction', @LockTimeout = @timeout;",
            [
                result,
                new Microsoft.Data.SqlClient.SqlParameter("@res", $"ecr.collection-schedule-deps.{dataSourceId}"),
                new Microsoft.Data.SqlClient.SqlParameter("@timeout", DependencyLockTimeoutMs),
            ],
            ct).ConfigureAwait(false);

        if (result.Value is int code && code < 0)
        {
            // A timeout (-1) and deadlocks (-2/-3) are a conflict, not a failure: the client repeats the request.
            throw new Application.Errors.ConcurrencyConflictException(
                Ecr.Domain.Errors.ErrorCodes.JobStateConflict,
                $"Залежності розкладів з'єднання {dataSourceId} зараз змінює інший запит; повторіть.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-JOB-0409.collectionScheduleChanged" });
        }
    }

    /// <inheritdoc />
    public async Task<int?> ReadDependsOnAsync(int collectionScheduleId, CancellationToken ct)
        => await db.CollectionSchedules.AsNoTracking()
            .Where(s => s.Id == collectionScheduleId)
            .Select(s => s.DependsOnScheduleId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public bool IsForeignKeyViolation(Exception failure)
        // ⚠ Only the dependency key: another 547 (e.g. a source entity) is not a dependency race but a real error.
        => failure is DbUpdateException { InnerException: Microsoft.Data.SqlClient.SqlException { Number: 547 } sql }
           && sql.Message.Contains("FK_CS_DependsOn", StringComparison.Ordinal);

    /// <inheritdoc />
    public void Add(CollectionSchedule schedule) => db.CollectionSchedules.Add(schedule);

    /// <inheritdoc />
    public void Remove(CollectionSchedule schedule) => db.CollectionSchedules.Remove(schedule);
}
