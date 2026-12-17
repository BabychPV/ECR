// src/Ecr.Application/Sources/Deletion/SourceDeletionPurgeHandler.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;

namespace Ecr.Application.Sources.Deletion;

/// <summary>
/// ✎ integ-source-delete-cascade: стирання з кошика після утримання — порціями (<see cref="SourceDeletionPolicy.BatchSize"/>
/// рядків, кожна порція своя транзакція), від залежних до батьків. Наприкінці — перегенерація <c>rpt</c>-вʼюх (вʼюхи стертих
/// потоків прибирає процедура), подія журналу безпеки.
/// </summary>
/// <remarks>
/// Задача з конкретним записом (поставлена видаленням із затримкою утримання) стирає лише його, і лише коли настав строк;
/// щогодинний прохід без запису підбирає всі прострочені, обірвані (стан <c>Purging</c>) і зупинені блоком
/// (<c>PurgeBlocked</c>) — обрив продовжується з місця, зниклий блок відпускає стирання.
/// </remarks>
public sealed class SourceDeletionPurgeHandler(
    ISourceDeletionStore store,
    IClock clock,
    SourceDeletionPolicy policy,
    ICalcSubjectViewGenerator views,
    IAuditWriter audit,
    IEnumerable<ISourceDeleteImpactProvider> providers,
    ICalcSubjectSourceLock sourceLock)
{
    /// <summary>Стирає один запис або всі прострочені.</summary>
    /// <param name="request">Запис; <c>null</c> — щогодинний прохід.</param>
    /// <param name="progress">Поступ задачі.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Стерто рядків.</returns>
    public async Task<long> RunAsync(SourceDeletionPurgeRequest? request, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var due = await store.DueAsync(clock.UtcNow, ct).ConfigureAwait(false);
        var targets = request?.DeletionId is { } one ? due.Where(id => id == one).ToList() : [.. due];
        long total = 0;
        foreach (var deletionId in targets)
        {
            total += await PurgeOneAsync(deletionId, progress, ct).ConfigureAwait(false);
        }

        await progress.ReportAsync(
            100, string.Create(CultureInfo.InvariantCulture, $"purged {targets.Count} deletion(s), {total} row(s)"), ct).ConfigureAwait(false);
        return total;
    }

    /// <summary>
    /// ✎ L-рев'ю #1300 HIGH-1: та сама перевірка блоків, що й при видаленні (збирачі <see cref="ISourceDeleteBlockerProvider"/>),
    /// — сховище кличе її в транзакції кожної порції, під замками блоків.
    /// </summary>
    /// <param name="scope">Обсяг.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Перша причина або <c>null</c>.</returns>
    public async Task<SourceDeleteBlocker?> GuardAsync(SourceDeletionScope scope, CancellationToken ct)
    {
        var builder = new SourceDeleteImpactBuilder(scope);
        foreach (var provider in providers.OfType<ISourceDeleteBlockerProvider>())
        {
            await provider.ContributeAsync(builder, ct).ConfigureAwait(false);
        }

        return builder.Blockers.Count == 0 ? null : builder.Blockers[0];
    }

    private async Task<long> PurgeOneAsync(int deletionId, IJobProgress progress, CancellationToken ct)
    {
        // ⛔ L-рев'ю #1300 MED-4: стирання бере той самий замок синку джерела, що й видалення та синк потоків, і не йде, доки
        // збирається, синхронізується чи рахується щось з обсягу — наступний прохід спробує знову.
        var scope = await store.ScopeOfDeletionAsync(deletionId, ct).ConfigureAwait(false);
        await using var held = scope?.DataSourceId is { } sourceId
            ? await sourceLock.TryEnterAsync(sourceId, ct).ConfigureAwait(false)
            : (IAsyncDisposable)NoLock.Instance;
        if (held is null)
        {
            await progress.ReportAsync(0, string.Create(CultureInfo.InvariantCulture, $"deletion {deletionId}: source busy, next pass"), ct)
                .ConfigureAwait(false);
            return 0;
        }

        if (scope is not null)
        {
            var busy = new SourceDeleteImpactBuilder(scope);
            foreach (var provider in providers.OfType<ISourceDeleteBusyProvider>())
            {
                await provider.ContributeAsync(busy, ct).ConfigureAwait(false);
            }

            if (busy.Running.Count > 0)
            {
                await progress.ReportAsync(
                    0, string.Create(CultureInfo.InvariantCulture, $"deletion {deletionId}: {busy.Running[0].Code} is running, next pass"), ct)
                    .ConfigureAwait(false);
                return 0;
            }
        }

        long deleted = 0;
        var started = clock.UtcNow;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var step = await store.PurgeStepAsync(deletionId, policy.BatchSize, clock.UtcNow, GuardAsync, ct).ConfigureAwait(false);
            deleted += step.Deleted;
            if (step.Blocked is { } blocker)
            {
                // Подія — лише коли стирання зупинилось саме зараз (або причина змінилась): щогодинна перевірка не множить журнал.
                if (step.BlockedNow)
                {
                    await audit.WriteSecurityEventAsync(
                        new SecurityEventRecord(
                            clock.UtcNow, SourceDeleteKeys.PurgeBlockedEvent, TargetUserId: null, TargetRoleId: null,
                            JsonSerializer.Serialize(new { deletionId, reason = blocker.Key, items = blocker.Items, rows = step.RowsPurged }),
                            step.DeletedByUserId, CorrelationId: null),
                        ct).ConfigureAwait(false);
                }

                return deleted;
            }

            if (step.Done)
            {
                // ⛔ Подія й перегенерація — лише на переході «стирається → стерто»: друге стирання вже стертого — без другої події.
                if (step.Finished)
                {
                    if (step.StreamIds.Count > 0)
                    {
                        // Вʼюхи rpt.cs_<код> стертих потоків прибирає та сама процедура, що їх створює (DDL — лише EXECUTE AS OWNER).
                        await views.GenerateAsync(null, ct).ConfigureAwait(false);
                    }

                    await audit.WriteSecurityEventAsync(
                        new SecurityEventRecord(
                            clock.UtcNow, SourceDeleteKeys.PurgedEvent, TargetUserId: null, TargetRoleId: null,
                            JsonSerializer.Serialize(new
                            {
                                deletionId,
                                rows = step.RowsPurged,
                                seconds = (int)(clock.UtcNow - started).TotalSeconds,
                                streams = step.StreamIds,
                            }),
                            step.DeletedByUserId, CorrelationId: null),
                        ct).ConfigureAwait(false);
                }

                return deleted;
            }

            if (step.Deleted == 0 && step.Table is null)
            {
                return deleted; // строк ще не настав або стан змінив інший
            }

            await progress.ReportAsync(
                0, string.Create(CultureInfo.InvariantCulture, $"deletion {deletionId}: {step.RowsPurged} row(s), {step.Table}"), ct)
                .ConfigureAwait(false);
        }
    }

    private sealed class NoLock : IAsyncDisposable
    {
        public static readonly NoLock Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
