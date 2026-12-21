using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// An adapter that reads several attributes in one request to the source (P7).
/// </summary>
/// <remarks>
/// ⚠ An optional capability, not a change to <see cref="IExternalDataSource"/>:
/// <see cref="CollectionRunner"/> checks it via <c>is</c> and for an adapter
/// without it stays on sequential <see cref="IExternalDataSource.ReadAsync"/>.
/// This way batch reading touches neither the application port nor
/// <c>PiSqlClientDataSource</c>.
/// <para>
/// ⛔ The implementation does NOT go to <see cref="ICollectionStore"/>: the collector calls this
/// method in parallel with its own writes to the store, and the store is one
/// <c>DbContext</c> per run, which does not tolerate parallel calls. So
/// the source is passed in ready.
/// </para>
/// </remarks>
public interface IBatchCollectionSource
{
    /// <summary>Reads all requests; the result is one per request, in the same order.</summary>
    /// <param name="source">Source, already read by the collector.</param>
    /// <param name="requests">Requests; different time bounds are allowed.</param>
    /// <param name="ct">Cancellation - propagates as an exception, not a result.</param>
    /// <returns>What was read or a failure for each request separately.</returns>
    public Task<IReadOnlyList<BatchReadItem>> ReadBatchAsync(
        DataSource source, IReadOnlyList<CollectionRequest> requests, CancellationToken ct);
}

/// <summary>Outcome of one request from the batch.</summary>
/// <param name="Collected">What was read - with the same semantics as in <see cref="IExternalDataSource.ReadAsync"/>.</param>
/// <param name="Error">
/// The exception with which <see cref="IExternalDataSource.ReadAsync"/> would have failed on
/// this request; <c>null</c> if <paramref name="Collected"/> is filled.
/// </param>
/// <remarks>
/// ⚠ A failure as a value, not an exception: the failure of one attribute of the batch must not
/// bring down its neighbors, read by the same request.
/// </remarks>
public sealed record BatchReadItem(CollectionResult? Collected, Exception? Error);
