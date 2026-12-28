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
    public async Task<ApprovedMarks> FindAsync(int projectId, Func<CancellationToken, Task<ApprovedMarkQuestion>> question, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(question);
        var approvals = await ApprovedReadsMark.ApprovedOfProjectAsync(db, projectId, ct).ConfigureAwait(false);
        if (approvals.Count == 0)
        {
            return ApprovedMarks.None;
        }

        var move = await question(ct).ConfigureAwait(false);
        var own = await ApprovedReadsMark
            .PlannedAsync(db, move, approvals, monthCodes ?? MonthColumnCodes.Default, metadata, router, ct).ConfigureAwait(false);
        var others = await new DocumentSourceIssues(db, graph).PlannedAsync(move, approvals, ct).ConfigureAwait(false);

        // An approval that means nothing after the move warns of nothing.
        var owed = approvals.Exists(a => !ApprovedReadsMark.EndsWithMove(a, move)) && await CalculationOwedAsync(move, ct).ConfigureAwait(false);
        return new ApprovedMarks(
            [.. own.Union(others).OrderBy(m => m.SheetCode, StringComparer.Ordinal).ThenBy(m => m.DocumentId).ThenBy(m => m.PeriodKey)], owed);
    }
}
