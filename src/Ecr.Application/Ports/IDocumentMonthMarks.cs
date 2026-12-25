namespace Ecr.Application.Ports;

/// <summary>
/// A change of a document that no journal of a month shows makes the results of its months out of date. The mark is written with the change,
/// and only a calculation of the month that starts later takes it away: whatever becomes of the job that the change queues (it fails for good,
/// is cancelled or lost), the old number does not look like the present one.
/// </summary>
public interface IDocumentMonthMarks
{
    /// <summary>
    /// Marks every sheet of the document in these months. Call it as the last statement of the transaction of the change: a calculation that
    /// started before the mark does not take it away. A month that was never calculated and an approved sheet get no mark.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="projectId">Its project.</param>
    /// <param name="periodKeys">Months whose numbers the change makes old.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task OnHeaderChangedAsync(long documentId, int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);
}
