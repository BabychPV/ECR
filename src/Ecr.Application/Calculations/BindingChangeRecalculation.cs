using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations;

/// <summary>
/// fx-binding-change-marks-months: after a change of a binding or of the row filter of a methodology is saved, its open months are
/// recalculated, like after a publication. Closed months are only marked out of date (by the record of the change); approved months are
/// neither marked nor queued.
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
    /// <param name="change">What was changed, for the log: "Binding 5".</param>
    /// <param name="months">Calculated months the change can reach, not approved.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task EnqueueAsync(
        ICalculationTrigger trigger, IPeriodStore periods, ILogger? log, string change, IReadOnlyList<CalculatedTableMonth> months,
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
                LogStatesFailed(log, ex, change, months.Count);
            }

            return;
        }

        // Always SettingsChanged: a run that has begun read the old settings and must not take this work.
        var queued = (await SourceCascadeRequests
                .RequestAsync(
                    trigger,
                    [.. open.GroupBy(m => (m.DocumentId, Year: m.PeriodKey / 100)).OrderBy(g => g.Key.DocumentId).ThenBy(g => g.Key.Year)
                        .Select(g => new SourceCascadeRequest(g.Key.DocumentId, g.Key.Year, [.. g.Select(m => m.PeriodKey)]))],
                    MethodologyPublishRecalculation.SourceHop, CascadeOrigins.SettingsChanged,
                    (part, ex) =>
                    {
                        if (log is not null)
                        {
                            LogDocumentFailed(log, ex, change, part.DocumentId, part.Year);
                        }
                    },
                    (count, ex) =>
                    {
                        if (log is not null)
                        {
                            LogPortionFailed(log, ex, change, count);
                        }
                    },
                    ct)
                .ConfigureAwait(false))
            .Where(q => q.JobId is not null).ToList();

        if (log is not null && log.IsEnabled(LogLevel.Information))
        {
            var queuedMonths = queued.Sum(q => q.Periods.Count);
            LogQueued(log, change, months.Count, queuedMonths, queued.Count);
        }
    }

    /// <summary>The months could not even be listed.</summary>
    /// <param name="log">Logger; null - silent.</param>
    /// <param name="exception">Error.</param>
    /// <param name="change">What was changed.</param>
    public static void NotQueued(ILogger? log, Exception exception, string change)
    {
        if (log is not null)
        {
            LogStatesFailed(log, exception, change, 0);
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
        Message = "{Change} changed, but its calculated months ({Months} known) or their states could not be read: nothing was queued.")]
    private static partial void LogStatesFailed(ILogger logger, Exception exception, string change, int months);

    [LoggerMessage(EventId = 7344, Level = LogLevel.Information,
        Message = "{Change} changed: {Months} calculated months are out of date, {Queued} of them queued in {Jobs} document-year jobs.")]
    private static partial void LogQueued(ILogger logger, string change, int months, int queued, int jobs);

    [LoggerMessage(EventId = 7353, Level = LogLevel.Warning,
        Message = "{Change} changed: {Count} document-years could not be queued together, they are asked for one by one.")]
    private static partial void LogPortionFailed(ILogger logger, Exception exception, string change, int count);

    [LoggerMessage(EventId = 7345, Level = LogLevel.Error,
        Message = "{Change} changed, but the recalculation of document {DocumentId} year {Year} was not queued.")]
    private static partial void LogDocumentFailed(ILogger logger, Exception exception, string change, long documentId, int year);
}
