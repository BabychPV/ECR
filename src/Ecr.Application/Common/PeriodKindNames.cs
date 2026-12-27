using Ecr.Application.Ports;

namespace Ecr.Application.Common;

/// <summary>
/// J17: the kinds of the periods for a page of rows about many documents. 202602 is February or the second quarter, and the key does not say which.
/// </summary>
internal static class PeriodKindNames
{
    /// <summary>Names of the kinds by document, in one command for the page; none for an empty page.</summary>
    /// <param name="periods">Periods; <c>null</c> - factories of tests, no kind is known.</param>
    /// <param name="documentIds">Documents of the rows; one that is gone is not in the answer.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<IReadOnlyDictionary<long, string>> OfAsync(IPeriodStore? periods, IEnumerable<long> documentIds, CancellationToken ct)
    {
        List<long> ids = [.. documentIds.Distinct()];
        return periods is null || ids.Count == 0
            ? new Dictionary<long, string>()
            : (await periods.FindPeriodKindsAsync(ids, ct).ConfigureAwait(false)).ToDictionary(k => k.Key, k => k.Value.ToString());
    }
}
