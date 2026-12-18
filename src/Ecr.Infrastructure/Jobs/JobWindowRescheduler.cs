// src/Ecr.Infrastructure/Jobs/JobWindowRescheduler.cs
using Ecr.Application.Health.JobWindows;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ integ-job-windows-screen: ставить розклади задач каталогу (<see cref="JobWindowCatalog"/>) за чинним часом і
/// переставляє той, чий cron змінився (збереження на екрані — одразу; інший вузол — циклом звірки щохвилини).
/// </summary>
/// <param name="settings">Чинний час наживо.</param>
public sealed class JobWindowRescheduler(IJobWindowSettings settings) : IJobWindowRescheduler, IDisposable
{
    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>Як поставити розклад кожної задачі каталогу (тип задачі — тут, у шарі інфраструктури).</summary>
    public static IReadOnlyDictionary<string, Func<IBackgroundJobScheduler, string, CancellationToken, Task>> Schedulers { get; } =
        new Dictionary<string, Func<IBackgroundJobScheduler, string, CancellationToken, Task>>(StringComparer.Ordinal)
        {
            [SupersededResultsSweepJob.Code] = (s, cron, ct) => s.ScheduleAsync<SupersededResultsSweepJob>(cron, null, ct),
            [ConsistencyCheckJob.Code] = (s, cron, ct) => s.ScheduleAsync<ConsistencyCheckJob>(cron, null, ct),
            [SubmissionSnapshotRetentionJob.Code] = (s, cron, ct) => s.ScheduleAsync<SubmissionSnapshotRetentionJob>(cron, null, ct),
            [PartitionCheckJob.Code] = (s, cron, ct) => s.ScheduleAsync<PartitionCheckJob>(cron, null, ct),
            [ReportRetentionJob.Code] = (s, cron, ct) => s.ScheduleAsync<ReportRetentionJob>(cron, null, ct),
            [DatasetRangeCheckJob.Code] = (s, cron, ct) => s.ScheduleAsync<DatasetRangeCheckJob>(cron, null, ct),
            [OrphanScanJob.Code] = (s, cron, ct) => s.ScheduleAsync<OrphanScanJob>(cron, null, ct),
        };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, string> _applied = new(StringComparer.Ordinal);

    /// <summary>Cron, поставлений востаннє, за кодом задачі (для тестів і діагностики).</summary>
    public IReadOnlyDictionary<string, string> Applied
    {
        get
        {
            lock (_applied)
            {
                return new Dictionary<string, string>(_applied, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>
    /// Ставить розклади всіх задач каталогу за значенням із конфігурації (без бази) — для викликачів без звірника.
    /// </summary>
    /// <param name="scheduler">Планувальник.</param>
    /// <param name="configuredValue">Значення ключа конфігурації задачі.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task ScheduleFromConfigurationAsync(
        IBackgroundJobScheduler scheduler, Func<JobWindowDefinition, string?> configuredValue, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        ArgumentNullException.ThrowIfNull(configuredValue);
        foreach (var definition in JobWindowCatalog.All)
        {
            var effective = JobWindowCatalog.Resolve(definition, null, configuredValue(definition));
            await Schedulers[definition.Code](scheduler, effective.Window.Cron, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<int> ApplyAsync(IBackgroundJobScheduler scheduler, bool force, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_applied)
            {
                // До першої постановки на старті нічого не переставляємо: розклади ставить RecurringScheduleService.
                if (!force && _applied.Count == 0)
                {
                    return 0;
                }
            }

            var count = 0;
            foreach (var definition in JobWindowCatalog.All)
            {
                var cron = (await settings.GetAsync(definition, ct).ConfigureAwait(false)).Window.Cron;
                lock (_applied)
                {
                    if (!force && _applied.TryGetValue(definition.Code, out var known)
                               && string.Equals(known, cron, StringComparison.Ordinal))
                    {
                        continue;
                    }
                }

                await Schedulers[definition.Code](scheduler, cron, ct).ConfigureAwait(false);
                lock (_applied)
                {
                    _applied[definition.Code] = cron;
                }

                count++;
            }

            return count;
        }
        finally
        {
            _gate.Release();
        }
    }
}
