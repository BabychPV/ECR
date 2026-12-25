// src/Ecr.Infrastructure/Jobs/RecalculationJob.ReaderPasses.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-year-needs-no-second-press: a pass that changed numbers is followed by the passes of the months that read them, whatever job it came from:
/// a recalculation of the year, of a month, or after an edit. A pass that changes nothing ends it.
/// </summary>
public sealed partial class RecalculationJob
{
    /// <summary>Summary: months that read each other in a circle stay out of date.</summary>
    public const string MonthsInCircleKey = "jobs.recalcMonthsInCircle";

    /// <summary>The months that got no other pass because of <see cref="ReaderPassHistory.Limit"/>.</summary>
    private readonly SortedSet<int> _monthsInCircle = [];

    /// <summary>
    /// Queues the pass of a reader month. It is merged with one that waits (<c>EnqueueCoalescedAsync</c>).
    /// </summary>
    private async Task EnqueueReaderPassAsync(RecalculationRequest request, long documentId, int period, CancellationToken ct)
    {
        if (!ReaderPassHistory.Allows(request.ReaderPasses, period))
        {
            _monthsInCircle.Add(period);
            return;
        }

        _ = await jobs!
            .EnqueueCoalescedAsync<IRecalculationJob>(
                Ecr.Application.Documents.RecalculateDocumentHandler.TargetOf(documentId, new PeriodKey(period)),
                ReaderPassRequest(request, documentId, period),
                ct,
                request.TriggeredByUserId)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The pass of <paramref name="period"/> is done: the months it has marked, because they read a number it changed, get their own.
    /// Nothing marked - nothing is asked and nothing queued.
    /// </summary>
    private async Task EnqueueReadersOfPassAsync(RecalculationRequest request, int period, CancellationToken ct)
    {
        if (readerMonths is null || jobs is null)
        {
            return;
        }

        var marked = await readerMonths.TakeMarkedByRunAsync(request.DocumentId, ct).ConfigureAwait(false);
        foreach (var reader in ReaderPassHistory.InOrder(marked.Where(m => m != period), period))
        {
            if (await ReaderPassSkipAsync(ReaderPassRequest(request, request.DocumentId, reader), ct).ConfigureAwait(false)
                == RecalculationWriteDenial.None)
            {
                await EnqueueReaderPassAsync(request, request.DocumentId, reader, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The summary that names the months in a circle; <paramref name="rest"/> is dropped if both do not fit the column.</summary>
    /// <param name="months">Months that stay out of date.</param>
    /// <param name="rest">The summary the job has anyway; <c>null</c> - none.</param>
    internal static JobProgressMessageEnvelope MonthsInCircleEnvelope(IEnumerable<int> months, JobProgressMessageEnvelope? rest)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["months"] = string.Join(", ", months.Select(m => $"{m / 100:0000}-{m % 100:00}")),
        };
        var alone = new JobProgressMessageEnvelope(MonthsInCircleKey, parameters);
        if (rest is null)
        {
            return alone;
        }

        var full = new JobProgressMessageEnvelope(MonthsInCircleKey + WithMoreSuffix, parameters, rest);
        return JobProgressMessageCodec.Encode(full).Length <= JobProgressMessageCodec.MaxEncodedLength ? full : alone;
    }
}
