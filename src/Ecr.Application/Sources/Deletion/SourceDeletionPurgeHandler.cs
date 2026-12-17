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
/// щогодинний прохід без запису підбирає всі прострочені й обірвані (стан <c>Purging</c>) — обрив продовжується з місця.
/// </remarks>
public sealed class SourceDeletionPurgeHandler(
    ISourceDeletionStore store,
    IClock clock,
    SourceDeletionPolicy policy,
    ICalcSubjectViewGenerator views,
    IAuditWriter audit)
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

    private async Task<long> PurgeOneAsync(int deletionId, IJobProgress progress, CancellationToken ct)
    {
        long deleted = 0;
        var started = clock.UtcNow;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var step = await store.PurgeStepAsync(deletionId, policy.BatchSize, clock.UtcNow, ct).ConfigureAwait(false);
            deleted += step.Deleted;
            if (step.Done)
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
                return deleted;
            }

            if (step.Deleted == 0 && step.Table is null)
            {
                return deleted; // строк ще не настав
            }

            await progress.ReportAsync(
                0, string.Create(CultureInfo.InvariantCulture, $"deletion {deletionId}: {step.RowsPurged} row(s), {step.Table}"), ct)
                .ConfigureAwait(false);
        }
    }
}
