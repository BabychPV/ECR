using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;

namespace Ecr.Adapters.PiAf;

/// <summary>Batch reading and read-ahead (performance audit P7).</summary>
public sealed partial class CollectionRunner
{
    /// <summary>How many batch reads of one run go concurrently when the source has no ceiling set.</summary>
    /// <remarks>
    /// Four concurrent requests at an RTT of 100-300 ms give a 30-day hourly catch-up (720 intervals)
    /// a minute or two instead of hours, remaining a single "ordinary" client for the PI Web API (PI AF degrades for all
    /// clients, see <see cref="MaxPointsPerRequest"/>). Quartz may run several runs of different entities
    /// in parallel - the limit applies to each run separately.
    /// </remarks>
    public const int DefaultMaxParallelReads = 4;

    /// <summary>Limit of concurrent reads of a source run: <c>ext.DataSource.MaxParallel</c>, otherwise the default.</summary>
    /// <remarks>
    /// ⛔ Previously the connection field "Max parallelism" was validated (1..32) and stored, but the collector did not
    /// read it - always 4. Now a run of source X keeps no more than X.MaxParallel reads on the network. Sequential
    /// adapters (Sql, PiSqlClient - without <see cref="IBatchCollectionSource"/>) read one request at a time, i.e.
    /// do not exceed the ceiling for any value ≥ 1: they cannot be parallelized here - the adapter uses the same
    /// <c>DbContext</c> of the run (<c>FindDataSourceAsync</c>).
    /// </remarks>
    internal static int ParallelReadsOf(DataSource source)
        => source.MaxParallel > 0 ? source.MaxParallel : DefaultMaxParallelReads;

    /// <summary>How much of the attribute has been read in the current interval.</summary>
    /// <param name="path">Attribute path.</param>
    /// <param name="cursor">Start of the interval.</param>
    private sealed class PathCursor(string path, DateTime cursor)
    {
        public string Path { get; } = path;

        /// <summary>First UNread moment (bound ≥, see <see cref="Carried"/>).</summary>
        public DateTime Cursor { get; set; } = cursor;

        /// <summary>Points with timestamps ≥ cursor that were already read by the previous page.</summary>
        public Dictionary<DateTime, int> Carried { get; set; } = [];

        public int Pages { get; set; }

        /// <summary>
        /// Timestamps the source returned for the chunk (D-462): the basis for deleting vanished points; <c>null</c> - not tracked.
        /// </summary>
        public HashSet<DateTime>? Seen { get; set; }

        /// <summary>Too many timestamps (<see cref="CollectionRunnerOptions.MaxTrackedTimestamps"/>): no per-chunk deletion.</summary>
        public bool Untracked { get; set; }

        /// <summary>
        /// ✎ Audit 31.10 (G1/G5/G6): why the chunk response is not valid proof that points are absent (a timestamp outside
        /// the chunk - a sign of a time zone shift; fallback address; a response with gaps or only errors); <c>null</c> -
        /// valid. What was read is saved, deletion of vanished points per chunk is not.
        /// </summary>
        public string? RemovalUnsafe { get; set; }
    }

    /// <summary>One round of batch reading: a page of each attribute from its cursor.</summary>
    /// <remarks>
    /// ⚠ Requests are built BEFORE the first <c>await</c>: cursors are read at the moment
    /// of the call, not when the network's turn comes.
    /// ⚠ A whole-adapter failure is a failure of every attribute of the round with the same
    /// classification as in <see cref="ReadAsync"/> (<see cref="Refused"/>):
    /// authentication separately (<c>H-20</c>), catalog code - its own, the rest -
    /// "source unavailable". Cancellation propagates.
    /// </remarks>
    private async Task<IReadOnlyList<ReadOutcome>> ReadRoundAsync(
        IBatchCollectionSource batch,
        DataSource dataSource,
        int sourceEntityId,
        IReadOnlyList<PathCursor> cursors,
        DateTime toUtc,
        IReadOnlyDictionary<string, string> elementIds,
        CancellationToken ct)
    {
        var requests = cursors
            .Select(c => new CollectionRequest(
                dataSource.Id, sourceEntityId, c.Path, c.Cursor, toUtc, MaxPointsPerRequest)
            {
                ElementId = elementIds.GetValueOrDefault(c.Path),
            })
            .ToList();

        if (requests.Count == 0)
        {
            return [];
        }

        try
        {
            // source-test-hang: WaitAsync - the run limit returns control even if the adapter ignores the token.
            var items = await batch.ReadBatchAsync(dataSource, requests, ct).WaitAsync(ct).ConfigureAwait(false);

            return items.Count == requests.Count
                ? [.. items.Select(Outcome)]
                : throw new InvalidOperationException(
                    $"Адаптер повернув {items.Count} відповідей на {requests.Count} запитів.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var failed = Outcome(new BatchReadItem(null, ex));
            return [.. requests.Select(_ => failed)];
        }
    }

    private ReadOutcome Outcome(BatchReadItem item) => item switch
    {
        { Collected: { } collected } => new ReadOutcome(collected, null, null),
        // ⛔ The same classification as in ReadAsync: authentication separately, the
        // catalog code - with its own code and key, a raw exception - 0503.
        { Error: { } ex } => Refused(ex),
        _ => new ReadOutcome(null, SourceUnavailable, null),
    };

    /// <summary>First rounds of the following intervals, started ahead - no more than the given number.</summary>
    /// <remarks>
    /// ⚠ Only reading from the source goes ahead. Saving, coverage, mapping
    /// pause and the failure decision stay, as before, interval by interval in
    /// the run's thread: the storage is one <c>DbContext</c>, and there are no parallel calls
    /// to it here. What was read ahead for an interval the run
    /// never reached (failure, clock) is simply discarded - coverage for it
    /// is not written.
    /// <para>
    /// At most <c>limit</c> requests are on the network at once: <see cref="Take"/>
    /// keeps the current interval and <c>limit - 1</c> following ones running, and
    /// the tails of the current one are read once its first round has finished.
    /// </para>
    /// </remarks>
    private sealed class ReadAhead(
        int count,
        int limit,
        Func<int, CancellationToken, (List<PathCursor> Cursors, Task<IReadOnlyList<ReadOutcome>> Round)> start,
        CancellationToken runToken)
        : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(runToken);
        private readonly Dictionary<int, (List<PathCursor> Cursors, Task<IReadOnlyList<ReadOutcome>> Round)> started = [];
        private int next;

        /// <summary>First round of interval <paramref name="index"/>; the following ones are started ahead.</summary>
        public (List<PathCursor> Cursors, Task<IReadOnlyList<ReadOutcome>> Round) Take(int index)
        {
            next = Math.Max(next, index);

            for (; next < count && next < index + limit; next++)
            {
                started[next] = start(next, stop.Token);
            }

            var taken = started[index];
            started.Remove(index);
            return taken;
        }

        /// <summary>Cancels and awaits what was read ahead but not reached by the run.</summary>
        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync().ConfigureAwait(false);

            foreach (var (_, round) in started.Values)
            {
                try
                {
                    await round.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // That is exactly what was asked: read-ahead is no longer needed.
                }
            }

            started.Clear();
            stop.Dispose();
        }
    }
}
