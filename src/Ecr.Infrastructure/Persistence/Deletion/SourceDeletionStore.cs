// src/Ecr.Infrastructure/Persistence/Deletion/SourceDeletionStore.cs
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Errors;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence.Deletion;

/// <summary>
/// ✎ integ-source-delete-cascade: кошик з'єднань, сутностей збору й потоків — м'яке видалення (сховати, вимкнути збір, розклади
/// й мапи; дані цілі), відновлення за знімком, стирання порціями <c>DELETE TOP (N)</c> за планом з моделі EF
/// (<see cref="SourceDeletionPlan"/>).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Межі: з'єднання тягне ВСІ свої сутності й потоки (потоки — і за з'єднанням, і за сутністю); сутність — свої підлеглі
/// (<c>OwnerEntityId</c>, рекурсивно) і потоки, що її читають; потік — лише себе. Тож стирання не впирається у FK.
/// </para>
/// <para>
/// ⚠ Код видаленого об'єкта зайнятий до кінця стирання (унікальні індекси кодів не фільтровані): новий об'єкт з тим самим кодом
/// — лише після «Відновити» або чистки.
/// </para>
/// <para>
/// Кожна порція — своя транзакція з поступом у <c>ext.SourceDeletion.RowsPurged</c>: обрив (рестарт, скасування) продовжується
/// з місця наступним проходом.
/// </para>
/// </remarks>
public sealed class SourceDeletionStore(EcrDbContext db, IClock? clock = null) : ISourceDeletionStore
{
    private readonly IClock _clock = clock ?? new SystemClock();

    private DateTime Now => _clock.UtcNow;

    private static SourceDeletionPlan? _plan;

    /// <summary>План стирання (один на процес: модель незмінна).</summary>
    /// <param name="db">Контекст (його модель).</param>
    public static SourceDeletionPlan PlanFor(EcrDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        return _plan ??= SourceDeletionPlan.Build(db.Model);
    }

    /// <inheritdoc />
    public async Task<SourceDeletionScope?> ResolveScopeAsync(SourceDeletionKind kind, int id, CancellationToken ct)
    {
        switch (kind)
        {
            case SourceDeletionKind.DataSource:
            {
                var source = await db.DataSources.AsNoTracking()
                    .Where(s => s.Id == id)
                    .Select(s => new { s.Id, s.Code, s.RowVersion, s.DeletedAt })
                    .SingleOrDefaultAsync(ct).ConfigureAwait(false);
                if (source is null)
                {
                    return null;
                }

                var entities = await db.SourceEntities.AsNoTracking().Where(e => e.DataSourceId == id).Select(e => e.Id)
                    .OrderBy(e => e).ToListAsync(ct).ConfigureAwait(false);
                var streams = await db.CalcSubjects.AsNoTracking()
                    .Where(s => s.DataSourceId == id || (s.SourceEntityId != null && entities.Contains(s.SourceEntityId.Value)))
                    .Select(s => s.Id).OrderBy(s => s).ToListAsync(ct).ConfigureAwait(false);
                return new SourceDeletionScope(
                    kind, id, source.Code, source.Code, Convert.ToBase64String(source.RowVersion), id, entities, streams, source.DeletedAt);
            }

            case SourceDeletionKind.SourceEntity:
            {
                var entity = await db.SourceEntities.AsNoTracking()
                    .Where(e => e.Id == id)
                    .Select(e => new { e.Id, e.Code, e.DataSourceId, e.IsActive, e.DeletedAt, e.EntityPath, e.OwnerEntityId, e.DisplayName })
                    .SingleOrDefaultAsync(ct).ConfigureAwait(false);
                if (entity is null)
                {
                    return null;
                }

                // Підлеглі сутності (рекурсивно за власником) ідуть разом із власником.
                var entities = new List<int> { id };
                var frontier = new List<int> { id };
                while (frontier.Count > 0)
                {
                    var current = frontier;
                    frontier = await db.SourceEntities.AsNoTracking()
                        .Where(e => e.OwnerEntityId != null && current.Contains(e.OwnerEntityId.Value))
                        .Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
                    frontier.RemoveAll(entities.Contains);
                    entities.AddRange(frontier);
                }

                entities.Sort();
                var streams = await db.CalcSubjects.AsNoTracking()
                    .Where(s => s.SourceEntityId != null && entities.Contains(s.SourceEntityId.Value))
                    .Select(s => s.Id).OrderBy(s => s).ToListAsync(ct).ConfigureAwait(false);
                var version = Hash(
                    $"{entity.Id}|{entity.Code}|{entity.DataSourceId}|{entity.IsActive}|{entity.DeletedAt:O}|{entity.EntityPath}|"
                    + $"{entity.OwnerEntityId}|{entity.DisplayName}|{string.Join(',', entities)}|{string.Join(',', streams)}");
                return new SourceDeletionScope(kind, id, entity.Code, entity.Code, version, entity.DataSourceId, entities, streams, entity.DeletedAt);
            }

            case SourceDeletionKind.CalcSubject:
            {
                var stream = await db.CalcSubjects.AsNoTracking()
                    .Where(s => s.Id == id)
                    .Select(s => new { s.Id, s.Code, s.Name, s.DataSourceId, s.SourceEntityId, s.IsActive, s.DeletedAt, s.ScheduleCron, s.MethodologyId })
                    .SingleOrDefaultAsync(ct).ConfigureAwait(false);
                if (stream is null)
                {
                    return null;
                }

                var version = Hash(
                    $"{stream.Id}|{stream.Code}|{stream.Name}|{stream.DataSourceId}|{stream.SourceEntityId}|{stream.IsActive}|"
                    + $"{stream.DeletedAt:O}|{stream.ScheduleCron}|{stream.MethodologyId}");
                return new SourceDeletionScope(kind, id, stream.Code, stream.Code, version, stream.DataSourceId, [], [id], stream.DeletedAt);
            }

            default:
                return null;
        }
    }

