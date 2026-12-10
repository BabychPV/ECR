using System.Text.Json;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>✎ integ-calc-subject: задача прогону суб'єкта розрахунку за період (кнопка «Перерахувати», L3 — авто).</summary>
/// <remarks>Хто запустив — у завданні (<see cref="CalcSubjectRunRequest.UserId"/>); права перевірено при постановці.</remarks>
public sealed class CalcSubjectRunJob(RunCalcSubjectHandler handler) : ICalcSubjectRunJob
{
    private static readonly JsonSerializerOptions PayloadOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var request = Parse(payload);
        await progress.ReportAsync(0, null, ct).ConfigureAwait(false);
        var result = await handler
            .RunAsync(request.SubjectId, request.PeriodKey, request.UserId, ct)
            .ConfigureAwait(false);
        await progress
            .ReportAsync(
                100,
                string.Create(
                    System.Globalization.CultureInfo.InvariantCulture,
                    $"run {result.RunId}: {result.SourceRows} rows, {result.ResultRows} results, "
                    + $"{result.RowsWithoutVersion} without version, {result.RowsWithErrors} with errors, {result.RowsRejected} rejected")
                + string.Concat(result.Rejections.Take(5).Select(r => $"; rejected {r.RowKey}: {r.Reason}")),
                ct)
            .ConfigureAwait(false);
    }

    private static CalcSubjectRunRequest Parse(object? payload)
    {
        if (payload is CalcSubjectRunRequest typed)
        {
            return typed;
        }

        var json = payload as string ?? JsonSerializer.Serialize(payload);
        return JsonSerializer.Deserialize<CalcSubjectRunRequest>(json, PayloadOptions)
               ?? throw new InvalidOperationException("Завдання прогону розрахунку не розбирається: невідома форма payload.");
    }
}
