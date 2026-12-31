using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.GasComposition;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Application.Security;
using Ecr.Domain.Errors;

namespace Ecr.Application.Catalogue;

/// <summary>
/// One catalogue of what the system has, for the script editor and the dataset editor (F400). It describes and never gives values.
/// </summary>
/// <remarks>
/// Asked with <c>Calculation.View</c> or <c>ReportDataset.View</c>, the rights of the two editors. Each kind also asks for the right with which
/// the thing itself is listed. Registries and permits: exactly as in <see cref="ListRegistriesHandler"/>, the right for all of them and no denial;
/// a grant for one registry opens that registry, not the list, so it opens nothing here either.
/// </remarks>
public sealed class SystemCatalogueHandler(ISystemCatalogueStore store, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Addresses in one request at most.</summary>
    public const int MaxAddresses = 50;

    private const string CalculationView = "Calculation.View";
    private const string DatasetView = "ReportDataset.View";
    private const string RegistryView = "Registry.View";

    /// <summary>Characters of the text to search at most.</summary>
    public const int MaxText = 200;

    /// <summary>A page of the things that fit, by address.</summary>
    /// <param name="text">Part of a code, an address or a name in any language.</param>
    /// <param name="kind">One of <see cref="CatalogueKinds"/>; empty - all.</param>
    /// <param name="page">Size of the page and the last address of the page before.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-REQ-0422</c> <c>catalogueKindUnknown</c>, <c>catalogueTextTooLong</c>, <c>pageSizeOutOfRange</c>.</exception>
    public async Task<CataloguePageDto> FindAsync(string? text, string? kind, CursorRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        var profile = await PermissionCheck.RequireAnyAsync(access, currentUser, [CalculationView, DatasetView], ct).ConfigureAwait(false);
        var wanted = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim();
        if (wanted is not null && !CatalogueKinds.All.Contains(wanted, StringComparer.Ordinal))
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"The catalogue has no kind '{wanted}'.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.catalogueKindUnknown",
                    ["kind"] = wanted.Length > 64 ? wanted[..64] : wanted,
                    ["kinds"] = string.Join(", ", CatalogueKinds.All),
                });
        }

        if (text?.Trim().Length > MaxText)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"The text to search is longer than {MaxText} characters.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.catalogueTextTooLong",
                    ["max"] = MaxText.ToString(CultureInfo.InvariantCulture),
                });
        }

        if (!page.IsValid)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Page size is outside 1..{CursorRequest.MaxLimit}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.pageSizeOutOfRange",
                    ["max"] = CursorRequest.MaxLimit.ToString(CultureInfo.InvariantCulture),
                });
        }

        var index = await store.IndexAsync(ct).ConfigureAwait(false);
        var ofKind = index.Entries.Values.Where(e => wanted is null || string.Equals(e.Item.Kind, wanted, StringComparison.Ordinal)).ToList();
        var sees = Sight(profile);
        var visible = ofKind.Where(sees).Select(e => e.Item).ToList();
        var term = text?.Trim();
        var found = visible
            .Where(i => string.IsNullOrEmpty(term) || i.Address.Contains(term, StringComparison.OrdinalIgnoreCase) || i.Names.Contains(term)
                        || i.OwnerNames?.Contains(term) == true)
            .OrderBy(i => i.Address, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var items = found
            .Where(i => string.IsNullOrEmpty(page.Cursor) || StringComparer.OrdinalIgnoreCase.Compare(i.Address, page.Cursor) > 0)
            .Take(page.Limit + 1)
            .ToList();
        var more = items.Count > page.Limit;
        return new CataloguePageDto(
            more ? items[..page.Limit] : items, more ? items[page.Limit - 1].Address : null, found.Count, ofKind.Count - visible.Count, index.Incomplete);
    }

    /// <summary>Fields and links of the things at the addresses, in the order asked. An address with nothing the person may see is "not found".</summary>
    /// <param name="addresses">1 to <see cref="MaxAddresses"/> addresses.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-REQ-0422</c> <c>catalogueAddressCount</c>.</exception>
    public async Task<IReadOnlyList<CatalogueDescriptionDto>> DescribeAsync(IReadOnlyList<string?>? addresses, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAnyAsync(access, currentUser, [CalculationView, DatasetView], ct).ConfigureAwait(false);
        var asked = addresses ?? [];
        if (asked.Count is 0 or > MaxAddresses)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"{asked.Count} addresses were sent, the catalogue describes 1 to {MaxAddresses} at a time.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.catalogueAddressCount",
                    ["count"] = asked.Count.ToString(CultureInfo.InvariantCulture),
                    ["limit"] = MaxAddresses.ToString(CultureInfo.InvariantCulture),
                });
        }

        var entries = (await store.IndexAsync(ct).ConfigureAwait(false)).Entries;
        var sees = Sight(profile);
        CatalogueEntry? Seen(string? address)
            => address is not null && entries.TryGetValue(address.Trim(), out var entry) && sees(entry) ? entry : null;

        var found = asked.Select(Seen).OfType<CatalogueEntry>().DistinctBy(e => e.Item.Address, StringComparer.OrdinalIgnoreCase).ToList();
        var details = await store.DetailsAsync(found, ct).ConfigureAwait(false);
        return [.. asked.Select(address => Seen(address) is { } entry && details.TryGetValue(entry.Item.Address, out var detail)
            ? new CatalogueDescriptionDto(
                address!, true, entry.Item,
                [.. detail.Fields.Select(f => f.LinksTo is null || Seen(f.LinksTo) is not null ? f : f with { LinksTo = null })],
                [.. detail.Links.Where(l => Seen(l.To) is not null)])
            : new CatalogueDescriptionDto(address ?? string.Empty, false, null, [], []))];
    }

    /// <summary>What the person sees, asked once for each right.</summary>
    private static Func<CatalogueEntry, bool> Sight(AccessProfile profile)
    {
        var calculations = PermissionCheck.IsGranted(profile, CalculationView);
        var datasets = PermissionCheck.IsGranted(profile, DatasetView);
        var registries = PermissionCheck.IsGranted(profile, RegistryView);
        var gas = PermissionCheck.IsGranted(profile, GasCompositionPermissions.View);
        return entry => entry.Item.Kind switch
        {
            CatalogueKinds.Table or CatalogueKinds.Pi => calculations || datasets,
            CatalogueKinds.MethodologyResult => calculations,
            CatalogueKinds.Registry or CatalogueKinds.Permit or CatalogueKinds.PermitTable => registries,
            CatalogueKinds.Gas => gas,
            _ => false,
        } && !entry.RegistryIds.Any(id => RegistryAccess.IsDenied(profile, id));
    }
}
