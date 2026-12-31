// src/Ecr.Infrastructure/Persistence/Deletion/SourceDeletionStore.cs
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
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
                    .Select(s => new { s.Id, s.Code, s.Name, s.DataSourceId, s.SourceEntityId, s.IsActive, s.DeletedAt, s.ScheduleCron, s.MethodologyId, s.ShadowOfId })
                    .SingleOrDefaultAsync(ct).ConfigureAwait(false);
                if (stream is null)
                {
                    return null;
                }

                var version = Hash(
                    $"{stream.Id}|{stream.Code}|{stream.Name}|{stream.DataSourceId}|{stream.SourceEntityId}|{stream.IsActive}|"
                    + $"{stream.DeletedAt:O}|{stream.ScheduleCron}|{stream.MethodologyId}|{stream.ShadowOfId}");
                // ✎ L-рев'ю #1300 LOW: підтвердження — назвою потоку, якщо вона є (людина бачить назву), інакше кодом.
                var name = string.IsNullOrWhiteSpace(stream.Name) ? stream.Code : stream.Name;
                return new SourceDeletionScope(kind, id, stream.Code, name, version, stream.DataSourceId, [], [id], stream.DeletedAt);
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
                        && (d.State == SourceDeletionState.Deleted || d.State == SourceDeletionState.Purging
                            || d.State == SourceDeletionState.PurgeBlocked))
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
        // ⛔ L-рев'ю #1300 LOW: рядок кошика — під UPDLOCK до кінця транзакції (стирання, що стартує зараз, чекає); стан —
        // маркер конкурентності, тож розминутий перехід дає конфлікт, а не два записи.
        var deletion = (await db.SourceDeletions
                .FromSqlRaw("SELECT * FROM [ext].[SourceDeletion] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = @id", new SqlParameter("@id", deletionId))
                .Where(d => d.Id == deletionId) // межа явно (правило 6): рядок за ключем
                .ToListAsync(ct).ConfigureAwait(false))
            .SingleOrDefault();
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
            .ToListAsync(ct).ConfigureAwait(false);
        var now = Now;
        return [.. rows.Select(r => ToView(r, now))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> DueAsync(DateTime utcNow, CancellationToken ct)
        => await db.SourceDeletions.AsNoTracking()
            .Where(d => d.State == SourceDeletionState.Purging
                        || d.State == SourceDeletionState.PurgeBlocked // ✎ #1300 HIGH-1: блок перевіряється щогодини знову
                        || (d.State == SourceDeletionState.Deleted && d.PurgeAfter <= utcNow))
            .OrderBy(d => d.Id)
            .Select(d => d.Id)
            .ToListAsync(ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<SourceDeletionScope?> ScopeOfDeletionAsync(int deletionId, CancellationToken ct)
    {
        var deletion = await db.SourceDeletions.AsNoTracking().Where(d => d.Id == deletionId)
            .Select(d => new { d.ObjectKind, d.ObjectId }).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return deletion is null ? null : await ResolveScopeAsync(deletion.ObjectKind, deletion.ObjectId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> IsTrashedAsync(SourceDeletionKind kind, int id, CancellationToken ct)
        => kind switch
        {
            // Видалення з'єднання позначає DeletedAt і на всіх його сутностях і потоках, сутності — на підлеглих і потоках.
            SourceDeletionKind.DataSource => await db.DataSources.AsNoTracking().AnyAsync(s => s.Id == id && s.DeletedAt != null, ct).ConfigureAwait(false),
            SourceDeletionKind.SourceEntity => await db.SourceEntities.AsNoTracking().AnyAsync(e => e.Id == id && e.DeletedAt != null, ct).ConfigureAwait(false),
            SourceDeletionKind.CalcSubject => await db.CalcSubjects.AsNoTracking().AnyAsync(s => s.Id == id && s.DeletedAt != null, ct).ConfigureAwait(false),
            _ => false,
        };

    /// <inheritdoc />
    public async Task LockBlockersAsync(SourceDeletionScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        // Ті самі документи, що в переліку й у стиранні (SourceDeletionDocuments): мапи + рядки плану з екземпляром таблиці чи
        // документом. UQ_ApprovalState починається з DocumentId — HOLDLOCK тримає діапазон документа: ні новий стан аркуша, ні
        // погодження наявного не пройдуть до кінця транзакції.
        // F424: SUM of the status and not COUNT(*): a count is answered by an index without the status, and an approval, which changes
        // only the status, does not touch that index and did not wait. Read here, the status is locked where it is changed.
        var docs = (await SourceDeletionDocuments.TouchesAsync(db, scope, ct).ConfigureAwait(false))
            .Select(t => t.DocumentId).Distinct().Order().ToList();
        if (docs.Count > 0)
        {
            // Текст — з моделі EF (ім'я таблиці), значення — лише параметрами.
            var lockStates = "SELECT SUM(CAST([Status] AS bigint)) FROM " + SourceDeletionDocuments.Table<ApprovalState>(db)
                             + " WITH (UPDLOCK, HOLDLOCK) WHERE [DocumentId] IN (SELECT CAST([value] AS bigint) FROM OPENJSON(@docs));";
            await db.Database.ExecuteSqlRawAsync(lockStates, [new SqlParameter("@docs", JsonSerializer.Serialize(docs))], ct).ConfigureAwait(false);
        }

        if (scope.StreamIds.Count > 0)
        {
            // Місяці потоків (погодження потоку) і опубліковані скриптові версії методологій (STREAMVALUE).
            var lockStreams = "SELECT SUM(CAST([Status] AS bigint)) FROM " + SourceDeletionDocuments.Table<CalcSubjectPeriod>(db)
                              + " WITH (UPDLOCK, HOLDLOCK) WHERE [CalcSubjectId] IN (SELECT CAST([value] AS int) FROM OPENJSON(@s));"
                              + " SELECT COUNT_BIG(*) FROM " + SourceDeletionDocuments.Table<MethodologyVersion>(db)
                              + " WITH (UPDLOCK, HOLDLOCK) WHERE [Status] = @published;";
            await db.Database.ExecuteSqlRawAsync(
                lockStreams,
                [
                    new SqlParameter("@s", JsonSerializer.Serialize(scope.StreamIds)),
                    new SqlParameter("@published", (int)TemplateVersionStatus.Published),
                ],
                ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<SourcePurgeStep> PurgeStepAsync(
        int deletionId, int batchSize, DateTime utcNow, SourcePurgeGuard guard, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(guard);
        var deletion = await db.SourceDeletions.AsNoTracking().SingleAsync(d => d.Id == deletionId, ct).ConfigureAwait(false);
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
        var parameters = scope is null ? new PurgeParameters([], [], []) : ParametersOf(scope);
        var streamIds = scope?.StreamIds ?? snapshot.ScopeStreams ?? [];
        var batch = Math.Max(1, batchSize);

        // ⛔ Перевірка блоків, початок стирання і порція — ОДНА транзакція через стратегію виконання (службова база має
        // повторювальну стратегію, власна BeginTransaction поза нею падає — AC-0). Блоки — під UPDLOCK/HOLDLOCK
        // (LockBlockersAsync): погодження чи публікація, що прийшли після перевірки, чекають кінця порції (L-рев'ю #1300 HIGH-1).
        var step = db.Database.CurrentTransaction is null
            ? await db.Database.CreateExecutionStrategy().ExecuteAsync(
                0,
                async (_, _, innerCt) =>
                {
                    await using var tx = await db.Database.BeginTransactionAsync(innerCt).ConfigureAwait(false);
                    var result = await StepInTransactionAsync(deletionId, scope, parameters, batch, utcNow, guard, innerCt).ConfigureAwait(false);
                    await tx.CommitAsync(innerCt).ConfigureAwait(false);
                    return result;
                },
                null,
                ct).ConfigureAwait(false)
            : await StepInTransactionAsync(deletionId, scope, parameters, batch, utcNow, guard, ct).ConfigureAwait(false);

        var rows = await db.SourceDeletions.AsNoTracking().Where(d => d.Id == deletionId).Select(d => d.RowsPurged)
            .SingleAsync(ct).ConfigureAwait(false);
        return step with
        {
            RowsPurged = rows,
            StreamIds = step.Done ? streamIds : [],
            DeletedByUserId = deletion.DeletedByUserId,
        };
    }

    private async Task<SourcePurgeStep> StepInTransactionAsync(
        int deletionId, SourceDeletionScope? scope, PurgeParameters parameters, int batch, DateTime utcNow, SourcePurgeGuard guard,
        CancellationToken ct)
    {
        // Стан — у транзакції (повтор стратегії бачить свіжий).
        var current = await db.SourceDeletions.AsNoTracking().Where(d => d.Id == deletionId)
            .Select(d => new { d.State, d.PurgeStartedAt, d.BlockedJson }).SingleAsync(ct).ConfigureAwait(false);
        if (current.State is SourceDeletionState.Purged or SourceDeletionState.Restored)
        {
            return new SourcePurgeStep(0, null, true, 0, []);
        }

        if (scope is not null)
        {
            await LockBlockersAsync(scope, ct).ConfigureAwait(false);
            if (await guard(scope, ct).ConfigureAwait(false) is { } blocker)
            {
                var json = JsonSerializer.Serialize(blocker);
                var changed = current.State != SourceDeletionState.PurgeBlocked || !string.Equals(current.BlockedJson, json, StringComparison.Ordinal);
                if (changed)
                {
                    var from = current.State;
                    await db.SourceDeletions.Where(d => d.Id == deletionId && d.State == from)
                        .ExecuteUpdateAsync(
                            u => u.SetProperty(d => d.State, SourceDeletionState.PurgeBlocked)
                                .SetProperty(d => d.BlockedAt, utcNow)
                                .SetProperty(d => d.BlockedJson, json),
                            ct).ConfigureAwait(false);
                }

                return new SourcePurgeStep(0, null, false, 0, [], Blocked: blocker, BlockedNow: changed);
            }
        }

        var state = current.State;
        if (state == SourceDeletionState.PurgeBlocked)
        {
            // Блок зник (Reopen, зняли публікацію) — повертаємось туди, де зупинились.
            state = current.PurgeStartedAt is null ? SourceDeletionState.Deleted : SourceDeletionState.Purging;
            var back = state;
            await db.SourceDeletions.Where(d => d.Id == deletionId && d.State == SourceDeletionState.PurgeBlocked)
                .ExecuteUpdateAsync(
                    u => u.SetProperty(d => d.State, back).SetProperty(d => d.BlockedAt, (DateTime?)null).SetProperty(d => d.BlockedJson, (string?)null),
                    ct).ConfigureAwait(false);
        }

        var plan = PlanFor(db);
        if (state == SourceDeletionState.Deleted)
        {
            var total = (await CountAsync(plan, parameters, ct).ConfigureAwait(false)).Values.Sum();
            var started = await db.SourceDeletions.Where(d => d.Id == deletionId && d.State == SourceDeletionState.Deleted)
                .ExecuteUpdateAsync(
                    u => u.SetProperty(d => d.State, SourceDeletionState.Purging)
                        .SetProperty(d => d.PurgeStartedAt, utcNow)
                        .SetProperty(d => d.RowsTotal, total),
                    ct).ConfigureAwait(false);
            if (started == 0)
            {
                return new SourcePurgeStep(0, null, false, 0, []); // стан змінив інший (відновлення, друге стирання)
            }
        }

        foreach (var step in plan.Steps)
        {
            var counted = step.SetNullColumn is null;
            var sql = counted
                ? $"DELETE TOP (@n) FROM {step.Quoted} WHERE {step.Predicate};"
                : $"UPDATE TOP (@n) {step.Quoted} SET [{step.SetNullColumn}] = NULL WHERE {step.Predicate};";
            var affected = await db.Database.ExecuteSqlRawAsync(sql, parameters.ToSql(batch), ct).ConfigureAwait(false);
            if (affected > 0)
            {
                if (counted)
                {
                    // Лічильник — у SQL тієї самої транзакції: повтор порції після збою не подвоїть його.
                    await db.SourceDeletions.Where(d => d.Id == deletionId)
                        .ExecuteUpdateAsync(s => s.SetProperty(d => d.RowsPurged, d => d.RowsPurged + affected), ct)
                        .ConfigureAwait(false);
                }

                return new SourcePurgeStep(counted ? affected : 0, step.Table, false, 0, []);
            }
        }

        // ⛔ Умовний перехід Purging → Purged: друге стирання того самого запису (дві задачі) не дасть другої події журналу.
        var finished = await db.SourceDeletions.Where(d => d.Id == deletionId && d.State == SourceDeletionState.Purging)
            .ExecuteUpdateAsync(
                u => u.SetProperty(d => d.State, SourceDeletionState.Purged)
                    .SetProperty(d => d.PurgedAt, utcNow)
                    .SetProperty(d => d.RowsTotal, d => d.RowsTotal > d.RowsPurged ? d.RowsTotal : d.RowsPurged),
                ct).ConfigureAwait(false);
        return new SourcePurgeStep(0, null, true, 0, [], Finished: finished == 1);
    }

    /// <summary>Рядки, які зникнуть, за таблицями плану (без кроків «обнулити»).</summary>
    /// <param name="scope">Межі.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyDictionary<string, long>> CountAsync(SourceDeletionScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return await CountAsync(
            PlanFor(db),
            ParametersOf(scope),
            ct).ConfigureAwait(false);
    }

    /// <summary>Параметри умов плану (<c>@d</c>, <c>@e</c>, <c>@s</c>) для обсягу.</summary>
    /// <param name="scope">Обсяг.</param>
    internal static PurgeParameters ParametersOf(SourceDeletionScope scope)
        => new(scope.Kind == SourceDeletionKind.DataSource ? [scope.ObjectId] : [], scope.EntityIds, scope.StreamIds);

    private async Task<Dictionary<string, long>> CountAsync(SourceDeletionPlan plan, PurgeParameters parameters, CancellationToken ct)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var step in plan.Deletes.Where(s => parameters.CanMatch(s.Predicate)))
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
            row.State, row.RowsPurged, row.RowsTotal, row.JobId, dataSourceId, row.CanRestore(now),
            row.BlockedJson is null ? null : JsonSerializer.Deserialize<SourceDeleteBlocker>(row.BlockedJson), row.BlockedAt);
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

    internal sealed record PurgeParameters(IReadOnlyList<int> Sources, IReadOnlyList<int> Entities, IReadOnlyList<int> Streams)
    {
        /// <summary>
        /// Чи умова плану може збігтися хоч з одним рядком (fx-delayed-job-overflow, тестер b85: перегляд наслідків ПОРОЖНЬОГО
        /// з'єднання — 6,4 с). Умови плану — лише <c>IN</c>/<c>EXISTS</c>/<c>OR</c> над <c>OPENJSON(@d|@e|@s)</c>, без
        /// заперечень, тож якщо всі масиви, які умова згадує, порожні, вона хибна — запит до таблиці (часто великої, через
        /// вкладені підзапити) не потрібен. Порожнє з'єднання рахує лише таблиці під <c>@d</c>, а не всі таблиці плану.
        /// </summary>
        /// <param name="predicate">Умова кроку плану.</param>
        public bool CanMatch(string predicate)
        {
            ArgumentNullException.ThrowIfNull(predicate);
            return (Sources.Count > 0 && predicate.Contains("@d", StringComparison.Ordinal))
                   || (Entities.Count > 0 && predicate.Contains("@e", StringComparison.Ordinal))
                   || (Streams.Count > 0 && predicate.Contains("@s", StringComparison.Ordinal));
        }

        public object[] ToSql(int batch) =>
        [
            new SqlParameter("@d", JsonSerializer.Serialize(Sources)),
            new SqlParameter("@e", JsonSerializer.Serialize(Entities)),
            new SqlParameter("@s", JsonSerializer.Serialize(Streams)),
            new SqlParameter("@n", batch),
        ];
    }
}
