using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Catalogue;

/// <summary>
/// Definitions of the catalogue for <see cref="Lifetime"/>, at most <see cref="MaxUnits"/> of them (a thing, a field or a link is one). Nothing
/// of a person is kept here. What does not fit is read again. Details are read by a list that may be as old as that itself: twice the time at most.
/// </summary>
public sealed class SystemCatalogueCache : IDisposable
{
    /// <summary>A changed list is seen after this time, changed fields and links after twice this time at the latest.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    /// <summary>Things, fields and links kept at most.</summary>
    public const int MaxUnits = 100_000;

    /// <summary>One reading of the list at a time: whoever comes meanwhile waits and takes what was read.</summary>
    public SemaphoreSlim Reading { get; } = new(1, 1);

    private readonly MemoryCache _kept = new(new MemoryCacheOptions { SizeLimit = MaxUnits });

    /// <summary>What is kept under the key.</summary>
    /// <typeparam name="T">Type of the value.</typeparam>
    /// <param name="key">Key.</param>
    public T? Get<T>(string key)
        where T : class
        => _kept.TryGetValue(key, out T? value) ? value : null;

    /// <summary>Keeps the value.</summary>
    /// <param name="key">Key.</param>
    /// <param name="value">Value.</param>
    /// <param name="units">How many things, fields and links it holds.</param>
    public void Set(string key, object value, int units)
        => _kept.Set(key, value, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Lifetime, Size = units + 1 });

    /// <inheritdoc />
    public void Dispose()
    {
        _kept.Dispose();
        Reading.Dispose();
    }
}
