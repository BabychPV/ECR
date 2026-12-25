using Ecr.Domain.Entities.External;

namespace Ecr.Application.Ports;

/// <summary>
/// An adapter that answers many time windows of one source with few questions: windows of the same tag share the points that are read.
/// </summary>
/// <remarks>
/// A port of its own, like <see cref="ITemplateElementExpansionSource"/>: an adapter without it is asked for one window after another through
/// <see cref="IExternalDataSource.ReadWindowAsync"/>. The source is passed in ready, because the questions run at the same time and the store of
/// the adapter is one database context for the job.
/// </remarks>
public interface IWindowBatchSource
{
    /// <summary>Reads the windows; one answer for each request, in the same order.</summary>
    /// <param name="source">The source, active, already read by the caller.</param>
    /// <param name="requests">Windows of this source, of any tags.</param>
    /// <param name="atOnce">How many questions may be open at the source at the same time.</param>
    /// <param name="ct">Cancellation; it comes out as an exception, not as an answer.</param>
    public Task<IReadOnlyList<WindowReadItem>> ReadWindowsAsync(
        DataSource source, IReadOnlyList<WindowRequest> requests, int atOnce, CancellationToken ct);
}

/// <summary>The answer to one window.</summary>
/// <param name="Result">The folded window.</param>
/// <param name="Error">The refusal <see cref="IExternalDataSource.ReadWindowAsync"/> would have thrown; <c>null</c> - there is a result.</param>
public sealed record WindowReadItem(WindowResult? Result, Exception? Error);
