// src/Ecr.Infrastructure/Persistence/ApprovedMarkForecast.cs
using Ecr.Application.Ports;
using Ecr.Domain.Services;

namespace Ecr.Infrastructure.Persistence;

/// <inheritdoc />
/// <param name="db">Context.</param>
/// <param name="graph">Which template reads which.</param>
/// <param name="metadata">The versions of the template.</param>
/// <param name="monthCodes">Names of months in columns.</param>
/// <param name="router">Router of the columns.</param>
public sealed partial class ApprovedMarkForecast(
    EcrDbContext db, IDependencyGraphProvider graph, IMetadataCache metadata, MonthColumnCodes? monthCodes = null, IMonthColumnRouter? router = null)
    : IApprovedMarkForecast
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<ApprovedMonthToMark>> FindAsync(ApprovedMarkQuestion move, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(move);
        var own = await ApprovedReadsMark
            .PlannedAsync(db, move, monthCodes ?? MonthColumnCodes.Default, metadata, router, ct).ConfigureAwait(false);
        var others = await new DocumentSourceIssues(db, graph).PlannedAsync(move, ct).ConfigureAwait(false);
        return
        [
            .. own.Union(others).OrderBy(m => m.SheetCode, StringComparer.Ordinal).ThenBy(m => m.DocumentId).ThenBy(m => m.PeriodKey),
        ];
    }
}
