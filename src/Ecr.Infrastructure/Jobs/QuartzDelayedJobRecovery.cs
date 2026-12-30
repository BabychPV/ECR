// src/Ecr.Infrastructure/Jobs/QuartzDelayedJobRecovery.cs
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ D-582: на старті процесу ставить знову відкладені постановки Quartz (<see cref="QuartzDelayedJobStore"/>), які процес,
/// що зник, не встиг запустити: автоперерахунок після правки (<c>-auto</c>), ланки джерел, залежні періоди.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ ПІСЛЯ прибирання покинутих задач (<c>StartupSequence</c>, крок 5): саме воно закриває рядок-дзеркало <c>Queued</c>
/// процесу, що зник, і тим відрізняє його постановку від живої постановки сусіднього інстанса.
/// </para>
/// <para>
/// ⚠ Постановка — тим самим шляхом, що й до перезапуску (<see cref="IBackgroundJobScheduler.EnqueueCoalescedDelayedAsync{TJob}"/>
/// на ту саму ціль, решта вікна; минуле — за кілька секунд): злиття з будь-якою новою постановкою на ціль іде тими самими правилами
/// (<see cref="QuartzRecalculationMerge"/>), що й у пам'яті.
/// </para>
/// </remarks>
public static partial class QuartzDelayedJobRecovery
{
    /// <summary>Lock that lets one instance at a time do it: two that start together would queue the same rows.</summary>
    internal const string LockName = "Ecr.DelayedJobRecovery";

    /// <summary>
    /// F347: a job that is overdue waits this long too. One that is queued without a delay gets no row of its own, and Quartz runs nothing before the start
    /// is over: a later step that throws would take it along.
    /// </summary>
    private static readonly TimeSpan ShortestDelay = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Ставить знову осиротілі постановки. F347: a row goes only when the job it became has a row of its own, which stays until that job starts. Whatever
    /// fails before that, the row is there for the next time: at worst a job runs twice, it is never lost. While the first one waits there is no second:
    /// the target is the same, and the queue merges them.
    /// </summary>
    /// <param name="store">Сховище сліду.</param>
    /// <param name="scheduler">Планувальник цього процесу.</param>
    /// <param name="clock">Годинник застосунку.</param>
    /// <param name="logger">Журнал; <c>null</c> — без журналу.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки постановок відновлено.</returns>
    /// <exception cref="Exception">A row could not be queued or deleted: it stays stored, and the caller tries again later. The same when another instance is at it.</exception>
    public static async Task<int> RecoverAsync(
        QuartzDelayedJobStore store, IBackgroundJobScheduler scheduler, IClock clock, ILogger? logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(clock);

        await using var one = await SqlDistributedLock.TryAcquireAsync(store.ConnectionString, LockName, ct).ConfigureAwait(false)
            ?? throw new TimeoutException("Another instance queues the delayed jobs again at this moment.");

        var recovered = 0;
        Exception? failure = null;
        foreach (var row in await store.OrphansAsync(ct).ConfigureAwait(false))
        {
            var target = TargetOf(row.JobId);
            var type = JobTypeOf(row.JobCode);
            if (target is null || type is null)
            {
                if (logger is not null)
                {
                    LogUnrecoverable(logger, row.JobId, row.JobCode);
                }

                continue;
            }

            string jobId;
            try
            {
                var delay = row.DueAt - clock.UtcNow;
                using var payload = JsonDocument.Parse(type == typeof(ISourceEventSyncJob) ? WithoutConfirmedRemoval(row.Payload) : row.Payload);
                var enqueue = EnqueueMethod.MakeGenericMethod(type);
                var task = (Task<string>)enqueue.Invoke(
                    scheduler,
                    [target, payload.RootElement.Clone(), delay > ShortestDelay ? delay : ShortestDelay, ct, row.CreatedByUserId])!;
                jobId = await task.ConfigureAwait(false);
                recovered++;
                if (logger is not null)
                {
                    LogRecovered(logger, row.JobId, jobId);
                }
            }
#pragma warning disable CA1031 // Один невдалий рядок не зупиняє решти: він лишається в таблиці.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                if (logger is not null)
                {
                    LogRecoverFailed(logger, row.JobId, ex);
                }

                store.Forget();
                failure ??= ex;
                if (MaterializeCollectedDataJob.IsDatabaseAway(ex))
                {
                    break; // the others would only wait for the same database
                }

                continue;
            }

            if (!await store.ReplaceAsync(row.JobId, jobId, ct).ConfigureAwait(false))
            {
                // It joined a job that has no row, or one that runs and may have read the data before: neither outlives this process.
                failure ??= new InvalidOperationException($"The delayed job {row.JobId} joined {jobId}, which is not stored; its row stays until the next attempt.");
            }
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }

        return recovered;
    }

    /// <summary>
    /// A person has confirmed the removal of the rows seen then. The job may have run already, and by now other rows may be gone from the source: the
    /// second run asks again.
    /// </summary>
    /// <param name="payload">Payload of the stored job.</param>
    private static string WithoutConfirmedRemoval(string payload)
    {
        if (JsonNode.Parse(payload, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) is not JsonObject request)
        {
            return payload;
        }

        request.Remove(nameof(SourceEventSyncRequest.ConfirmRemoval));
        request.Remove(nameof(SourceEventSyncRequest.ConfirmedRemovals));
        return request.ToJsonString();
    }

    /// <summary>Ціль із ключа задачі <c>Тип~ціль~GUID</c>; <c>null</c> — ключ без цілі.</summary>
    /// <param name="jobId">Ключ задачі.</param>
    internal static string? TargetOf(string jobId)
    {
        if (QuartzJobScheduler.TargetPrefixOfJobId(jobId) is not { } prefix)
        {
            return null;
        }

        var first = prefix.IndexOf('~', StringComparison.Ordinal);
        return first > 0 && prefix.Length - first > 2 ? prefix[(first + 1)..^1] : null;
    }

    /// <summary>Тип задачі за кодом (повне ім'я маркера); <c>null</c> — невідомий.</summary>
    /// <param name="jobCode">Код.</param>
    internal static Type? JobTypeOf(string jobCode)
        => AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic)
            .Select(a => a.GetType(jobCode, throwOnError: false))
            .FirstOrDefault(t => t is not null && typeof(IBackgroundJob).IsAssignableFrom(t));

    private static readonly MethodInfo EnqueueMethod = typeof(IBackgroundJobScheduler)
        .GetMethod(nameof(IBackgroundJobScheduler.EnqueueCoalescedDelayedAsync))!;

    [LoggerMessage(Level = LogLevel.Information, Message = "Delayed enqueue {JobId}, lost by a restart, re-enqueued as {NewJobId}.")]
    private static partial void LogRecovered(ILogger logger, string jobId, string newJobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delayed enqueue {JobId} ({JobCode}) not recovered: this version does not know the job, or its key has no target. Its row stays.")]
    private static partial void LogUnrecoverable(ILogger logger, string jobId, string jobCode);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not re-enqueue delayed enqueue {JobId}. Its row stays, and the service tries again.")]
    private static partial void LogRecoverFailed(ILogger logger, string jobId, Exception ex);
}
