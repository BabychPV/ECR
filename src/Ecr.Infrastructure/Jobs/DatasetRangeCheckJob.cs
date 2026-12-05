// src/Ecr.Infrastructure/Jobs/DatasetRangeCheckJob.cs
using System.Data.Common;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Integration;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Нічна перевірка звітних наборів «рядки з даними поза межею джерел» (<c>rpt.usp_DatasetOutOfRangeRows</c>): хтось
/// вніс дані у стару таблицю після межі джерела — звіт цих рядків не бачить, і без перевірки про це ніхто не дізнається.
/// </summary>
/// <remarks>
/// ⚠ Лише читає: кількості рядків за місяцями з вʼюх <c>rpt.t_*</c>; ні даних документів, ні архіву (<c>arc.*</c>) не
/// змінює. Підсумок — у <c>itg.MaintenanceRun.DetailsJson</c> (окремої таблиці немає): сторінка набору читає останній
/// успішний прогін і показує попередження без повторного читання даних.
/// <para>
/// Відмова одного набору (вʼюху видалено, тайм-аут) прогону не обриває: набір потрапляє у <c>failed</c>, решта
/// перевіряється. Набір без опублікованої редакції процедура повертає порожнім.
/// </para>
/// </remarks>
public sealed partial class DatasetRangeCheckJob(
    EcrDbContext db, IReportDatasetViewGenerator views, IClock clock, ILogger<DatasetRangeCheckJob> logger)
    : IBackgroundJob
{
    /// <summary>Код задачі в журналі обслуговування.</summary>
    public static string Code => "report-dataset-range-check";

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var run = new MaintenanceRun(Code, clock.UtcNow);
        db.MaintenanceRuns.Add(run);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        try
        {
            var details = await RunAsync(progress, ct).ConfigureAwait(false);
            run.Complete("Succeeded", details.ToJson(), clock.UtcNow);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await progress.ReportAsync(100, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await MaintenanceRunFailure.RecordAsync(db, run, ex, clock.UtcNow).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Один прохід усіма активними наборами. Публічний для тестів і ручного запуску.</summary>
    /// <param name="progress">Канал прогресу; <c>null</c> — без звіту.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<DatasetRangeCheckDetails> RunAsync(IJobProgress? progress, CancellationToken ct)
    {
        var ids = await db.ReportDatasets.AsNoTracking()
            .Where(d => d.IsActive)
            .OrderBy(d => d.Id)
            .Select(d => d.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var datasets = new List<DatasetRangeCheckDetails.DatasetEntry>(ids.Count);
        var failed = new List<int>();
        for (var i = 0; i < ids.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var id = ids[i];
            try
            {
                var rows = await views.OutOfRangeRowsAsync(id, ct).ConfigureAwait(false);
                datasets.Add(DatasetRangeCheckDetails.DatasetEntry.From(id, rows));
                if (rows.Count > 0)
                {
                    LogOutOfRange(logger, id, rows.Count, rows.Sum(r => r.Rows));
                }
            }
            catch (DbException ex)
            {
                failed.Add(id);
                LogDatasetFailed(logger, ex, id);
            }

            if (progress is not null)
            {
                await progress.ReportAsync((i + 1) * 99 / ids.Count, null, ct).ConfigureAwait(false);
            }
        }

        return new DatasetRangeCheckDetails(datasets, failed);
    }

    [LoggerMessage(
        EventId = 5411, Level = LogLevel.Warning,
        Message = "Звітний набір {DatasetId}: дані поза межею джерел — {Groups} груп «джерело × місяць», рядків {Rows}.")]
    private static partial void LogOutOfRange(ILogger logger, int datasetId, int groups, long rows);

    [LoggerMessage(
        EventId = 5412, Level = LogLevel.Warning,
        Message = "Звітний набір {DatasetId}: перевірку «поза межею» не виконано; решта наборів перевіряється.")]
    private static partial void LogDatasetFailed(ILogger logger, Exception ex, int datasetId);
}

/// <summary>Підсумок нічної перевірки «поза межею» у <c>itg.MaintenanceRun.DetailsJson</c>.</summary>
/// <param name="Datasets">Перевірені набори з їхніми рядками поза межею (порожньо — чисто).</param>
/// <param name="Failed">Набори, які перевірити не вдалося.</param>
public sealed record DatasetRangeCheckDetails(
    IReadOnlyList<DatasetRangeCheckDetails.DatasetEntry> Datasets, IReadOnlyList<int> Failed)
{
    /// <summary>Стеля рядків «джерело × місяць» на набір у журналі: решта лише позначається обрізаною.</summary>
    public const int MaxRowsPerDataset = 200;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Один набір у підсумку.</summary>
    /// <param name="DatasetId">Набір.</param>
    /// <param name="Rows">Рядки поза межею (не більше за стелю).</param>
    /// <param name="Truncated">Рядків було більше за стелю.</param>
    public sealed record DatasetEntry(int DatasetId, IReadOnlyList<DatasetOutOfRangeRows> Rows, bool Truncated)
    {
        /// <summary>Запис набору з обрізанням до стелі.</summary>
        /// <param name="datasetId">Набір.</param>
        /// <param name="rows">Усі знайдені рядки.</param>
        public static DatasetEntry From(int datasetId, IReadOnlyList<DatasetOutOfRangeRows> rows)
        {
            ArgumentNullException.ThrowIfNull(rows);
            return rows.Count > MaxRowsPerDataset
                ? new DatasetEntry(datasetId, [.. rows.Take(MaxRowsPerDataset)], true)
                : new DatasetEntry(datasetId, rows, false);
        }
    }

    /// <summary>Серіалізує підсумок для журналу.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>
    /// Підсумок для одного набору з журналу. Набору в прогоні немає (створений пізніше, перевірка впала) або журнал
    /// порожній чи зіпсований — «ще не перевірявся».
    /// </summary>
    /// <param name="detailsJson">Вміст <c>DetailsJson</c> останнього успішного прогону.</param>
    /// <param name="finishedAt">Коли прогін завершився.</param>
    /// <param name="datasetId">Набір.</param>
    public static DatasetRangeCheck ForDataset(string? detailsJson, DateTime? finishedAt, int datasetId)
    {
        var none = new DatasetRangeCheck(null, [], false);
        if (string.IsNullOrWhiteSpace(detailsJson) || finishedAt is null)
        {
            return none;
        }

        DatasetRangeCheckDetails? details;
        try
        {
            details = JsonSerializer.Deserialize<DatasetRangeCheckDetails>(detailsJson, Json);
        }
        catch (JsonException)
        {
            return none;
        }

        var entry = details?.Datasets?.FirstOrDefault(d => d.DatasetId == datasetId);
        return entry is null
            ? none
            : new DatasetRangeCheck(DateTime.SpecifyKind(finishedAt.Value, DateTimeKind.Utc), entry.Rows ?? [], entry.Truncated);
    }
}
