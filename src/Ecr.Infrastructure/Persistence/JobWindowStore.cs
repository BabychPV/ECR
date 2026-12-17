// src/Ecr.Infrastructure/Persistence/JobWindowStore.cs
using Ecr.Application.Health.JobWindows;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ integ-job-windows-screen: час фонових задач у <c>sys_ecr.SystemSetting</c> (ключі <c>Jobs.Window.&lt;код&gt;</c>) і
/// останні прогони з <c>itg.MaintenanceRun</c>.
/// </summary>
/// <param name="db">Контекст.</param>
public sealed class JobWindowStore(EcrDbContext db) : IJobWindowStore
{
    /// <summary>Скільки рядків налаштувань читати найбільше (правило 6): задач у каталозі менше.</summary>
    private const int MaxSettings = 100;

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobWindowSettingRow>> ListSettingsAsync(CancellationToken ct)
    {
        var prefix = JobWindowCatalog.SettingKeyPrefix + "%";

        // ⚠ Таблиця поза моделлю EF (08-system-tables.sql), як і в ProjectWindowDefaults.
        var rows = await db.Database
            .SqlQuery<SettingRow>(
                $"""
                SELECT s.[Key] AS [Key], s.Value AS [Value], s.ModifiedAt AS ModifiedAt, u.DisplayName AS ModifiedBy
                  FROM sys_ecr.SystemSetting s
                  LEFT JOIN sec.[User] u ON u.Id = s.ModifiedByUserId
                 WHERE s.[Key] LIKE {prefix}
                """)
            .OrderBy(r => r.Key)
            .Take(MaxSettings)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .Select(r => new JobWindowSettingRow(
                r.Key[JobWindowCatalog.SettingKeyPrefix.Length..], r.Value, DateTime.SpecifyKind(r.ModifiedAt, DateTimeKind.Utc), r.ModifiedBy))
            .ToList();
    }

    /// <inheritdoc />
    public async Task WriteSettingAsync(
        JobWindowDefinition definition, string value, int byUserId, DateTime at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var key = definition.SettingKey;
        var description = $"Background job time ({definition.Kind}, server local time): {definition.Code}";

        // ⚠ Як у ProjectWindowStore: UPDATE, за відсутності рядка — INSERT, під UPDLOCK/HOLDLOCK.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE sys_ecr.SystemSetting WITH (UPDLOCK, HOLDLOCK)
               SET Value = {value}, ModifiedAt = {at}, ModifiedByUserId = {byUserId}
             WHERE [Key] = {key};
            IF @@ROWCOUNT = 0
                INSERT INTO sys_ecr.SystemSetting ([Key], Value, Description, ModifiedAt, ModifiedByUserId)
                VALUES ({key}, {value}, {description}, {at}, {byUserId});
            """,
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<JobWindowSettingRow?> GetDeploymentWindowsAsync(CancellationToken ct)
    {
        var key = DeploymentWindowList.SettingKey;
        var rows = await db.Database
            .SqlQuery<SettingRow>(
                $"""
                SELECT s.[Key] AS [Key], s.Value AS [Value], s.ModifiedAt AS ModifiedAt, u.DisplayName AS ModifiedBy
                  FROM sys_ecr.SystemSetting s
                  LEFT JOIN sec.[User] u ON u.Id = s.ModifiedByUserId
                 WHERE s.[Key] = {key}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.Count == 0
            ? null
            : new JobWindowSettingRow(key, rows[0].Value, DateTime.SpecifyKind(rows[0].ModifiedAt, DateTimeKind.Utc), rows[0].ModifiedBy);
    }

    /// <inheritdoc />
    public async Task WriteDeploymentWindowsAsync(string value, int byUserId, DateTime at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(value);
        var key = DeploymentWindowList.SettingKey;
        const string description = "Deployment windows of the site (server local time, HH:mm-HH:mm, comma-separated)";

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE sys_ecr.SystemSetting WITH (UPDLOCK, HOLDLOCK)
               SET Value = {value}, ModifiedAt = {at}, ModifiedByUserId = {byUserId}
             WHERE [Key] = {key};
            IF @@ROWCOUNT = 0
                INSERT INTO sys_ecr.SystemSetting ([Key], Value, Description, ModifiedAt, ModifiedByUserId)
                VALUES ({key}, {value}, {description}, {at}, {byUserId});
            """,
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<JobWindowLastRun>> LastRunsAsync(IReadOnlyCollection<string> codes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(codes);
        var list = codes.ToList();

        // Останній прогін кожної задачі: корельований TOP(1) за кодом (GroupBy + First EF не перекладає).
        var latest = await db.MaintenanceRuns.AsNoTracking()
            .Where(r => list.Contains(r.JobCode)
                        && r.Id == db.MaintenanceRuns
                            .Where(x => x.JobCode == r.JobCode)
                            .OrderByDescending(x => x.StartedAt)
                            .ThenByDescending(x => x.Id)
                            .Select(x => x.Id)
                            .First())
            .OrderBy(r => r.JobCode)
            .Select(r => new { r.JobCode, r.StartedAt, r.FinishedAt, r.Status })
            .Take(MaxSettings)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return latest.Select(r => new JobWindowLastRun(r.JobCode, r.StartedAt, r.FinishedAt, r.Status)).ToList();
    }

    /// <summary>Рядок налаштування.</summary>
    public sealed class SettingRow
    {
        public string Key { get; set; } = string.Empty;

        public string? Value { get; set; }

        public DateTime ModifiedAt { get; set; }

        public string? ModifiedBy { get; set; }
    }
}
