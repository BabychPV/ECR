using Ecr.Application.Ports;

namespace Ecr.Application.Calculations;

/// <summary>
/// Queues the recalculation after a change of configuration that reaches many months: ONE job per document and year
/// (<see cref="ICalculationTrigger.RequestSourceCascadeAsync"/>). One loop for a published version of a methodology
/// (<see cref="MethodologyPublishRecalculation"/>) and for a changed binding (<see cref="BindingChangeRecalculation"/>).
/// </summary>
/// <remarks>
/// The trigger drops the months that may not be written: not open yet, closed, archived, approved in full.
/// Always <see cref="CascadeOrigins.SettingsChanged"/>: a run that has begun read the old settings and must not take this work.
/// </remarks>
internal static class DocumentYearRecalculation
{
    /// <summary>Hop of the queued jobs: the first link, like a registry change (<c>RegistryImpactRecalculationJob</c>).</summary>
    private const int SourceHop = 1;

    /// <summary>Queues the months; a document that fails to enqueue (race, transient database error) does not stop the rest.</summary>
    /// <param name="trigger">Calculation trigger.</param>
    /// <param name="targets">Documents and months.</param>
    /// <param name="onFailed">Called with the error, the document and the year that were not queued.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Queued months and jobs, and the months that failed to queue.</returns>
    public static async Task<PublishRecalculationOutcome> EnqueueAsync(
        ICalculationTrigger trigger, IReadOnlyCollection<CalculationTarget> targets, Action<Exception, long, int> onFailed,
        CancellationToken ct)
    {
        var jobs = 0;
        var queuedPeriods = 0;
        var failedPeriods = 0;
        foreach (var group in targets
                     .GroupBy(t => (t.DocumentId, t.PeriodKey.Year))
                     .OrderBy(g => g.Key.DocumentId).ThenBy(g => g.Key.Year))
        {
            try
            {
                var queued = await trigger
                    .RequestSourceCascadeAsync(
                        group.Key.DocumentId, group.Key.Year, [.. group.Select(t => t.PeriodKey.Value)], SourceHop,
                        CascadeOrigins.SettingsChanged, ct)
                    .ConfigureAwait(false);
                if (queued.JobId is not null)
                {
                    jobs++;
                    queuedPeriods += queued.Periods.Count;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                failedPeriods += group.Count();
                onFailed(ex, group.Key.DocumentId, group.Key.Year);
            }
        }

        return new PublishRecalculationOutcome(queuedPeriods, jobs, failedPeriods, Failed: false);
    }
}
