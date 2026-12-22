using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations;

/// <summary>
/// fx-binding-change-marks-months: after a change of a binding is saved, its open months are recalculated, like after a publication.
/// Closed and approved months are only marked out of date (by the record of the change), never recalculated.
/// </summary>
/// <remarks>
/// Never throws: the change is already saved; a month that was not queued stays marked and is named in the log.
/// ⛔ Closed months are left out here: inside the window of the project the trigger itself takes a month that is closed for input.
/// </remarks>
internal static partial class BindingChangeRecalculation
{
    /// <summary>Queues one job per document and year.</summary>
    /// <param name="trigger">Calculation trigger.</param>
    /// <param name="periods">States of the months, a month reopened for one document included.</param>
    /// <param name="log">Logger; null - silent.</param>
    /// <param name="bindingId">Changed binding.</param>
    /// <param name="months">Calculated months the change can reach, not approved.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task EnqueueAsync(
        ICalculationTrigger trigger, IPeriodStore periods, ILogger? log, int bindingId, IReadOnlyList<CalculatedTableMonth> months,
        CancellationToken ct)
    {
        List<CalculatedTableMonth> open;
        try
        {
            open = await OpenAsync(periods, months, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            if (log is not null)
            {
                LogStatesFailed(log, ex, bindingId, months.Count);
            }

            return;
        }

        var queued = await DocumentYearRecalculation
            .EnqueueAsync(
                trigger,
                [.. open.Select(m => new CalculationTarget(m.DocumentId, new PeriodKey(m.PeriodKey)))],
                (ex, documentId, year) =>
                {
                    if (log is not null)
                    {
                        LogDocumentFailed(log, ex, bindingId, documentId, year);
                    }
                },
                ct)
            .ConfigureAwait(false);

        if (log is not null)
        {
            LogQueued(log, bindingId, months.Count, queued.QueuedPeriods, queued.QueuedJobs);
        }
    }

    /// <summary>Months that are not closed: one read per month of the calendar, whatever the number of documents.</summary>
    private static async Task<List<CalculatedTableMonth>> OpenAsync(
        IPeriodStore periods, IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct)
    {
        var open = new List<CalculatedTableMonth>(months.Count);
        foreach (var month in months.GroupBy(m => m.PeriodKey))
        {
            var states = await periods
                .FindPeriodStatesOfDocumentsAsync([.. month.Select(m => m.DocumentId)], month.Key, ct).ConfigureAwait(false);
            open.AddRange(month.Where(m => states.GetValueOrDefault(m.DocumentId) is PeriodState.Open or PeriodState.Grace));
        }

        return open;
    }

    [LoggerMessage(EventId = 7348, Level = LogLevel.Error,
        Message = "Binding {BindingId} changed, but the states of its {Months} calculated months could not be read: nothing was queued.")]
    private static partial void LogStatesFailed(ILogger logger, Exception exception, int bindingId, int months);

    [LoggerMessage(EventId = 7344, Level = LogLevel.Information,
        Message = "Binding {BindingId} changed: {Months} calculated months are out of date, {Queued} of them queued in {Jobs} document-year jobs.")]
    private static partial void LogQueued(ILogger logger, int bindingId, int months, int queued, int jobs);

    [LoggerMessage(EventId = 7345, Level = LogLevel.Error,
        Message = "Binding {BindingId} changed, but the recalculation of document {DocumentId} year {Year} was not queued.")]
    private static partial void LogDocumentFailed(ILogger logger, Exception exception, int bindingId, long documentId, int year);
}
