namespace Ecr.Infrastructure.Observability;

/// <summary>One point of the gauge <c>ecr.jobs.queue_depth</c>: how many jobs in a lane are in a state.</summary>
/// <param name="Lane">Queue lane (<c>JobLanes.All</c>).</param>
/// <param name="State"><c>Queued</c> or <c>Running</c>.</param>
/// <param name="Count">Number of jobs.</param>
public sealed record QueueDepthPoint(string Lane, string State, long Count);
