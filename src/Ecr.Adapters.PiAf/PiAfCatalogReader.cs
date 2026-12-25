using Ecr.Application.Errors;
using Ecr.Application.Ports;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// Reads the catalog of PI AF elements and attributes for the configurator.
/// </summary>
/// <remarks>
/// Needed so that source entity names are **chosen from a list** rather than
/// typed by hand: a typo in an AF path shows up not during
/// setup but a month later as an empty collection.
///
/// ⛔ Read-only. There are no methods here that create anything in the source database, and there
/// never will be (<c>D-44</c>, FR-11.2: "the adapter creates no artifacts in the source database").
/// </remarks>
public sealed class PiAfCatalogReader(IEnumerable<IExternalDataSource> sources, ICollectionStore store)
    : ISearchableSourceCatalogReader, IViewListingSourceCatalogReader
{
    /// <summary>How many nodes of one level make sense to show.</summary>
    /// <remarks>
    /// A person does not browse a level of a thousand nodes - they search. The ceiling here
    /// exists so that the configurator does not try to draw what cannot be
    /// used.
    /// </remarks>
    public const int MaxNodesPerLevel = 1_000;

    private const string SourceUnavailable = "ECR-INT-0503";

    /// <summary>Tree of elements of the AF database.</summary>
    /// <param name="dataSourceId">Source we read from.</param>
    /// <param name="parentPath">Node; <c>null</c> - the root.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ Traversal is **level by level**, not depth-first: an AF database is large, and a full traversal in
    /// the configurator would mean minutes of waiting on a tree in which the
    /// user will open two nodes.
    /// </remarks>
    public Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(
        int dataSourceId, string? parentPath, CancellationToken ct)
        => BrowseAsync(dataSourceId, parentPath, null, ct);

    /// <summary>Tree of AF database elements with a search the adapter can run in the query itself.</summary>
    /// <param name="dataSourceId">Source we read from.</param>
    /// <param name="parentPath">Node; <c>null</c> - the root.</param>
    /// <param name="search">Search string; <c>null</c> - no search.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⛔ A level above <see cref="MaxNodesPerLevel"/> (or truncated by the adapter itself) ends with a single
    /// <see cref="SourceCatalogKinds.Truncated"/> entry - "list truncated, refine the search", not a silently cut list.
    /// </remarks>
    public async Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(
        int dataSourceId, string? parentPath, string? search, CancellationToken ct)
    {
        var adapter = await AdapterAsync(dataSourceId, ct).ConfigureAwait(false);
        var descriptors = adapter switch
        {
            ISearchableCatalogSource searchable
                => await searchable.BrowseAsync(dataSourceId, parentPath, search, ct).ConfigureAwait(false),
            IHierarchicalCatalogSource lazy => await lazy.BrowseAsync(dataSourceId, parentPath, ct).ConfigureAwait(false),
            _ => await adapter.DiscoverAsync(dataSourceId, ct).ConfigureAwait(false),
        };

        return Level(
            descriptors.Where(d => adapter is IHierarchicalCatalogSource || d.Kind == SourceCatalogKinds.Truncated
                                   || IsChildOf(d.EntityPath, parentPath)),

            // PI-FLOW-A: templates first, then views, event templates, elements - not mixed alphabetically.
            items => items
                .OrderBy(d => SourceCatalogKinds.Rank(d.Kind ?? (d.DataType is "Element" ? SourceCatalogKinds.Element : null)))
                .ThenBy(d => d.Code, StringComparer.Ordinal));
    }

    /// <summary>
    /// ✎ debts-1216: whether the connection adapter lists root views. An adapter with no concept of views (does not implement <see cref="IViewListingCatalogSource"/>
    /// ) - <c>true</c>: its catalog has no views, "none" is the truth here.
    /// </summary>
    /// <param name="dataSourceId">Connection.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<bool> ListsViewsAsync(int dataSourceId, CancellationToken ct)
        => await AdapterAsync(dataSourceId, ct).ConfigureAwait(false) is not IViewListingCatalogSource views
           || await views.ListsViewsAsync(dataSourceId, ct).ConfigureAwait(false);
    /// <summary>"Level truncated" marker (<see cref="SourceCatalogKinds.Truncated"/>): the caption says how many are shown.</summary>
    /// <param name="shown">How many level entries are shown.</param>
    public static SourceEntityDescriptor TruncatedMarker(int shown)
        => new(
            SourceCatalogKinds.TruncatedCode,
            shown.ToString(System.Globalization.CultureInfo.InvariantCulture),
            null,
            null,
            null,
            null,
            SourceCatalogKinds.Truncated);

    /// <summary>
    /// Catalog level: ordered entries, no more than <see cref="MaxNodesPerLevel"/>, and ONE truncation marker
    /// last - if truncated by the adapter or the ceiling here.
    /// </summary>
    private static List<SourceEntityDescriptor> Level(
        IEnumerable<SourceEntityDescriptor> descriptors,
        Func<IEnumerable<SourceEntityDescriptor>, IEnumerable<SourceEntityDescriptor>> order)
    {
        var truncated = false;
        var items = new List<SourceEntityDescriptor>();

        foreach (var descriptor in descriptors)
        {
            if (descriptor.Kind == SourceCatalogKinds.Truncated)
            {
                truncated = true;
            }
            else
            {
                items.Add(descriptor);
            }
        }

        var shown = order(items).Take(MaxNodesPerLevel).ToList();

        if (truncated || items.Count > MaxNodesPerLevel)
        {
            shown.Add(TruncatedMarker(shown.Count));
        }

        return shown;
    }

    /// <summary>Attributes of an element together with their UOM.</summary>
    /// <param name="dataSourceId">Source we read from.</param>
    /// <param name="elementPath">Element whose attributes are needed.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// UOM is mandatory in the result: the source unit is "the most frequent source of
    /// silent number discrepancies" (FR-16.9), and it must be visible already
    /// at setup, not at reconciliation.
    /// <para>
    /// ⚠ An attribute without a UOM is returned with <c>SourceUnitSymbol = null</c> -
    /// the absence of a unit is **visible**. A silently substituted dimensionless unit
    /// would look like a deliberate decision by whoever configured it.
    /// </para>
    /// </remarks>
    public Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(
        int dataSourceId, string elementPath, CancellationToken ct)
        => AttributesAsync(dataSourceId, elementPath, null, ct);

    /// <summary>Attributes of an element with a search the adapter can run in the query itself.</summary>
    /// <param name="dataSourceId">Source we read from.</param>
    /// <param name="elementPath">Element whose attributes are needed.</param>
    /// <param name="search">Search string; <c>null</c> - no search.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(
        int dataSourceId, string elementPath, string? search, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(elementPath);

        var adapter = await AdapterAsync(dataSourceId, ct).ConfigureAwait(false);

        if (adapter is ISearchableCatalogSource searchable)
        {
            return Level(
                await searchable.AttributesAsync(dataSourceId, elementPath, search, ct).ConfigureAwait(false),
                items => items.OrderBy(d => d.Code, StringComparer.Ordinal));
        }

        if (adapter is IHierarchicalCatalogSource lazy)
        {
            return Level(
                await lazy.AttributesAsync(dataSourceId, elementPath, ct).ConfigureAwait(false),
                items => items.OrderBy(d => d.Code, StringComparer.Ordinal));
        }

        var descriptors = await adapter.DiscoverAsync(dataSourceId, ct).ConfigureAwait(false);

        return Level(
            descriptors
                .Where(d => d.Kind == SourceCatalogKinds.Truncated
                            || (d.DataType is not "Element"
                                && string.Equals(d.EntityPath, elementPath, StringComparison.OrdinalIgnoreCase))),
            items => items.OrderBy(d => d.Code, StringComparer.Ordinal));
    }

    /// <summary>Adapter chosen by the source transport.</summary>
    private async Task<IExternalDataSource> AdapterAsync(
        int dataSourceId, CancellationToken ct)
    {
        var source = await store.FindDataSourceAsync(dataSourceId, ct).ConfigureAwait(false)
                     ?? throw new BusinessRuleException(
                         SourceUnavailable,
                         $"Джерело {dataSourceId} не існує або вимкнене.",
                         new Dictionary<string, object?>
                         {
                             // The same key as SqlDataSource.cs/CollectionRunner.cs:
                             // the same fact "the source does not exist or is disabled".
                             ["messageKey"] = "err.ECR-INT-0503.sourceMissing",
                             ["dataSourceId"] = dataSourceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                         });

        // Transport is a setting, not a code branch (FR-11.2): the catalog is read by the same
        // adapter that will later collect the data. Otherwise the configurator
        // would show a list some of whose entries are not collectable.
        return sources.FirstOrDefault(s => s.Transport == source.Transport)
               ?? throw new BusinessRuleException(
                   SourceUnavailable,
                   $"Транспорт {source.Transport} не зареєстровано.",
                   new Dictionary<string, object?>
                   {
                       // The same key as CollectionRunner.cs.
                       ["messageKey"] = "err.ECR-INT-0503.transportNotRegistered",
                       ["transport"] = source.Transport.ToString(),
                   });
    }

    /// <summary>Whether the node is a direct child of the parent (not a grandchild).</summary>
    /// <remarks>
    /// The root has no filter (the adapter's flat catalog is already root-level). Comparison
    /// is case-insensitive: AF does not distinguish case in names. A child is
    /// exactly one non-empty segment after <c>parent\</c>.
    /// </remarks>
    private static bool IsChildOf(string? path, string? parentPath)
    {
        if (string.IsNullOrWhiteSpace(parentPath))
        {
            return true;
        }

        var prefix = parentPath.TrimEnd('\\') + "\\";

        return path is not null
               && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
               && path.Length > prefix.Length
               && path.IndexOf('\\', prefix.Length) < 0;
    }
}

/// <summary>
/// Hierarchical catalog that runs the search in the source query itself (review #1089: a node was truncated by the ceiling BEFORE
/// the in-memory filter, and the sought item beyond the ceiling was not found).
/// </summary>
public interface ISearchableCatalogSource : IHierarchicalCatalogSource
{
    /// <summary>Direct children of a node filtered by the search; <c>null</c> - the root.</summary>
    public Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(
        int dataSourceId, string? parentPath, string? search, CancellationToken ct);

    /// <summary>Attributes of an element filtered by the search.</summary>
    public Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(
        int dataSourceId, string elementPath, string? search, CancellationToken ct);
}

/// <summary>
/// ✎ debts-1216 (review #1274 LOW): an adapter whose catalog root contains views only if the driver returns them (PI SQL Client:
/// ODBC metadata <c>Views</c>); <c>false</c> - views are unknown, not absent.
/// </summary>
public interface IViewListingCatalogSource
{
    /// <summary><c>true</c> - root views are listed.</summary>
    /// <param name="dataSourceId">Connection.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> ListsViewsAsync(int dataSourceId, CancellationToken ct);
}