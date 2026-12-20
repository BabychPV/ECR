using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Cache of the numeric part of the "Calculation results - all months of the year" summary (CRY03): number keys, the outputs aggregate with
/// a month mask and numbers without an instance - RAW facts of the document, before any access narrowing.
/// </summary>
/// <remarks>
/// ⛔ The entry key is the document, periods, current runs of each period and the fingerprint of the document instances
/// (Id, TableDefId, SheetCopyId) - see <c>CalculationResultStore.YearResultsKey</c>. The numbers of a run after it
/// became current do not change (new numbers - a new run, a new Id), and the join with instances (table, sheet
/// copy) is changed only by a version transfer or a change of sheet composition - either changes the key. So nobody invalidates the entries:
/// a stale key is simply no longer asked for, and the entry lives out its sliding window. Write cost 0: the write path does not know about the cache.
/// <para>
/// ⛔ Access: the cache holds only facts BEFORE narrowing; the handler checks rights BEFORE the read, the builder narrows AFTER - for each
/// reader separately. A narrowed view never gets into the cache.
/// </para>
/// <para>
/// ⚠ Its own store, not the application's shared <see cref="IMemoryCache"/>: the shared one has no <c>SizeLimit</c> (explanation
/// next to <c>AddMemoryCache</c> in <c>DependencyInjection.cs</c>), and here a ceiling is needed - an entry of a large document weighs
/// megabytes. The entry size is the number of fact rows in it.
/// </para>
/// </remarks>
public sealed class CalculationYearResultsCache : IDisposable
{
    /// <summary>
    /// Ceiling: 500 thousand fact rows (~75 MB at ~150 B per row) - ~20 documents of the CRY synthetic size (≈25 thousand rows
    /// per entry) or all 94 documents of the live database (≈7 thousand rows per document-year on average).
    /// </summary>
    public const long SizeLimit = 500_000;

    /// <summary>Sliding window of an entry: the year screen is opened in series, less often - the entry leaves by itself.</summary>
    public static readonly TimeSpan Sliding = TimeSpan.FromMinutes(10);

    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = SizeLimit });

    /// <summary>Entry by key or <c>null</c>.</summary>
    internal CalculationResultStore.YearResultsEntry? Get(string key) => cache.TryGetValue(key, out CalculationResultStore.YearResultsEntry? entry) ? entry : null;

    /// <summary>Puts an entry; one too large for the ceiling is not put.</summary>
    internal void Set(string key, CalculationResultStore.YearResultsEntry entry)
    {
        var size = Math.Max(1, entry.Size);
        if (size > SizeLimit)
        {
            return;
        }

        cache.Set(key, entry, new MemoryCacheEntryOptions { Size = size, SlidingExpiration = Sliding });
    }

    /// <inheritdoc />
    public void Dispose() => cache.Dispose();
}
