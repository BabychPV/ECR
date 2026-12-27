// src/Ecr.Infrastructure/Jobs/ProjectMonthsRecalculationJob.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Implementation of <see cref="IProjectMonthsRecalculationJob"/>: asks for each named document, calculates nothing.</summary>
/// <remarks>
/// <para>
/// No transaction over the documents: each request is its own, coalesced with a waiting job of the document, with the usual delay
/// and no author, so it takes no place from what people started. The trigger skips a month that may not be recalculated any more
/// (archived or closed again) and a deleted document.
/// </para>
/// <para>
/// A document that fails does not stop the others. The failed ones go to a new job of the same type with the next attempt number,
/// after the usual delay, and this one ends: a document that has its job is not asked again. After the usual number of retries
/// (<see cref="JobRetryPolicy.MaxRetryAttempts"/>) the job fails for good: it stays <c>Failed</c> in the list of jobs and can be
/// started again there, and the log names the documents. Then the gate lets them go, as after a failed recalculation of a document.
/// </para>
/// <para>
/// The new job is committed before this one ends, so a document is named by one of them at any moment. When the process dies in
/// between, this job runs again: its documents coalesce with their waiting jobs and the new job with itself.
/// </para>
/// </remarks>
public sealed partial class ProjectMonthsRecalculationJob(
    ICalculationTrigger trigger,
    IBackgroundJobScheduler jobs,
    ILogger<ProjectMonthsRecalculationJob>? logger = null) : IProjectMonthsRecalculationJob
{
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    /// <summary>Code of the job.</summary>
    public static string Code => "project-months-recalculation";

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var request = ProjectMonthsRecalculationRequest.Parse(payload);
        var queued = 0;
        var asked = 0;
        var failed = new List<DocumentMonths>();
        var errors = new List<Exception>();
        foreach (var batch in BatchesOf(request.Documents))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                queued += await RequestAsync(batch).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && batch.Count > 1)
            {
                // The common read or write of many documents failed: find out which of them cannot be asked.
                foreach (var document in batch)
                {
                    await RequestOneAsync(document).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Failed(batch[0], ex);
            }

            asked += batch.Count;
            await progress.ReportAsync(asked * 100 / request.Documents.Count, null, ct).ConfigureAwait(false);
        }

        if (failed.Count == 0)
        {
            LogQueued(_logger, request.ProjectId, request.Documents.Count, queued);
            return;
        }

        var documents = string.Join(", ", failed.Select(d => d.Document).Order());
        var attempt = request.Attempt + 1;
        if (attempt > JobRetryPolicy.MaxRetryAttempts)
        {
            LogGivenUp(_logger, new AggregateException(errors), request.ProjectId, documents, request.Attempt);

            var project = request.ProjectId.ToString(CultureInfo.InvariantCulture);

            // A rule, not a passing fault: the attempts are used up, so the worker must not add its own.
            throw new BusinessRuleException(
                ErrorCodes.JobStateConflict,
                "The recalculation of some documents of the project could not be queued.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-JOB-0409.projectMonthsLeft",
                    ["projectId"] = project,
                    ["documents"] = failed.Count.ToString(CultureInfo.InvariantCulture),

                    // Which documents: only for whoever sees all of them, as the whole reason of a job is.
                    [JobFailureText.WholeReasonDetail] = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                        "err.ECR-JOB-0409.projectMonthsDocuments",
                        new Dictionary<string, string>
                        {
                            ["projectId"] = project,
                            ["documentIds"] = MessageNames.Listed(
                                [.. failed.Select(d => d.Document).Order().Select(d => d.ToString(CultureInfo.InvariantCulture))]),
                        })),
                });
        }

        var rest = request with { Documents = [.. failed.OrderBy(d => d.Document)], Attempt = attempt };
        LogRemainder(_logger, new AggregateException(errors), request.ProjectId, documents, attempt);
        await jobs.EnqueueCoalescedDelayedAsync<IProjectMonthsRecalculationJob>(
                ProjectMonthsRecalculationTarget.Of(rest), rest, JobRetryPolicy.DelayBefore(attempt), ct, createdByUserId: null)
            .ConfigureAwait(false);

        Task<int> RequestAsync(IReadOnlyList<DocumentMonths> part)
            => MigrationRecalculation.RequestMonthsAsync(trigger, (request with { Documents = part }).Targets(), ct, request.SourceMonths);

        async Task RequestOneAsync(DocumentMonths document)
        {
            try
            {
                queued += await RequestAsync([document]).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Failed(document, ex);
            }
        }

        void Failed(DocumentMonths document, Exception ex)
        {
            LogFailed(_logger, ex, document.Document, request.ProjectId);
            failed.Add(document);
            errors.Add(ex);
        }
    }

    /// <summary>
    /// Documents with one month together, those with several months in parts of <see cref="BatchSize"/>: the trigger reads and queues a
    /// batch set-based, and the progress moves between the parts.
    /// </summary>
    private static IEnumerable<IReadOnlyList<DocumentMonths>> BatchesOf(IReadOnlyList<DocumentMonths> documents)
    {
        List<DocumentMonths> single = [.. documents.Where(d => d.Months.Count == 1)];
        if (single.Count > 0)
        {
            yield return single;
        }

        foreach (var part in documents.Where(d => d.Months.Count > 1).Chunk(BatchSize))
        {
            yield return part;
        }
    }

    /// <summary>Documents with several months in one call of the trigger: at most 1,200 months.</summary>
    internal const int BatchSize = 100;

    [LoggerMessage(Level = LogLevel.Information, Message = "Project {ProjectId}: recalculation of opened or migrated months requested for {Documents} documents; {Queued} recalculations enqueued.")]
    private static partial void LogQueued(ILogger logger, int projectId, int documents, int queued);

    [LoggerMessage(Level = LogLevel.Error, Message = "Document {DocumentId} of project {ProjectId}: the recalculation of its opened or migrated months was not enqueued.")]
    private static partial void LogFailed(ILogger logger, Exception ex, long documentId, int projectId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Project {ProjectId}: documents {Documents} could not be enqueued for recalculation; attempt {Attempt} follows.")]
    private static partial void LogRemainder(ILogger logger, Exception ex, int projectId, string documents, int attempt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Project {ProjectId}: documents {Documents} could not be enqueued for recalculation after {Attempts} repeated attempts; nothing repeats it.")]
    private static partial void LogGivenUp(ILogger logger, Exception ex, int projectId, string documents, int attempts);
}
