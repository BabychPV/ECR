// src/Ecr.Application/Ports/IConsistencyMetrics.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Visibility of <c>ConsistencyCheckJob</c> findings in metrics (directive #11,
/// T10 #41).
/// </summary>
/// <remarks>
/// ⛔ A port, not a direct call of <c>Ecr.Api.Observability.EcrMetrics</c>: that one
/// lives in <c>Ecr.Api</c>, while <c>ConsistencyCheckJob</c> is in
/// <c>Ecr.Infrastructure</c>, which does NOT reference <c>Ecr.Api</c> (a lower layer
/// does not see a higher one). Without this port the metric would still have zero
/// calls — not because someone forgot to call it, but because it could not
/// be called from there without breaking the dependency direction.
/// </remarks>
public interface IConsistencyMetrics
{
    /// <summary>Records the findings of one kind of one check pass.</summary>
    /// <param name="count">How many of this kind were found.</param>
    /// <param name="kind">The finding's <c>RuleCode</c> (for example, <c>ORPHANED_CELL</c>).</param>
    public void RecordIssues(int count, string kind);
}
