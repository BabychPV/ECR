namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The average start delay of all jobs of the last day, kept for a minute. Every open "Jobs" page asks for it every ten seconds, it reads a day of
/// jobs, and it is the same for everyone who may see all jobs.
/// </summary>
/// <remarks>
/// One value of the process and one search at a time: who asks meanwhile waits and takes its answer. A search that fails leaves nothing behind.
/// The average of the own jobs of a person is not kept here: it is another number for each person.
/// </remarks>
// A SemaphoreSlim whose AvailableWaitHandle is never asked for holds nothing to dispose of.
#pragma warning disable CA1001
public sealed class JobStartDelayCache
{
    /// <summary>How long the value is used.</summary>
    public static readonly TimeSpan Life = TimeSpan.FromSeconds(60);

    private sealed record Entry(DateTime At, double? Value);

    private readonly SemaphoreSlim _gate = new(1, 1);

    private Entry? _entry;

    /// <summary>The kept value, or the one that is read now.</summary>
    /// <param name="utcNow">Now (UTC), by the clock of the caller.</param>
    /// <param name="read">Reads the value.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Milliseconds; null if nothing has started in the last day.</returns>
    public async Task<double?> GetAsync(DateTime utcNow, Func<CancellationToken, Task<double?>> read, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(read);

        if (Fresh(utcNow) is { } kept)
        {
            return kept.Value;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Fresh(utcNow) is { } readMeanwhile)
            {
                return readMeanwhile.Value;
            }

            var value = await read(ct).ConfigureAwait(false);
            Volatile.Write(ref _entry, new Entry(utcNow, value));

            return value;
        }
        finally
        {
            _gate.Release();
        }
    }

    // A clock that differs by less than the life of the value, either way: who waited at the gate has read the time before the value was read.
    private Entry? Fresh(DateTime utcNow)
        => Volatile.Read(ref _entry) is { } entry && (utcNow - entry.At).Duration() < Life ? entry : null;
}
#pragma warning restore CA1001
