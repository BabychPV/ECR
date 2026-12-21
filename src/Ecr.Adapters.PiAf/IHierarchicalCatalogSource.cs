using Ecr.Application.Ports;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// An adapter that can read the source catalog lazily - level by level, for
/// the requested node, rather than the whole AF at once via <see cref="IExternalDataSource.DiscoverAsync"/>.
/// </summary>
public interface IHierarchicalCatalogSource
{
    /// <summary>Direct child elements of a node; <c>null</c> - the root of the AF database.</summary>
    public Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(
        int dataSourceId, string? parentPath, CancellationToken ct);

    /// <summary>Attributes of an element with the source UOM.</summary>
    public Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(
        int dataSourceId, string elementPath, CancellationToken ct);
}
