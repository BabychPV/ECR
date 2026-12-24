using System.Collections.Concurrent;
using System.Globalization;
using Ecr.Application.Ports;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// What a read of the changed cells of a submitted sheet found, shared by everybody who sees the same columns: the sheet is opened by many
/// people, and changes only when a source or a calculation writes.
/// </summary>
/// <remarks>
/// ⛔ The key holds the months with their submissions, the columns the reader sees (rights are applied BEFORE the read), how many records of
/// the journal came since and the present runs (<c>AuditReader.ChangedCellMarks</c>). Whatever changes a number changes the key, so nobody
/// invalidates an entry; the rows and the bindings of the sheet are in the key too. On a sheet with a rule in a binding an answer is given
/// only while the document has the same number of records in the whole year: a rule may ask for a column that a year sheet keeps in another
/// month. The other sheets don't care about entries in months that aren't submitted.
/// Of those who ask at the same moment one reads, the others wait for that answer (<see cref="GetOrReadAsync"/>).
/// ⚠ A store of its own, with a ceiling: the application's shared cache has none.
/// </remarks>
public sealed class ChangedCellMarkCache : IDisposable
{
    /// <summary>Ceiling in cells: about 50 MB at 250 B per cell; texts weigh in addition (<see cref="CharactersPerCell"/>).</summary>
    public const long SizeLimit = 200_000;

    /// <summary>So many characters of a text take the memory of one cell.</summary>
    private const int CharactersPerCell = 125;

    /// <summary>How long an entry lives.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = SizeLimit });

    /// <summary>Reads that are going on; as many as there are requests, each takes itself out.</summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ChangedCells>> reads = new(StringComparer.Ordinal);

    /// <summary>How many entries there are.</summary>
    public int Count => cache.Count;

    /// <summary>The kept answer; or that of the one who is reading it now; or the caller reads it for everybody.</summary>
    /// <param name="key">What the answer depends on, asked by this caller just now.</param>
    /// <param name="yearRecords">Journal records of the document in the year, asked just now too; 0 for a sheet without rules.</param>
    /// <param name="read">The read.</param>
    /// <param name="ct">Cancellation of this caller.</param>
    /// <remarks>
    /// A reader who goes away takes nobody along: one of those who wait reads instead. A read that fails fails for all who wait for it,
    /// or ten people would repeat a read that is too slow; the next one who asks tries again.
    /// </remarks>
    internal async Task<ChangedCells> GetOrReadAsync(
        string key, long yearRecords, Func<Task<ChangedCells>> read, CancellationToken ct)
    {
        var place = string.Create(CultureInfo.InvariantCulture, $"{key}:{yearRecords}");
        while (true)
        {
            if (Get(key, yearRecords) is { } known)
            {
                return known;
            }

            var own = new TaskCompletionSource<ChangedCells>(TaskCreationOptions.RunContinuationsAsynchronously);
            var going = reads.GetOrAdd(place, own);
            if (ReferenceEquals(going, own))
            {
                return await ReadForAllAsync(key, yearRecords, place, own, read, ct).ConfigureAwait(false);
            }

            try
            {
                return await going.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The one who read has gone; the next round finds another one, or reads.
            }
        }
    }

    private async Task<ChangedCells> ReadForAllAsync(
        string key, long yearRecords, string place, TaskCompletionSource<ChangedCells> own, Func<Task<ChangedCells>> read, CancellationToken ct)
    {
        try
        {
            // The answer may have been kept between the look and the place in the list.
            var answer = Get(key, yearRecords);
            if (answer is null)
            {
                answer = await read().ConfigureAwait(false);
                Set(key, answer, yearRecords);
            }

            reads.TryRemove(new KeyValuePair<string, TaskCompletionSource<ChangedCells>>(place, own));
            own.SetResult(answer);
            return answer;
        }
        catch (Exception failure)
        {
            // Out of the list before the others wake, or they would find it again.
            reads.TryRemove(new KeyValuePair<string, TaskCompletionSource<ChangedCells>>(place, own));
            if (ct.IsCancellationRequested || failure is OperationCanceledException)
            {
                own.TrySetCanceled(CancellationToken.None);
            }
            else if (own.TrySetException(failure))
            {
                _ = own.Task.Exception; // Seen, also when nobody waits.
            }

            throw;
        }
    }

    internal ChangedCells? Get(string key, long yearRecords)
        => cache.TryGetValue(key, out Kept? kept) && kept is not null && kept.YearRecords == yearRecords ? kept.Answer : null;

    internal void Set(string key, ChangedCells entry, long yearRecords = 0)
        => cache.Set(key, new Kept(entry, yearRecords), new MemoryCacheEntryOptions
        {
            // An entry above the ceiling isn't kept by the cache itself.
            Size = SizeOf(entry),
            AbsoluteExpirationRelativeToNow = Lifetime,
        });

    /// <inheritdoc />
    public void Dispose() => cache.Dispose();

    private static long SizeOf(ChangedCells answer)
    {
        var toCheck = answer.ResultsToCheck ?? [];
        var cells = answer.Stored.Count + answer.Results.Count + toCheck.Count + answer.RowTexts.Sum(r => (long)r.Value.Count);
        var characters = answer.Stored.Sum(c => (long)(c.SubmittedValue?.Length ?? 0))
                         + answer.Results.Sum(r => (long)r.MatchJson.Length)
                         + toCheck.Sum(r => (long)r.MatchJson.Length)
                         + answer.RowTexts.Sum(r => r.Value.Values.Sum(text => (long)(text?.Length ?? 0)));
        return 1 + cells + (characters / CharactersPerCell);
    }

    /// <param name="Answer">The answer.</param>
    /// <param name="YearRecords">Journal records of the year when it was read; 0 for a sheet without rules.</param>
    private sealed record Kept(ChangedCells Answer, long YearRecords);
}
