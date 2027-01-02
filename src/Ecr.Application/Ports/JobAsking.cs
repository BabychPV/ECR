using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Sources.Deletion;

namespace Ecr.Application.Ports;

/// <summary>Who a job of a kind is queued for (F390): it decides whether "My tasks" may show it as asked for.</summary>
public enum JobAsker
{
    /// <summary>Only a person asks for it: a button, F9 or a menu.</summary>
    Person,

    /// <summary>Only the system queues it: after a save, by the schedule, or from another job.</summary>
    System,

    /// <summary>Both. The place that queues it for a person records so (<see cref="JobAsking.AskedByAsync"/>).</summary>
    Both,
}

/// <summary>
/// The decision for each kind of job, and the record of a request. A new kind without a decision fails the test <c>JobAskingRuleTests</c>.
/// </summary>
public static class JobAsking
{
    /// <summary>Marker of the job kind and who it is queued for.</summary>
    public static IReadOnlyDictionary<Type, JobAsker> Kinds { get; } = new Dictionary<Type, JobAsker>
    {
        [typeof(IExcelExportJob)] = JobAsker.Person,
        [typeof(IExcelImportJob)] = JobAsker.Person,
        [typeof(IMigrateDocumentVersionJob)] = JobAsker.Person,
        [typeof(IUnarchiveProjectJob)] = JobAsker.Person,

        [typeof(IRecalculationJob)] = JobAsker.Both, // a save, a header, opening a month, the night
        [typeof(IFormulaRecalculationJob)] = JobAsker.Both, // every save; asked for by "refresh permit rows"
        [typeof(IRegistryImpactRecalculationJob)] = JobAsker.Both, // a registry or a source has changed
        [typeof(ICollectionJob)] = JobAsker.Both, // the schedule
        [typeof(ISourceRefreshJob)] = JobAsker.Both, // a sheet returned, a month opened (F425)
        [typeof(ISourceEventSyncJob)] = JobAsker.Both, // the schedule, a changed map
        [typeof(ICalcSubjectSyncJob)] = JobAsker.Both, // the schedule, a changed link
        [typeof(ICalcSubjectRunJob)] = JobAsker.Both,
        [typeof(ICalcSubjectStreamRunJob)] = JobAsker.Both, // the months a read has changed
        [typeof(IConsistencyCheckJob)] = JobAsker.Both, // the night
        [typeof(IArchiveTransferJob)] = JobAsker.Both, // the night
        [typeof(IFlertCompositionSyncJob)] = JobAsker.Both, // the schedule

        [typeof(ICalcSubjectCompositionJob)] = JobAsker.System,
        [typeof(IMaterializeCollectedDataJob)] = JobAsker.System,
        [typeof(IOrphanScanJob)] = JobAsker.System,
        [typeof(IOutboxFlushJob)] = JobAsker.System,
        [typeof(IProjectMonthsRecalculationJob)] = JobAsker.System,
        [typeof(IRevalidateDocumentJob)] = JobAsker.System,
        [typeof(IRegistryUseCompletionJob)] = JobAsker.System,
        [typeof(IReportViewsJob)] = JobAsker.System,
        [typeof(IRowWindowFetchJob)] = JobAsker.System,
        [typeof(ISourceDeletionPurgeJob)] = JobAsker.System,
    };

    /// <summary>
    /// The job a person asked for: waits until it is queued (or joined, or found running) and records the request.
    /// </summary>
    /// <param name="queued">The queueing, or a job found.</param>
    /// <param name="jobs">The queue.</param>
    /// <param name="userId">Who asked; <c>null</c> - nobody signed in.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Identifier of the job.</returns>
    public static async Task<string> AskedByAsync(this Task<string> queued, IBackgroundJobScheduler jobs, int? userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(queued);
        ArgumentNullException.ThrowIfNull(jobs);

        var jobId = await queued.ConfigureAwait(false);
        if (jobId is { Length: > 0 })
        {
            await jobs.MarkAskedAsync(jobId, userId, ct).ConfigureAwait(false);
        }

        return jobId;
    }
}
