// src/Ecr.Infrastructure/Persistence/ClosedMonths.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Months a recalculation may not write any more (<see cref="RecalculationWritePolicy.Check"/>).</summary>
internal static class ClosedMonths
{
    /// <summary>Which of the document's months are closed while the window of its project has ended.</summary>
    /// <param name="periods">Periods; <c>null</c> (tests) - none.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months asked about.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlySet<int>> OfAsync(
        IPeriodStore? periods, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        if (periods is null || periodKeys.Count == 0)
        {
            return new HashSet<int>();
        }

        var window = await periods.FindRecalculationWindowAsync(documentId, ct).ConfigureAwait(false);
        if (RecalculationWritePolicy.Check(window, PeriodState.Closed, hasSubmittedSheets: false) == RecalculationWriteDenial.None)
        {
            return new HashSet<int>();
        }

        return (await periods.FindPeriodStatesAsync(documentId, periodKeys, ct).ConfigureAwait(false))
            .Where(p => p.Value == PeriodState.Closed)
            .Select(p => p.Key)
            .ToHashSet();
    }
}
