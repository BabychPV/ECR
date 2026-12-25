using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Recalculation;

/// <summary>
/// Numbers of the year that do not match a month that is being submitted: they are kept in the first month, and the job of the edit that should
/// have renewed them has failed or was lost. Nothing else would ask for them again.
/// </summary>
/// <param name="Reader">The month that keeps them.</param>
/// <param name="Sources">The columns of the submitted month they are made of.</param>
public sealed record OldYearNumbers(PeriodKey Reader, IReadOnlyList<CrossPeriodSource> Sources)
{
    /// <summary>
    /// The same for a queue that keeps its jobs outside the transaction, once the submission is saved. Never throws: the sheet is submitted, and
    /// a queue that does not answer must not make that an error. The numbers stay old then, and the log names them.
    /// </summary>
    /// <remarks>No cancellation token on purpose: a person who closes the page after the commit must not lose the job of a saved submission.</remarks>
    /// <param name="jobs">Queue.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="logger">Log; <c>null</c> - tests.</param>
    internal async Task EnqueueAfterCommitAsync(IBackgroundJobScheduler jobs, long documentId, ILogger? logger)
    {
        try
        {
            await EnqueueAsync(jobs, documentId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (logger is not null)
            {
                OldYearNumbersLog.NotQueued(logger, ex, documentId, Reader.Value);
            }
        }
    }

    /// <summary>Queues the job of formulas an edit of these columns would have queued; it joins one that waits already.</summary>
    /// <param name="jobs">Queue.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task EnqueueAsync(IBackgroundJobScheduler jobs, long documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        return jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
            FormulaRecalculationTarget.OfDocument(documentId, createdByUserId: null),
            new
            {
                DocumentId = documentId,
                TableInstanceId = 0L,
                PeriodKey = Reader.Value,
                Cells = Sources
                    .Select(s => new
                    {
                        RowId = 0L, s.ColumnDefId, s.TableDefId, SourcePeriod = s.SourceSequence, s.OwnerInput, PeriodKey = Reader.Value, OfEdit = true,
                    })
                    .ToList(),
            },
            ct);
    }
}

/// <summary>The log of <see cref="OldYearNumbers"/>.</summary>
/// <remarks>⛔ Not in the record itself: the generator of the log methods fails in a record, and with it every log method of the project.</remarks>
internal static partial class OldYearNumbersLog
{
    [LoggerMessage(Level = LogLevel.Error,
        Message = "The sheet is submitted, but the recalculation of the numbers of the year was not queued (document {DocumentId}, month {PeriodKey}): they stay old. Recalculate the document.")]
    public static partial void NotQueued(ILogger logger, Exception exception, long documentId, int periodKey);
}
