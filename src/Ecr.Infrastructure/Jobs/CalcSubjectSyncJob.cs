using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-3): задача синку потоку (розклад потоку, кнопка «Синхронізувати»). Сама нічого не рахує: прогін
/// змінених періодів ставить окремими задачами (<c>ICalcSubjectRunJob</c>).
/// </summary>
public sealed class CalcSubjectSyncJob(CalcSubjectSyncHandler handler) : ICalcSubjectSyncJob
{
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Через скільки повторити синк, коли джерело синхронізує інший інстанс.</summary>
    public static readonly TimeSpan BusyDelay = TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var request = Parse(payload);
        // ✎ all1217-pi-data-flow (дефект людини 17.12): не `Message=NULL` — ключ «починаємо», далі шматки звітує читання
        // (CalcSubjectSyncProgressReport.StepAsync).
        await CalcSubjectSyncProgressReport.StartingAsync(progress, ct).ConfigureAwait(false);
        CalcSubjectSyncResult result;
        try
        {
            result = await handler.SyncAsync(request.SubjectId, request.UserId, progress, ct).ConfigureAwait(false);
        }
        catch (CalcSubjectSourceBusyException busy)
        {
            // ✎ integ-pi-sync-own-query: джерело синхронізує інший інстанс — як черга в межах процесу, але без очікування в
            // потоці: задача повертається в чергу (не збій і не ретрай; стеля відкладень — JobDeferral).
            throw new JobDeferredException(BusyDelay, busy.Message, CalcSubjectSourceLock.Resource(busy.DataSourceId));
        }

        await progress.ReportAsync(100, ProgressMessage(result), ct).ConfigureAwait(false);
    }

    /// <summary>Підсумок синку для журналу задачі.</summary>
    /// <param name="result">Результат.</param>
    public static string ProgressMessage(CalcSubjectSyncResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["read"] = Text(result.RowsRead),
            ["written"] = Text(result.RowsUpserted),
            ["deleted"] = Text(result.RowsDeleted),
            ["kept"] = Text(result.SkippedDeletes),
            ["dropped"] = Text(result.DroppedSlots),
            ["approved"] = Text(result.ApprovedConflicts),
            ["withoutId"] = Text(result.RowsWithoutId),
        };
        if (result.EnqueuedPeriods.Count == 0)
        {
            return JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(DoneKey, parameters));
        }

        parameters["periods"] = string.Join(',', result.EnqueuedPeriods.Select(Text));
        return JobProgressMessageCodec.EncodeWithinLimit(new JobProgressMessageEnvelope(DoneQueuedKey, parameters), "periods");
    }

    /// <summary>Summary of a synchronisation: no month has to be calculated again.</summary>
    public const string DoneKey = "jobs.calcSubjectSync.done";

    /// <summary>The same with the months queued for the calculation (<c>{periods}</c>).</summary>
    public const string DoneQueuedKey = "jobs.calcSubjectSync.doneQueued";

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static CalcSubjectSyncRequest Parse(object? payload)
    {
        if (payload is CalcSubjectSyncRequest typed)
        {
            return typed;
        }

        var json = payload as string ?? JsonSerializer.Serialize(payload);
        return JsonSerializer.Deserialize<CalcSubjectSyncRequest>(json, PayloadOptions)
               ?? throw new InvalidOperationException("Stream sync job cannot be parsed: unknown payload shape.");
    }
}
