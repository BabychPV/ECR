// src/Ecr.Application/Sources/Deletion/SourceDeleteHandler.cs
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Errors;

namespace Ecr.Application.Sources.Deletion;

/// <summary>
/// ✎ integ-source-delete-cascade (людина 17.12: «всі хто їх використовував мають бути зібрані в список і показані користувачу
/// до видалення»; квіз — «Кошик 30 днів + блок», підтвердження назвою): видалення з'єднання, сутності збору й потоку.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Порядок: права → назва точно (з регістром) і причина (422) → <c>If-Match</c> (422 без нього, 409 чужий) → замок синку
/// джерела → ОДНА транзакція: замки блоків (<see cref="ISourceDeletionStore.LockBlockersAsync"/>) → перегляд наслідків
/// (усі збирачі) → хеш той самий, що бачила людина (409 <c>deleteImpactChanged</c>) → блок (погоджене, архів,
/// <c>STREAMVALUE</c>: 409 з переліком) → «зайнято» (409 <c>deleteBusy</c>) → м'яке видалення, журнал безпеки, задача
/// стирання з затримкою утримання. Розклади знімаються з планувальника ПІСЛЯ коміту (як у вимкненні сутності).
/// </para>
/// <para>
/// ⚠ Права: з'єднання й сутність — <c>Integration.Manage</c>; потік — ще й <c>Calculation.ManageSourceBinding</c> (те саме, що
/// змінює потік: «видалення потоку — Integration.Manage + Calculation.Manage» у картці; окремого <c>Calculation.Manage</c> у
/// каталозі прав немає). З'єднання чи сутність, що тягнуть за собою потоки, — теж обидва права.
/// </para>
/// <para>
/// ⚠ Значення документів не чіпаються: мапи вимикаються, а не стираються до кінця утримання, тож згортка не дає <c>Clear</c>.
/// </para>
/// </remarks>
public sealed class SourceDeleteHandler(
    ISourceDeletionStore store,
    IEnumerable<ISourceDeleteImpactProvider> providers,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IAuditWriter audit,
    IClock clock,
    IBackgroundJobScheduler jobs,
    SourceDeletionPolicy policy,
    ICalcSubjectSourceLock sourceLock,
    ISourceDeletionScheduling scheduling)
{
    /// <summary>Право на з'єднання й сутності.</summary>
    public const string Permission = "Integration.Manage";

    /// <summary>Друге право для потоків (і для з'єднань/сутностей, що тягнуть потоки).</summary>
    public const string StreamPermission = "Calculation.ManageSourceBinding";

    /// <summary>Найменша затримка задачі стирання: вона не стартує раніше за фіксацію транзакції видалення.</summary>
    public static readonly TimeSpan MinimumPurgeDelay = TimeSpan.FromMinutes(1);

    /// <summary>Ціль задачі стирання.</summary>
    /// <param name="deletionId">Запис кошика.</param>
    public static string TargetKey(int deletionId) => string.Create(CultureInfo.InvariantCulture, $"source-deletion:{deletionId}");

    /// <summary>Попередній перегляд: що зникне, що заважає, що зараз іде.</summary>
    /// <param name="kind">Вид об'єкта.</param>
    /// <param name="id">Об'єкт.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="AccessDeniedException">Немає права.</exception>
    /// <exception cref="NotFoundException">Об'єкта немає або він уже в кошику.</exception>
    public async Task<SourceDeleteImpactDto> PreviewAsync(SourceDeletionKind kind, int id, CancellationToken ct)
    {
        await RequireAsync(kind, ct).ConfigureAwait(false);
        var scope = await ScopeAsync(kind, id, ct).ConfigureAwait(false);
        if (scope.DeletedAt is not null)
        {
            throw Deleted(kind, id);
        }

        await RequireStreamsAsync(scope, ct).ConfigureAwait(false);
        return await ImpactAsync(scope, ct).ConfigureAwait(false);
    }

    /// <summary>М'яке видалення: сховати, вимкнути збір, поставити стирання після утримання.</summary>
    /// <param name="kind">Вид об'єкта.</param>
    /// <param name="id">Об'єкт.</param>
    /// <param name="ifMatch">Версія з перегляду.</param>
    /// <param name="request">Назва, причина, хеш наслідків.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Запис кошика й задача стирання (202).</returns>
    public async Task<SourceDeleteAccepted> DeleteAsync(
        SourceDeletionKind kind, int id, string? ifMatch, SourceDeleteRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var profile = await RequireAsync(kind, ct).ConfigureAwait(false);
        var userId = profile.UserId;
        var scope = await ScopeAsync(kind, id, ct).ConfigureAwait(false);

        // Повтор того самого видалення (подвійний клік, повтор запиту) — 202 з тим самим записом і задачею.
        if (scope.DeletedAt is not null)
        {
            var live = await store.FindLiveAsync(kind, id, ct).ConfigureAwait(false) ?? throw Deleted(kind, id);
            return new SourceDeleteAccepted(live.Id, live.JobId ?? string.Empty, live.PurgeAfter);
        }

        await RequireStreamsAsync(scope, ct).ConfigureAwait(false);

        if (!string.Equals(request.ConfirmName, scope.Name, StringComparison.Ordinal))
        {
            throw Invalid(SourceDeleteKeys.NameMismatch, $"Набрана назва не збігається з «{scope.Name}».", ("name", scope.Name));
        }

        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length == 0 || reason.Length > SourceDeletion.MaxReasonLength)
        {
            throw Invalid(
                SourceDeleteKeys.ReasonRequired, "Причина видалення обов'язкова (до 500 символів).",
                ("maxLength", SourceDeletion.MaxReasonLength.ToString(CultureInfo.InvariantCulture)));
        }

        var expected = ListCollectionSchedulesHandler.NormalizeETag(ifMatch);
        if (expected is null || string.IsNullOrWhiteSpace(request.ImpactHash))
        {
            throw Invalid(SourceDeleteKeys.IfMatchRequired, "Видалення має нести If-Match (версію) і хеш наслідків з перегляду.");
        }

        if (!string.Equals(expected, scope.Version, StringComparison.Ordinal))
        {
            throw Conflict(SourceDeleteKeys.Changed, $"«{scope.Name}» змінили після перегляду.", [], ("version", scope.Version));
        }

        // ⛔ Той самий замок, що й синк потоків джерела між інстансами: синк, що стартує зараз, або чекає кінця видалення,
        // або видалення відмовляє «зайнято» — недописаних рядків-сиріт немає.
        await using var held = scope.DataSourceId is { } sourceId
            ? await sourceLock.TryEnterAsync(sourceId, ct).ConfigureAwait(false)
              ?? throw Conflict(SourceDeleteKeys.Busy, $"Джерело «{scope.Name}» зараз синхронізує інший інстанс.", [])
            : null;

        var now = clock.UtcNow;
        var purgeAfter = now.AddDays(policy.RetentionDays);
        var accepted = default(SourceDeleteAccepted);
        var unschedule = scope;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            // ⛔ L-рев'ю #1300 HIGH-2: перелік наслідків і блоки — ВСЕРЕДИНІ транзакції видалення, під UPDLOCK/HOLDLOCK на стани
            // аркушів, місяці потоків і опубліковані версії (ті самі рядки, що змінюють погодження, подання й публікація): між
            // переглядом і записом погодження не проскочить, а хеш звіряється саме з тим, що буде записано.
            await store.LockBlockersAsync(scope, innerCt).ConfigureAwait(false);
            var fresh = await ScopeAsync(kind, id, innerCt).ConfigureAwait(false);
            if (fresh.DeletedAt is not null || !string.Equals(fresh.Version, scope.Version, StringComparison.Ordinal))
            {
                throw Conflict(SourceDeleteKeys.Changed, $"«{scope.Name}» змінили після перегляду.", [], ("version", fresh.Version));
            }

            var impact = await ImpactAsync(fresh, innerCt).ConfigureAwait(false);
            if (!string.Equals(impact.ImpactHash, request.ImpactHash, StringComparison.Ordinal))
            {
                throw Conflict(
                    SourceDeleteKeys.ImpactChanged, "Перелік наслідків змінився після перегляду — перегляньте його знову.", [],
                    ("impactHash", impact.ImpactHash));
            }

            if (impact.Blockers.Count > 0)
            {
                var blocker = impact.Blockers[0];
                throw Conflict(blocker.Key, $"Видалити «{scope.Name}» не можна: {blocker.Key}.", blocker.Items);
            }

            if (impact.Running.Count > 0)
            {
                throw Conflict(SourceDeleteKeys.Busy, $"Для «{scope.Name}» зараз іде збір, синк чи розрахунок.", impact.Running);
            }

            var impactJson = JsonSerializer.Serialize(new { impact.Counts, impact.Groups });
            var deletionId = await store.SoftDeleteAsync(
                fresh, new SourceSoftDelete(userId, reason, impact.ImpactHash, impactJson, now, purgeAfter), innerCt).ConfigureAwait(false);

            // ⛔ Журнал — у тій самій транзакції: видалення без сліду неможливе.
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now, SourceDeleteKeys.DeletedEvent, TargetUserId: null, TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        deletionId,
                        kind = fresh.Kind.ToString(),
                        id = fresh.ObjectId,
                        code = fresh.Code,
                        name = fresh.Name,
                        reason,
                        impactHash = impact.ImpactHash,
                        purgeAfter,
                        entities = fresh.EntityIds,
                        streams = fresh.StreamIds,
                        counts = impact.Counts,
                    }),
                    userId, currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            // Черга в базі приєднується до транзакції: відкат видалення відкочує й задачу. Затримка — строк утримання.
            // ⛔ Не менше MinimumPurgeDelay: з нульовою затримкою задача стартувала ДО коміту цієї транзакції й падала на
            // PK_JobProgress (AC-0, копія live, Sources:DeleteRetentionDays = 0).
            var delay = TimeSpan.FromDays(policy.RetentionDays);
            var jobId = await jobs.EnqueueCoalescedDelayedAsync<ISourceDeletionPurgeJob>(
                TargetKey(deletionId), new SourceDeletionPurgeRequest(deletionId), delay < MinimumPurgeDelay ? MinimumPurgeDelay : delay, innerCt, userId)
                .ConfigureAwait(false);
            await store.SetJobAsync(deletionId, jobId, innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            accepted = new SourceDeleteAccepted(deletionId, jobId, purgeAfter);
            unschedule = fresh;
        }, ct).ConfigureAwait(false);

        await scheduling.UnscheduleAsync(unschedule.EntityIds, unschedule.StreamIds, ct).ConfigureAwait(false);
        return accepted!;
    }

    /// <summary>Відновлення в межах утримання.</summary>
    /// <param name="kind">Вид об'єкта.</param>
    /// <param name="id">Об'єкт.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Рядок кошика у стані «відновлено».</returns>
    public async Task<SourceDeletionView> RestoreAsync(SourceDeletionKind kind, int id, CancellationToken ct)
    {
        var profile = await RequireAsync(kind, ct).ConfigureAwait(false);

        // ⛔ L-рев'ю #1300 MED-5: відновлення з'єднання чи сутності повертає й потоки — те саме друге право, що й видалення.
        if (await store.ResolveScopeAsync(kind, id, ct).ConfigureAwait(false) is { } restoring)
        {
            await RequireStreamsAsync(restoring, ct).ConfigureAwait(false);
        }

        var live = await store.FindLiveAsync(kind, id, ct).ConfigureAwait(false)
                   ?? throw new NotFoundException(
                       ErrorCodes.SourceEntityNotFound, $"Object {kind} {id} is not in the trash.",
                       new Dictionary<string, object?> { ["messageKey"] = SourceDeleteKeys.NotFound, ["id"] = id.ToString(CultureInfo.InvariantCulture) });
        var now = clock.UtcNow;
        if (!live.CanRestore && !(live.State == SourceDeletionState.Deleted && now < live.PurgeAfter))
        {
            throw Conflict(SourceDeleteKeys.RestoreExpired, $"«{live.Name}» уже стирається — відновити не можна.", []);
        }

        SourceRestored? restored = null;
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            restored = await store.RestoreAsync(live.Id, profile.UserId, now, innerCt).ConfigureAwait(false)
                       ?? throw Conflict(SourceDeleteKeys.RestoreExpired, $"«{live.Name}» уже стирається — відновити не можна.", []);
            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now, SourceDeleteKeys.RestoredEvent, TargetUserId: null, TargetRoleId: null,
                    JsonSerializer.Serialize(new { deletionId = live.Id, kind = kind.ToString(), id, code = live.Code, name = live.Name }),
                    profile.UserId, currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);
            await jobs.CancelQueuedAsync<ISourceDeletionPurgeJob>(TargetKey(live.Id), null, innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        await scheduling.RescheduleAsync(restored!.EntityIds, restored.StreamIds, ct).ConfigureAwait(false);
        return live with { State = SourceDeletionState.Restored, CanRestore = false };
    }

    /// <summary>Кошик: видалені, що стираються, і стерті/відновлені нещодавно.</summary>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<SourceDeletionView>> ListAsync(CancellationToken ct)
    {
        await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        var now = clock.UtcNow;
        return [.. (await store.ListAsync(ct).ConfigureAwait(false))
            .Select(v => v with { CanRestore = v.State == SourceDeletionState.Deleted && now < v.PurgeAfter })];
    }

    /// <summary>Хеш наслідків: групи (вид, кількість, пункти), лічильники, причини відмови. «Що йде» — ні: воно мінливе.</summary>
    /// <param name="impact">Перегляд.</param>
    public static string HashOf(SourceDeleteImpactBuilder impact)
    {
        ArgumentNullException.ThrowIfNull(impact);
        var canonical = JsonSerializer.Serialize(new
        {
            kind = impact.Scope.Kind,
            id = impact.Scope.ObjectId,
            entities = impact.Scope.EntityIds.Order(),
            streams = impact.Scope.StreamIds.Order(),
            groups = impact.Groups.OrderBy(g => g.Kind, StringComparer.Ordinal)
                .Select(g => new { g.Kind, g.Count, items = g.Items.Select(i => $"{i.Code}|{i.Status}|{i.Detail}") }),
            counts = impact.Counts,
            blockers = impact.Blockers.Select(b => new { b.Key, items = b.Items.Select(i => $"{i.Code}|{i.Status}|{i.Detail}") }),
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private async Task<SourceDeleteImpactDto> ImpactAsync(SourceDeletionScope scope, CancellationToken ct)
    {
        var builder = new SourceDeleteImpactBuilder(scope);
        foreach (var provider in providers)
        {
            await provider.ContributeAsync(builder, ct).ConfigureAwait(false);
        }

        return new SourceDeleteImpactDto(
            scope.Kind, scope.ObjectId, scope.Code, scope.Name, scope.Version, HashOf(builder),
            builder.Blockers.Count > 0 ? builder.Blockers[0].Key : null,
            [.. builder.Blockers], [.. builder.Groups], new Dictionary<string, long>(builder.Counts, StringComparer.Ordinal),
            [.. builder.Running], policy.RetentionDays);
    }

    private async Task<AccessProfile> RequireAsync(SourceDeletionKind kind, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, Permission, ct).ConfigureAwait(false);
        if (kind == SourceDeletionKind.CalcSubject)
        {
            await PermissionCheck.RequireAsync(access, currentUser, StreamPermission, ct).ConfigureAwait(false);
        }

        return profile;
    }

    /// <summary>З'єднання чи сутність, що тягнуть за собою потоки, — теж право на потоки.</summary>
    private async Task RequireStreamsAsync(SourceDeletionScope scope, CancellationToken ct)
    {
        if (scope.Kind != SourceDeletionKind.CalcSubject && scope.StreamIds.Count > 0)
        {
            await PermissionCheck.RequireAsync(access, currentUser, StreamPermission, ct).ConfigureAwait(false);
        }
    }

    private async Task<SourceDeletionScope> ScopeAsync(SourceDeletionKind kind, int id, CancellationToken ct)
        => await store.ResolveScopeAsync(kind, id, ct).ConfigureAwait(false)
           ?? throw new NotFoundException(
               ErrorCodes.SourceEntityNotFound, $"Object {kind} {id} does not exist.",
               new Dictionary<string, object?> { ["messageKey"] = SourceDeleteKeys.NotFound, ["id"] = id.ToString(CultureInfo.InvariantCulture) });

    private static NotFoundException Deleted(SourceDeletionKind kind, int id)
        => new(
            ErrorCodes.SourceEntityNotFound, $"Об'єкт {kind} {id} уже видалено (у кошику).",
            new Dictionary<string, object?>
            {
                ["messageKey"] = SourceDeleteKeys.AlreadyDeleted,
                ["id"] = id.ToString(CultureInfo.InvariantCulture),
                ["deleted"] = true,
            });

    private static BusinessRuleException Invalid(string key, string message, params (string Key, string Value)[] extra)
    {
        var details = new Dictionary<string, object?> { ["messageKey"] = key };
        foreach (var (k, v) in extra)
        {
            details[k] = v;
        }

        return new BusinessRuleException(ErrorCodes.RequestInvalid, message, details);
    }

    private static BusinessRuleException Conflict(
        string key, string message, IReadOnlyList<SourceDeleteImpactItem> items, params (string Key, string Value)[] extra)
    {
        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = key,
            ["items"] = items,
            ["list"] = string.Join(", ", items.Take(20).Select(i => i.Detail is null ? i.Code : $"{i.Code} ({i.Detail})")),
        };
        foreach (var (k, v) in extra)
        {
            details[k] = v;
        }

        return new BusinessRuleException(ErrorCodes.JobStateConflict, message, details);
    }
}

