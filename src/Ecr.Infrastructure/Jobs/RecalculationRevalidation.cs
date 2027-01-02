// src/Ecr.Infrastructure/Jobs/RecalculationRevalidation.cs
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Issues;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ P-1204-ISSUES-ONE-SOURCE (C2, квіз людини 04.12: «усе автоматично»): після УСПІШНОГО прогону <see cref="RecalculationJob"/>
/// документа — тиха повторна перевірка саме перерахованих місяців (не місяця на екрані клієнта): новий <c>wf.ValidationResult</c>.
/// </summary>
/// <remarks>
/// <para>
/// ✎ Огляд MED-4b: сама перевірка — НЕ в задачі перерахунку (і не під її орендою/локом документа): тут лише постановка
/// <see cref="IRevalidateDocumentJob"/> зі злиттям за (документ, місяць) — задачі аркушів того самого місяця й нічні прогони дають
/// одну перевірку, а не N.
/// </para>
/// <para>
/// ⚠ Лише місяці, що ВЖЕ мають збережену перевірку (кеш, як <c>PermitHistoryRevalidation</c>): місяць, якого ніхто не перевіряв,
/// неперевіреним і лишається. Збій постановки — у журнал: прогін уже закомічено, а застарілу перевірку чесно позначає читання.
/// </para>
/// </remarks>
public sealed partial class RecalculationRevalidation(
    IValidationResultStore results,
    IBackgroundJobScheduler jobs,
    IClock clock,
    ILogger<RecalculationRevalidation>? logger = null) : IRecalculationRevalidation
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Стеля місяців однієї постановки (рік документа — 12; запобіжник).</summary>
    public const int MaxMonths = 24;

    /// <inheritdoc />
    public async Task<int> RevalidateAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodsByDocument);

        var queued = 0;
        foreach (var (documentId, periods) in periodsByDocument.OrderBy(p => p.Key))
        {
            foreach (var period in periods.Distinct().Order().Take(MaxMonths))
            {
                try
                {
                    if (await SheetMonthState.LatestValidationAsync(results, documentId, period, ct).ConfigureAwait(false) is null)
                    {
                        continue;
                    }

                    await jobs.EnqueueCoalescedAsync<IRevalidateDocumentJob>(
                            RevalidateDocumentTarget.Of(documentId, period),
                            new RevalidateDocumentRequest(documentId, period, clock.UtcNow),
                            ct,
                            createdByUserId: null)
                        .ConfigureAwait(false);
                    queued++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogEnqueueFailed(_logger, documentId, period, ex);
                }
            }
        }

        return queued;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Тиху перевірку документа {DocumentId} за {Period} після перерахунку не поставлено; Issues позначать її застарілою.")]
    private static partial void LogEnqueueFailed(ILogger logger, long documentId, int period, Exception exception);
}

/// <summary>✎ P-1204-ISSUES-ONE-SOURCE (огляд MED-4b): задача тихої повторної перевірки документа за місяць.</summary>
/// <remarks>Даних не змінює — лише пише новий підсумок перевірки (<see cref="ValidateDocumentHandler.RevalidateAsSystemAsync"/>).</remarks>
/// <param name="validate">Перевірка документа.</param>
/// <param name="gate">Whether a recalculation of the month is still awaited.</param>
/// <param name="clock">Clock.</param>
public sealed class RevalidateDocumentJob(ValidateDocumentHandler validate, ISourceCascadePendingGate gate, IClock clock) : IRevalidateDocumentJob
{
    /// <summary>
    /// How long a check waits for the recalculations. Then it is made as it is, and the list says "at least" (<see cref="CheckSourceNote.Awaited"/>).
    /// Shorter than <see cref="JobDeferral.MaxDeferral"/>, after which the job would fail.
    /// </summary>
    internal static readonly TimeSpan WaitsFor = TimeSpan.FromMinutes(20);

    private static readonly TimeSpan ShortestPause = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(15);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var request = payload as RevalidateDocumentRequest
                      ?? JsonSerializer.Deserialize<RevalidateDocumentRequest>(
                          payload as string ?? JsonSerializer.Serialize(payload), Options)
                      ?? throw new InvalidOperationException("Revalidation job cannot be parsed: unknown payload shape.");

        // F96: the check of a month came while the later months of the year were calculated. It could only say "a recalculation is awaited", nobody
        // made it again, and the list showed "N+" until the next recalculation.
        if (await PauseAsync(request, ct).ConfigureAwait(false) is { } pause)
        {
            throw new JobDeferredException(pause, "The month is still being recalculated; it is checked after that.");
        }

        await validate.RevalidateAsSystemAsync(request.DocumentId, new PeriodKey(request.PeriodKey), ct).ConfigureAwait(false);
        await progress.ReportAsync(100, null, ct).ConfigureAwait(false);
    }

    /// <summary>When to look again; <c>null</c> - the month is checked now.</summary>
    /// <remarks>An intent that cannot be read is not waited for: it ends only when a person acts.</remarks>
    internal async Task<TimeSpan?> PauseAsync(RevalidateDocumentRequest request, CancellationToken ct)
    {
        if (request.AskedAt is not { } asked)
        {
            return null;
        }

        var waited = clock.UtcNow - asked;
        if (waited >= WaitsFor
            || await gate.GetPendingReasonAsync(request.DocumentId, request.PeriodKey, ct).ConfigureAwait(false)
                is CascadePendingReason.None or CascadePendingReason.NotQueued or CascadePendingReason.NotQueuedOverdue)
        {
            return null;
        }

        return waited < ShortestPause ? ShortestPause : waited > LongestPause ? LongestPause : waited;
    }
}
