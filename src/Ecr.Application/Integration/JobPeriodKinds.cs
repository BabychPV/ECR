using Ecr.Application.Ports;

namespace Ecr.Application.Integration;

/// <summary>
/// The kind of the periods of the documents whose jobs name a period: 202602 is February or the second quarter, and the stored message does not say
/// which. For one request; one command for a job and for a page of jobs, and none when no message names a period.
/// </summary>
/// <param name="periods">Periods; <c>null</c> - factories of tests, the kind is not known.</param>
internal sealed class JobPeriodKinds(IPeriodStore? periods)
{
    private readonly Dictionary<long, string?> _kinds = [];

    /// <summary>Reads the kinds for all the jobs at once.</summary>
    /// <param name="jobs">Stored message and document of each job.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task ReadAsync(IEnumerable<(string? Message, long? DocumentId)> jobs, CancellationToken ct)
    {
        if (periods is null)
        {
            return;
        }

        var ids = jobs
            .Where(j => j.DocumentId is { } id && id > 0 && !_kinds.ContainsKey(id) && JobMonthsByRight.NamesMonths(j.Message))
            .Select(j => j.DocumentId!.Value).Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var found = await periods.FindPeriodKindsAsync(ids, ct).ConfigureAwait(false);
        foreach (var id in ids)
        {
            // A document deleted after its job has no kind any more: its periods are written as months.
            _kinds[id] = found.TryGetValue(id, out var kind) ? kind.ToString() : null;
        }
    }

    /// <summary>Name of the <c>PeriodKind</c> for a message; <c>null</c> - not known, or the message names no period.</summary>
    /// <param name="message">Stored message (or stored error) of the job.</param>
    /// <param name="documentId">Document of the job.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<string?> OfAsync(string? message, long? documentId, CancellationToken ct)
    {
        await ReadAsync([(message, documentId)], ct).ConfigureAwait(false);
        return documentId is { } id ? _kinds.GetValueOrDefault(id) : null;
    }
}