    /// <inheritdoc />
    public async Task<SourceDeletionView?> FindLiveAsync(SourceDeletionKind kind, int id, CancellationToken ct)
    {
        var row = await db.SourceDeletions.AsNoTracking()
            .Where(d => d.ObjectKind == kind && d.ObjectId == id
                        && (d.State == SourceDeletionState.Deleted || d.State == SourceDeletionState.Purging))
            .OrderByDescending(d => d.Id)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return row is null ? null : ToView(row, Now);
    }

    /// <inheritdoc />
    public async Task<int> SoftDeleteAsync(SourceDeletionScope scope, SourceSoftDelete request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(request);

        var entityIds = scope.EntityIds.ToList();
        var streamIds = scope.StreamIds.ToList();

        // Знімок того, що вимикає видалення: відновлення повертає рівно це (вимкнене до видалення лишається вимкненим).
        var entities = await db.SourceEntities.AsNoTracking()
            .Where(e => entityIds.Contains(e.Id) && e.DeletedAt == null)
            .Select(e => new SnapshotItem(e.Id, e.IsActive)).ToListAsync(ct).ConfigureAwait(false);
        var streams = await db.CalcSubjects.AsNoTracking()
            .Where(s => streamIds.Contains(s.Id) && s.DeletedAt == null)
            .Select(s => new SnapshotItem(s.Id, s.IsActive)).ToListAsync(ct).ConfigureAwait(false);
        var touchedEntities = entities.Select(e => e.Id).ToList();
        var touchedStreams = streams.Select(s => s.Id).ToList();
        bool? sourceActive = scope.Kind == SourceDeletionKind.DataSource
            ? await db.DataSources.AsNoTracking().Where(s => s.Id == scope.ObjectId).Select(s => s.IsActive).SingleAsync(ct).ConfigureAwait(false)
            : null;
        var schedules = await db.CollectionSchedules.AsNoTracking()
            .Where(s => touchedEntities.Contains(s.SourceEntityId) && s.IsEnabled)
            .Select(s => s.Id).ToListAsync(ct).ConfigureAwait(false);
        var fieldMaps = await db.EntityFieldMaps.AsNoTracking()
            .Where(m => touchedEntities.Contains(m.SourceEntityId) && m.IsActive)
            .Select(m => m.Id).ToListAsync(ct).ConfigureAwait(false);
        var eventMaps = await db.SourceEventMaps.AsNoTracking()
            .Where(m => touchedEntities.Contains(m.SourceEntityId) && m.IsActive)
            .Select(m => m.Id).ToListAsync(ct).ConfigureAwait(false);
        var snapshot = new Snapshot(
            scope.DataSourceId, sourceActive, entities, streams, schedules, fieldMaps, eventMaps, scope.EntityIds, scope.StreamIds);

        var now = request.DeletedAt;
        if (scope.Kind == SourceDeletionKind.DataSource)
        {
            await db.DataSources.Where(s => s.Id == scope.ObjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.DeletedAt, now).SetProperty(s => s.IsActive, false), ct).ConfigureAwait(false);
        }

