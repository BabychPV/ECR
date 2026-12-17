// src/Ecr.Application/Ports/IJobWindowStore.cs
using Ecr.Application.Health.JobWindows;

namespace Ecr.Application.Ports;

/// <summary>Збережене на екрані значення часу задачі.</summary>
/// <param name="Code">Код задачі.</param>
/// <param name="Value">Значення (сирий текст).</param>
/// <param name="ModifiedAt">Коли змінено (UTC).</param>
/// <param name="ModifiedBy">Хто змінив (ім'я); <c>null</c> — невідомо.</param>
public sealed record JobWindowSettingRow(string Code, string? Value, DateTime ModifiedAt, string? ModifiedBy);

/// <summary>Останній прогін задачі з журналу обслуговування.</summary>
/// <param name="Code">Код задачі.</param>
/// <param name="StartedAt">Початок (UTC).</param>
/// <param name="FinishedAt">Кінець (UTC); <c>null</c> — ще йде.</param>
/// <param name="Status">Стан.</param>
public sealed record JobWindowLastRun(string Code, DateTime StartedAt, DateTime? FinishedAt, string Status);

/// <summary>✎ integ-job-windows-screen: сховище часу фонових задач (<c>sys_ecr.SystemSetting</c>, <c>itg.MaintenanceRun</c>).</summary>
public interface IJobWindowStore
{
    /// <summary>Усі збережені на екрані значення (ключі <see cref="JobWindowCatalog.SettingKeyPrefix"/>).</summary>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<JobWindowSettingRow>> ListSettingsAsync(CancellationToken ct);

    /// <summary>Записує значення задачі.</summary>
    /// <param name="definition">Задача.</param>
    /// <param name="value">Нове значення.</param>
    /// <param name="byUserId">Хто.</param>
    /// <param name="at">Коли (UTC).</param>
    /// <param name="ct">Скасування.</param>
    public Task WriteSettingAsync(JobWindowDefinition definition, string value, int byUserId, DateTime at, CancellationToken ct);

    /// <summary>
    /// ✎ огляд #1307: збережений на екрані перелік вікон викладки (ключ <see cref="DeploymentWindowList.SettingKey"/>);
    /// <c>null</c> — рядка немає. Код рядка — <see cref="DeploymentWindowList.SettingKey"/>.
    /// </summary>
    /// <param name="ct">Скасування.</param>
    public Task<JobWindowSettingRow?> GetDeploymentWindowsAsync(CancellationToken ct);

    /// <summary>✎ огляд #1307: записує перелік вікон викладки (порожній текст — вікон немає).</summary>
    /// <param name="value">Нормалізований перелік.</param>
    /// <param name="byUserId">Хто.</param>
    /// <param name="at">Коли (UTC).</param>
    /// <param name="ct">Скасування.</param>
    public Task WriteDeploymentWindowsAsync(string value, int byUserId, DateTime at, CancellationToken ct);

    /// <summary>Останній прогін кожної задачі.</summary>
    /// <param name="codes">Коди задач.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<JobWindowLastRun>> LastRunsAsync(IReadOnlyCollection<string> codes, CancellationToken ct);
}

/// <summary>
/// ✎ integ-job-windows-screen: чинний час задач НАЖИВО — короткий кеш на процес (Api і <c>EcrWorker</c>) з інвалідацією
/// після збереження; перезапуск служб не потрібен.
/// </summary>
public interface IJobWindowSettings
{
    /// <summary>Чинне значення задачі (екран → конфігурація процесу → вбудоване).</summary>
    /// <param name="definition">Задача.</param>
    /// <param name="ct">Скасування.</param>
    public ValueTask<EffectiveJobWindow> GetAsync(JobWindowDefinition definition, CancellationToken ct);

    /// <summary>Початкове значення з конфігурації ЦЬОГО процесу; <c>null</c> — ключа немає.</summary>
    /// <param name="definition">Задача.</param>
    public string? ConfiguredValue(JobWindowDefinition definition);

    /// <summary>
    /// ✎ огляд #1307: початковий перелік вікон викладки з конфігурації ЦЬОГО процесу (<see cref="DeploymentWindowList.ConfigKey"/>,
    /// рядок або масив); <c>null</c> — ключа немає.
    /// </summary>
    public string? ConfiguredDeploymentWindows();

    /// <summary>Скидає кеш (після збереження на цьому вузлі).</summary>
    public void Invalidate();
}

/// <summary>✎ integ-job-windows-screen: ставить розклади задач за чинним часом.</summary>
public interface IJobWindowRescheduler
{
    /// <summary>
    /// Ставить розклад кожної задачі, чий cron змінився відтоді, як його ставили востаннє (<paramref name="force"/> — усі).
    /// До першої постановки з <paramref name="force"/> нічого не робить: розклади ставить старт застосунку.
    /// </summary>
    /// <param name="scheduler">Планувальник.</param>
    /// <param name="force">Поставити всі.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки розкладів поставлено.</returns>
    public Task<int> ApplyAsync(IBackgroundJobScheduler scheduler, bool force, CancellationToken ct);
}
