using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Catalogue;

/// <summary>
/// Definitions of the catalogue for <see cref="Lifetime"/>, at most <see cref="MaxUnits"/> of them (a thing, a field or a link is one). Nothing
/// of a person is kept here. What does not fit is read again.
/// </summary>
public sealed class SystemCatalogueCache : IDisposable
{
    /// <summary>A changed definition is seen after this time at the latest.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    /// <summary>Things, fields and links kept at most.</summary>
    public const int MaxUnits = 100_000;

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
    public void Dispose() => _kept.Dispose();
}