        await db.SourceEntities.Where(e => touchedEntities.Contains(e.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, now).SetProperty(e => e.IsActive, false), ct).ConfigureAwait(false);
        await db.CalcSubjects.Where(s => touchedStreams.Contains(s.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.DeletedAt, now).SetProperty(s => s.IsActive, false), ct).ConfigureAwait(false);
        await db.CollectionSchedules.Where(s => schedules.Contains(s.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.IsEnabled, false), ct).ConfigureAwait(false);
        await db.EntityFieldMaps.Where(m => fieldMaps.Contains(m.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.IsActive, false), ct).ConfigureAwait(false);
        await db.SourceEventMaps.Where(m => eventMaps.Contains(m.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.IsActive, false), ct).ConfigureAwait(false);

        var deletion = new SourceDeletion(
            scope.Kind, scope.ObjectId, scope.Code, scope.Name, now, request.UserId, request.Reason, request.ImpactHash,
            request.ImpactJson, JsonSerializer.Serialize(snapshot), request.PurgeAfter);
        db.SourceDeletions.Add(deletion);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return deletion.Id;
    }

    /// <inheritdoc />
    public async Task SetJobAsync(int deletionId, string jobId, CancellationToken ct)
    {
        var deletion = await db.SourceDeletions.SingleAsync(d => d.Id == deletionId, ct).ConfigureAwait(false);
        deletion.AttachJob(jobId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<SourceRestored?> RestoreAsync(int deletionId, int userId, DateTime utcNow, CancellationToken ct)
    {
        var deletion = await db.SourceDeletions.SingleOrDefaultAsync(d => d.Id == deletionId, ct).ConfigureAwait(false);
        if (deletion is null || !deletion.CanRestore(utcNow))
        {
            return null;
        }

        var snapshot = JsonSerializer.Deserialize<Snapshot>(deletion.SnapshotJson)!;

        // Батько в кошику — спершу його: інакше відновлена сутність чи потік висіли б під прихованим з'єднанням.
        if (deletion.ObjectKind != SourceDeletionKind.DataSource && snapshot.DataSourceId is { } parentSource
            && await db.DataSources.AsNoTracking().AnyAsync(s => s.Id == parentSource && s.DeletedAt != null, ct).ConfigureAwait(false))
        {
            throw ParentDeleted(deletion.Name);
        }

        if (deletion.ObjectKind == SourceDeletionKind.CalcSubject
            && await db.CalcSubjects.AsNoTracking()
                .Where(s => s.Id == deletion.ObjectId && s.SourceEntityId != null)
                .Join(db.SourceEntities.AsNoTracking(), s => s.SourceEntityId, e => e.Id, (s, e) => e.DeletedAt)
                .AnyAsync(d => d != null, ct).ConfigureAwait(false))
        {
            throw ParentDeleted(deletion.Name);
        }

        if (deletion.ObjectKind == SourceDeletionKind.DataSource)
        {
            var wasActive = snapshot.SourceActive ?? true;
            await db.DataSources.Where(s => s.Id == deletion.ObjectId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.DeletedAt, (DateTime?)null).SetProperty(s => s.IsActive, wasActive), ct)
                .ConfigureAwait(false);
        }

        foreach (var group in snapshot.Entities.GroupBy(e => e.Active))
        {
            var ids = group.Select(e => e.Id).ToList();
            var active = group.Key;
            await db.SourceEntities.Where(e => ids.Contains(e.Id))
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, (DateTime?)null).SetProperty(e => e.IsActive, active), ct)
                .ConfigureAwait(false);
        }

        foreach (var group in snapshot.Streams.GroupBy(s => s.Active))
        {
            var ids = group.Select(s => s.Id).ToList();
            var active = group.Key;
            await db.CalcSubjects.Where(s => ids.Contains(s.Id))
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.DeletedAt, (DateTime?)null).SetProperty(s => s.IsActive, active), ct)
                .ConfigureAwait(false);
        }

        var schedules = snapshot.Schedules.ToList();
        var fieldMaps = snapshot.FieldMaps.ToList();
        var eventMaps = snapshot.EventMaps.ToList();
        await db.CollectionSchedules.Where(s => schedules.Contains(s.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.IsEnabled, true), ct).ConfigureAwait(false);
        await db.EntityFieldMaps.Where(m => fieldMaps.Contains(m.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.IsActive, true), ct).ConfigureAwait(false);
        await db.SourceEventMaps.Where(m => eventMaps.Contains(m.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.IsActive, true), ct).ConfigureAwait(false);

        deletion.MarkRestored(utcNow, userId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new SourceRestored(
            [.. snapshot.Entities.Where(e => e.Active).Select(e => e.Id)],
            [.. snapshot.Streams.Where(s => s.Active).Select(s => s.Id)]);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceDeletionView>> ListAsync(CancellationToken ct)
    {
        var rows = await db.SourceDeletions.AsNoTracking()
            .OrderByDescending(d => d.Id)
            .Take(200)
            .ToListAsync(ct).ConfigureAwait(false);
        var now = Now;
        return [.. rows.Select(r => ToView(r, now))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> DueAsync(DateTime utcNow, CancellationToken ct)
        => await db.SourceDeletions.AsNoTracking()
            .Where(d => d.State == SourceDeletionState.Purging || (d.State == SourceDeletionState.Deleted && d.PurgeAfter <= utcNow))
            .OrderBy(d => d.Id)
            .Select(d => d.Id)
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<SourcePurgeStep> PurgeStepAsync(int deletionId, int batchSize, DateTime utcNow, CancellationToken ct)
    {
        var deletion = await db.SourceDeletions.SingleAsync(d => d.Id == deletionId, ct).ConfigureAwait(false);
        if (deletion.State is SourceDeletionState.Purged or SourceDeletionState.Restored)
        {
            return new SourcePurgeStep(0, null, true, deletion.RowsPurged, []);
        }

        if (deletion.State == SourceDeletionState.Deleted && utcNow < deletion.PurgeAfter)
        {
            return new SourcePurgeStep(0, null, false, deletion.RowsPurged, []);
        }

        // Межі — з бази на момент стирання: FK не впреться в рядок, якого не було у знімку.
        var snapshot = JsonSerializer.Deserialize<Snapshot>(deletion.SnapshotJson)!;
        var scope = await ResolveScopeAsync(deletion.ObjectKind, deletion.ObjectId, ct).ConfigureAwait(false);
        var parameters = scope is null
            ? new PurgeParameters([], [], [])
            : new PurgeParameters(
                deletion.ObjectKind == SourceDeletionKind.DataSource ? [deletion.ObjectId] : [], scope.EntityIds, scope.StreamIds);
        var streamIds = scope?.StreamIds ?? snapshot.ScopeStreams ?? [];
        var plan = PlanFor(db);

        if (deletion.State == SourceDeletionState.Deleted)
        {
            var counts = await CountAsync(plan, parameters, ct).ConfigureAwait(false);
            deletion.StartPurge(utcNow, counts.Values.Sum());
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var batch = Math.Max(1, batchSize);
        foreach (var step in plan.Steps)
        {
            var sql = step.SetNullColumn is null
                ? $"DELETE TOP (@n) FROM {step.Quoted} WHERE {step.Predicate};"
                : $"UPDATE TOP (@n) {step.Quoted} SET [{step.SetNullColumn}] = NULL WHERE {step.Predicate};";
            var counted = step.SetNullColumn is null;

            // ⛔ Порція і лічильник — одна транзакція через стратегію виконання: службова база має повторювальну стратегію
            // (ApiSqlRetryingExecutionStrategy), і власна BeginTransaction поза нею падає (AC-0, копія live). Лічильник
            // збільшується в SQL, а не через відстежену сутність: повтор порції після збою не подвоїть його в пам'яті.
            var affected = db.Database.CurrentTransaction is null
                ? await db.Database.CreateExecutionStrategy().ExecuteAsync(
                    (sql, counted),
                    async (_, state, innerCt) =>
                    {
                        await using var tx = await db.Database.BeginTransactionAsync(innerCt).ConfigureAwait(false);
                        var n = await RunBatchAsync(deletionId, state.sql, state.counted, parameters, batch, innerCt).ConfigureAwait(false);
                        await tx.CommitAsync(innerCt).ConfigureAwait(false);
                        return n;
                    },
                    null,
                    ct).ConfigureAwait(false)
                : await RunBatchAsync(deletionId, sql, counted, parameters, batch, ct).ConfigureAwait(false);

            if (affected > 0)
            {
                if (counted)
                {
                    // База вже має новий лічильник (RunBatchAsync) — пам'ять наздоганяє її без повторного запису.
                    deletion.AddPurged(affected);
                    db.Entry(deletion).Property(d => d.RowsPurged).OriginalValue = deletion.RowsPurged;
                }

                return new SourcePurgeStep(counted ? affected : 0, step.Table, false, deletion.RowsPurged, []);
            }
        }

        deletion.MarkPurged(utcNow);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new SourcePurgeStep(0, null, true, deletion.RowsPurged, streamIds, deletion.DeletedByUserId);
    }

    /// <summary>Одна порція кроку плану і, якщо рядки стерто, приріст лічильника — у поточній транзакції.</summary>
    private async Task<int> RunBatchAsync(
        int deletionId, string sql, bool counted, PurgeParameters parameters, int batch, CancellationToken ct)
    {
        var affected = await db.Database.ExecuteSqlRawAsync(sql, parameters.ToSql(batch), ct).ConfigureAwait(false);
        if (affected > 0 && counted)
        {
            await db.SourceDeletions.Where(d => d.Id == deletionId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.RowsPurged, d => d.RowsPurged + affected), ct)
                .ConfigureAwait(false);
        }

        return affected;
    }

    /// <summary>Рядки, які зникнуть, за таблицями плану (без кроків «обнулити»).</summary>
    /// <param name="scope">Межі.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyDictionary<string, long>> CountAsync(SourceDeletionScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return await CountAsync(
            PlanFor(db),
            new PurgeParameters(scope.Kind == SourceDeletionKind.DataSource ? [scope.ObjectId] : [], scope.EntityIds, scope.StreamIds),
            ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, long>> CountAsync(SourceDeletionPlan plan, PurgeParameters parameters, CancellationToken ct)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var step in plan.Deletes)
        {
            // Текст — з моделі EF (імена таблиць і колонок), значення — лише параметрами.
            var sql = "SELECT COUNT_BIG(*) AS [Value] FROM " + step.Quoted + " WHERE " + step.Predicate;
            var n = (await db.Database
                .SqlQueryRaw<long>(sql, parameters.ToSql(0))
                .ToListAsync(ct).ConfigureAwait(false)).Single();
            if (n > 0)
            {
                counts[step.Table] = n;
            }
        }

        return counts;
    }

    private static SourceDeletionView ToView(SourceDeletion row, DateTime now)
    {
        var dataSourceId = row.ObjectKind == SourceDeletionKind.DataSource
            ? row.ObjectId
            : JsonSerializer.Deserialize<Snapshot>(row.SnapshotJson)?.DataSourceId;
        return new SourceDeletionView(
            row.Id, row.ObjectKind, row.ObjectId, row.Code, row.Name, row.DeletedAt, row.DeletedByUserId, row.Reason, row.PurgeAfter,
            row.State, row.RowsPurged, row.RowsTotal, row.JobId, dataSourceId, row.CanRestore(now));
    }

    private static BusinessRuleException ParentDeleted(string name)
        => new(
            ErrorCodes.JobStateConflict, $"Спершу відновіть з'єднання чи сутність, під якими «{name}».",
            new Dictionary<string, object?> { ["messageKey"] = SourceDeleteKeys.RestoreParentDeleted, ["name"] = name });

    private static string Hash(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    private sealed record SnapshotItem(int Id, bool Active);

    private sealed record Snapshot(
        int? DataSourceId,
        bool? SourceActive,
        IReadOnlyList<SnapshotItem> Entities,
        IReadOnlyList<SnapshotItem> Streams,
        IReadOnlyList<int> Schedules,
        IReadOnlyList<int> FieldMaps,
        IReadOnlyList<int> EventMaps,
        IReadOnlyList<int>? ScopeEntities,
        IReadOnlyList<int>? ScopeStreams);

    private sealed record PurgeParameters(IReadOnlyList<int> Sources, IReadOnlyList<int> Entities, IReadOnlyList<int> Streams)
    {
        public object[] ToSql(int batch) =>
        [
            new SqlParameter("@d", JsonSerializer.Serialize(Sources)),
            new SqlParameter("@e", JsonSerializer.Serialize(Entities)),
            new SqlParameter("@s", JsonSerializer.Serialize(Streams)),
            new SqlParameter("@n", batch),
        ];
    }
}
