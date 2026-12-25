using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Recalculation;

/// <summary>
/// Numbers of the year that do not match a month that is being submitted: they are kept in the first month, and the job of the edit that should
/// have renewed them has failed or was lost. Nothing else would ask for them again.
/// </summary>
/// <param name="Reader">The month that keeps them.</param>
/// <param name="Sources">The columns of the submitted month they are made of.</param>
public sealed record OldYearNumbers(PeriodKey Reader, IReadOnlyList<CrossPeriodSource> Sources)
{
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
