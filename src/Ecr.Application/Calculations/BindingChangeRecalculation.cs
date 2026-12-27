using Ecr.Application.Ports;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations;

/// <summary>
/// fx-binding-change-marks-months: after a change of a binding or of the row filter of a methodology is saved, its months are
/// recalculated, like after a publication: every state except Approved (owner, 07.11 and 16.11), so a month closed for input too.
/// </summary>
/// <remarks>
/// Never throws: the change is already saved; a month that was not queued stays marked and is named in the log.
/// ⛔ No choice of months here (fx-closed-months-queued): <see cref="ICalculationTrigger"/> alone decides which may be recalculated. It
/// leaves out archived projects and months after the window of the project; opening them again finds what the change made old
/// (<see cref="IUnlockedMonthRecalculation"/>).
/// </remarks>
internal static partial class BindingChangeRecalculation
{
    /// <summary>What a change has stored for the dispatcher, in case nobody queues it.</summary>
    /// <param name="Outbox">Outbox; <c>null</c> - nothing is stored (direct constructors in tests).</param>
    /// <param name="Tickets">One for each document and year.</param>
    internal sealed record Kept(IRecalcOutbox? Outbox, IReadOnlyList<RecalcIntentTicket> Tickets)
    {
        /// <summary>The recalculation is queued, or stored in another way.</summary>
        /// <param name="failed">Documents and years that are still to be queued; <c>null</c> - none.</param>
        /// <param name="ct">Cancellation token. The change is saved by now: a request that is cancelled must not leave its months to be queued twice.</param>
        public Task DoneAsync(IReadOnlySet<(long DocumentId, int Year)>? failed, CancellationToken ct)
            => Outbox is null || Tickets.Count == 0
                ? Task.CompletedTask
                : Outbox.DoneByCallerAsync(
                    failed is null or { Count: 0 }
                        ? Tickets
                        : [.. Tickets.Where(t => RecalcIntents.Read<PublishRecalculationPart>(t.PayloadJson) is var part && !failed.Contains((part.DocumentId, part.Year)))],
                    ct);
    }

    /// <summary>
    /// In the transaction of the change: its months, for the dispatcher. It queues them when the process ends before <see cref="EnqueueAsync"/> or a job
    /// cannot be queued. One statement, whatever the number of documents, and one more that closes them.
    /// </summary>
    /// <param name="outbox">Outbox; <c>null</c> - nothing is stored.</param>
    /// <param name="methodologyId">The methodology of the change.</param>
    /// <param name="months">Months the change can reach; the approved ones are left out.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<Kept> KeepAsync(
        IRecalcOutbox? outbox, int methodologyId, IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct)
    {
        RecalcIntent[] parts =
        [
            .. months.Where(m => !m.Approved)
                .GroupBy(m => (m.DocumentId, Year: m.PeriodKey / 100))
                .OrderBy(g => g.Key.DocumentId).ThenBy(g => g.Key.Year)
                .Select(g => RecalcIntents.ForMethodologyDocument(new PublishRecalculationPart(
                    g.Key.DocumentId, g.Key.Year, [.. g.Select(m => m.PeriodKey).Order()], methodologyId))),
        ];
        return outbox is null || parts.Length == 0
            ? new Kept(null, [])
            : new Kept(outbox, await outbox.AddForCallerAsync(RecalcIntents.MethodologyDocument, parts, [], ct).ConfigureAwait(false));
    }

    /// <summary>Queues one job per document and year, and closes what was stored for those that are queued.</summary>
    /// <param name="trigger">Calculation trigger.</param>
    /// <param name="log">Logger; null - silent.</param>
    /// <param name="change">What was changed, for the log: "Binding 5".</param>
    /// <param name="months">Calculated months the change can reach, not approved.</param>
    /// <param name="kept">What the change has stored for the dispatcher.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task EnqueueAsync(
        ICalculationTrigger trigger, ILogger? log, string change, IReadOnlyList<CalculatedTableMonth> months, Kept kept, CancellationToken ct)
    {
        var failed = new HashSet<(long DocumentId, int Year)>();

        // Always SettingsChanged: a run that has begun read the old settings and must not take this work.
        var queued = (await SourceCascadeRequests
                .RequestAsync(
                    trigger,
                    [.. months.GroupBy(m => (m.DocumentId, Year: m.PeriodKey / 100)).OrderBy(g => g.Key.DocumentId).ThenBy(g => g.Key.Year)
                        .Select(g => new SourceCascadeRequest(g.Key.DocumentId, g.Key.Year, [.. g.Select(m => m.PeriodKey)]))],
                    MethodologyPublishRecalculation.SourceHop, CascadeOrigins.SettingsChanged,
                    (part, ex) =>
                    {
                        failed.Add((part.DocumentId, part.Year));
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
        await kept.DoneAsync(failed, CancellationToken.None).ConfigureAwait(false);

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
