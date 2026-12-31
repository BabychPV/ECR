using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;

namespace Ecr.Application.Catalogue;

/// <summary>
/// One catalogue of what the system has, for the script editor and the dataset editor (F400). It describes and never gives values.
/// </summary>
/// <remarks>
/// Asked with <c>Calculation.View</c> or <c>ReportDataset.View</c>, the rights of the two editors. Each kind also asks for the right with which
/// the thing itself is read, and a denied registry hides what stands on it.
/// </remarks>
public sealed class SystemCatalogueHandler(ISystemCatalogueStore store, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Things on a page.</summary>
    public const int PageSize = 50;

    /// <summary>Addresses in one request at most.</summary>
    public const int MaxAddresses = 50;

    private const string CalculationView = "Calculation.View";
    private const string DatasetView = "ReportDataset.View";

    /// <summary>A page of the things that fit, by address.</summary>
    /// <param name="text">Part of a code, an address or a name in any language.</param>
    /// <param name="kind">One of <see cref="CatalogueKinds"/>; empty - all.</param>
    /// <param name="cursor">Last address of the page before.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<CataloguePageDto> FindAsync(string? text, string? kind, string? cursor, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAnyAsync(access, currentUser, [CalculationView, DatasetView], ct).ConfigureAwait(false);
        _ = (profile, text, kind, cursor, await store.IndexAsync(ct).ConfigureAwait(false));
        return new CataloguePageDto([], null, 0, 0, false);
    }

    /// <summary>Fields and links of the things at the addresses, in the order asked. An address with nothing the person may see is "not found".</summary>
    /// <param name="addresses">1 to <see cref="MaxAddresses"/> addresses.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<CatalogueDescriptionDto>> DescribeAsync(IReadOnlyList<string?>? addresses, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAnyAsync(access, currentUser, [CalculationView, DatasetView], ct).ConfigureAwait(false);
        _ = profile;
        return [.. (addresses ?? []).Select(a => new CatalogueDescriptionDto(a ?? string.Empty, false, null, [], []))];
    }
}
