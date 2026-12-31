using Ecr.Application.Catalogue;

namespace Ecr.Application.Ports;

/// <summary>A thing of the catalogue with what the rights are asked for. The same for everybody.</summary>
/// <param name="Item">The thing.</param>
/// <param name="DefinitionId">Table, registry, calculation or version of a methodology, by the kind.</param>
/// <param name="RegistryIds">Registries behind the thing: a denial of any of them hides it.</param>
public sealed record CatalogueEntry(CatalogueItemDto Item, int DefinitionId, IReadOnlyList<int> RegistryIds);

/// <summary>All things of the system.</summary>
/// <param name="Entries">Things by address, the case of an address does not matter.</param>
/// <param name="Incomplete">A kind has more definitions than the limit.</param>
public sealed record CatalogueIndex(IReadOnlyDictionary<string, CatalogueEntry> Entries, bool Incomplete);

/// <summary>Fields and links of a thing. The same for everybody: links to things a person may not see are still in it.</summary>
/// <param name="Fields">Fields.</param>
/// <param name="Links">Links.</param>
public sealed record CatalogueDetail(IReadOnlyList<CatalogueFieldDto> Fields, IReadOnlyList<CatalogueLinkDto> Links);

/// <summary>
/// Definitions of everything the system has, without values and without rights. What a person may see is decided by the caller, on every
/// request, so that what is kept for one never answers another.
/// </summary>
public interface ISystemCatalogueStore
{
    /// <summary>All things.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<CatalogueIndex> IndexAsync(CancellationToken ct);

    /// <summary>Fields and links of the things, by address. The number of commands does not depend on the number of things.</summary>
    /// <param name="entries">Things of the index.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyDictionary<string, CatalogueDetail>> DetailsAsync(IReadOnlyCollection<CatalogueEntry> entries, CancellationToken ct);
}
