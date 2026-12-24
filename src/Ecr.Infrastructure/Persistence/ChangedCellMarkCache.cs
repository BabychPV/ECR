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
/// invalidates an entry; the time limit is for what isn't in the key (a binding of a methodology).
/// ⚠ A store of its own, with a ceiling: the application's shared cache has none.
/// </remarks>
public sealed class ChangedCellMarkCache : IDisposable
{
    /// <summary>Ceiling in cells: about 50 MB at 250 B per cell.</summary>
    public const long SizeLimit = 200_000;

    /// <summary>How long an entry lives.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = SizeLimit });

    /// <summary>How many entries there are.</summary>
    public int Count => cache.Count;

    internal ChangedCells? Get(string key) => cache.TryGetValue(key, out ChangedCells? entry) ? entry : null;

    internal void Set(string key, ChangedCells entry)
        => cache.Set(key, entry, new MemoryCacheEntryOptions
        {
            // An entry above the ceiling isn't kept by the cache itself.
            Size = 1 + entry.Stored.Count + entry.Results.Count + entry.RowTexts.Sum(r => r.Value.Count),
            AbsoluteExpirationRelativeToNow = Lifetime,
        });

    /// <inheritdoc />
    public void Dispose() => cache.Dispose();
}