/// <summary>Розклади об'єктів кошика: зняти з планувальника при видаленні, повернути при відновленні.</summary>
public interface ISourceDeletionScheduling
{
    /// <summary>Знімає розклади збору сутностей і синку потоків з планувальника.</summary>
    /// <param name="entityIds">Сутності.</param>
    /// <param name="streamIds">Потоки.</param>
    /// <param name="ct">Скасування.</param>
    public Task UnscheduleAsync(IReadOnlyList<int> entityIds, IReadOnlyList<int> streamIds, CancellationToken ct);

    /// <summary>Повертає розклади відновлених сутностей і потоків (вимкнені лишаються знятими).</summary>
    /// <param name="entityIds">Сутності.</param>
    /// <param name="streamIds">Потоки.</param>
    /// <param name="ct">Скасування.</param>
    public Task RescheduleAsync(IReadOnlyList<int> entityIds, IReadOnlyList<int> streamIds, CancellationToken ct);
}

/// <summary>
/// Розклади кошика через ті самі механізми, що вмикання/вимкнення сутності (<see cref="SetSourceEntityActiveHandler"/>):
/// збір — <see cref="CollectionScheduleApplier"/>, синк потоку — за його cron.
/// </summary>
public sealed class SourceDeletionScheduling(
    IBackgroundJobScheduler scheduler,
    ICollectionScheduleStore schedules,
    CollectionScheduleApplier applier,
    ICalcSubjectSyncStore streams) : ISourceDeletionScheduling
{
    /// <inheritdoc />
    public async Task UnscheduleAsync(IReadOnlyList<int> entityIds, IReadOnlyList<int> streamIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entityIds);
        ArgumentNullException.ThrowIfNull(streamIds);
        foreach (var entityId in entityIds)
        {
            await scheduler.UnscheduleAsync<ICollectionJob>(CollectionScheduleApplier.PayloadOf(entityId), ct).ConfigureAwait(false);
        }

        foreach (var streamId in streamIds)
        {
            await scheduler.UnscheduleAsync<Calculations.Subjects.ICalcSubjectSyncJob>(new Calculations.Subjects.CalcSubjectSyncRequest(streamId), ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task RescheduleAsync(IReadOnlyList<int> entityIds, IReadOnlyList<int> streamIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entityIds);
        ArgumentNullException.ThrowIfNull(streamIds);
        foreach (var entityId in entityIds)
        {
            if ((await schedules.FindSourceEntityAsync(entityId, ct).ConfigureAwait(false))?.ScheduleId is { } scheduleId
                && await schedules.FindAsync(scheduleId, ct).ConfigureAwait(false) is { } scheduled)
            {
                await applier.ApplyAsync(scheduled.Schedule, ct).ConfigureAwait(false);
            }
        }

        if (streamIds.Count == 0)
        {
            return;
        }

        var wanted = streamIds.ToHashSet();
        foreach (var (subjectId, cron) in await streams.ListScheduledAsync(ct).ConfigureAwait(false))
        {
            if (wanted.Contains(subjectId) && scheduler.IsValidCron(cron, out _))
            {
                await scheduler.ScheduleAsync<Calculations.Subjects.ICalcSubjectSyncJob>(cron, new Calculations.Subjects.CalcSubjectSyncRequest(subjectId), ct).ConfigureAwait(false);
            }
        }
    }
}
