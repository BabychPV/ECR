using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// integ-recalc-self-heal: publishes whose plan <see cref="SourceCascadePendingGate"/> could not make, written to the log once per
/// stored recalculation: the gate asks on every submit, approval and check of every document.
/// </summary>
/// <remarks>
/// One for the service. It remembers only numbers, at most <see cref="Capacity"/>; when full it forgets them all, so the worst case is
/// a second line in the log.
/// </remarks>
public sealed partial class PublishPlanProblems(ILogger<PublishPlanProblems> logger)
{
    /// <summary>How many stored recalculations it remembers.</summary>
    public const int Capacity = 256;

    private readonly HashSet<long> _reported = [];

    /// <summary>The key does not name a version: the publish holds nobody.</summary>
    /// <param name="intentId">Stored recalculation.</param>
    /// <param name="key">Its key.</param>
    public void UnknownVersion(long intentId, string? key)
    {
        if (First(intentId))
        {
            LogUnknownVersion(logger, intentId, key);
        }
    }

    /// <summary>The plan cannot be made: the publish holds the documents bound to its methodology.</summary>
    /// <param name="intentId">Stored recalculation.</param>
    /// <param name="versionId">Published version.</param>
    /// <param name="exception">Why.</param>
    public void PlanFailed(long intentId, int versionId, Exception exception)
    {
        if (First(intentId))
        {
            LogPlanFailed(logger, intentId, versionId, exception);
        }
    }

    private bool First(long intentId)
    {
        lock (_reported)
        {
            if (_reported.Count >= Capacity)
            {
                _reported.Clear();
            }

            return _reported.Add(intentId);
        }
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Recalculation intent {IntentId} (MethodologyPublished): the key '{Key}' names no methodology version. Submit does not wait for it.")]
    private static partial void LogUnknownVersion(ILogger logger, long intentId, string? key);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Recalculation intent {IntentId} (MethodologyPublished): the documents of version {VersionId} cannot be listed. Until it is settled, submit waits in every document bound to the methodology.")]
    private static partial void LogPlanFailed(ILogger logger, long intentId, int versionId, Exception exception);
}
