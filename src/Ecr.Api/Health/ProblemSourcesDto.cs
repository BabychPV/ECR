namespace Ecr.Api.Health;

/// <summary>
/// The collection entities behind the numbers of the <c>sources</c> card: <c>data.problemSources</c> of <c>/health/ready</c>, only for a
/// reader who may open the sources (<see cref="HealthResponse"/>).
/// </summary>
/// <param name="Total">How many entities need attention.</param>
/// <param name="Items">The first of them: the failed ones, then by code.</param>
internal sealed record ProblemSourcesDto(int Total, IReadOnlyList<ProblemSourceDto> Items)
{
    /// <summary>The key in the data of the check.</summary>
    public const string DataKey = "problemSources";
}

/// <summary>One collection entity that needs attention.</summary>
/// <param name="Id">Number of the entity: its page is opened by it.</param>
/// <param name="Name">Display name, or the code when there is none.</param>
/// <param name="Connection">Code of the connection.</param>
/// <param name="Reason"><c>Failed</c>, <c>NeverCollected</c> or <c>Gap</c>.</param>
/// <param name="GapFromUtc">Start of the oldest gap; <c>null</c> when there is no gap.</param>
internal sealed record ProblemSourceDto(int Id, string Name, string Connection, string Reason, DateTime? GapFromUtc);
