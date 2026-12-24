using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// What the refusal says when a month waits only for intents that could not be queued (<see cref="ProjectRecalcIntents"/>,
/// <see cref="SourceApprovalIntents"/>): the attempts and the time of the next one, already read by the statement of the gate.
/// </summary>
public sealed partial class SourceCascadePendingGate
{
    private (long DocumentId, int PeriodKey, GateRow Row)? _queueHold;

    /// <inheritdoc />
    /// <remarks>No command after the question.</remarks>
    public async Task<QueueHold?> GetQueueHoldAsync(long documentId, int periodKey, CancellationToken ct)
    {
        if (_queueHold is not { } known || known.DocumentId != documentId || known.PeriodKey != periodKey)
        {
            if (_asked == (documentId, periodKey))
            {
                return null;
            }

            await GetPendingReasonAsync(documentId, periodKey, ct).ConfigureAwait(false);
            if (_queueHold is not { } found)
            {
                return null;
            }

            known = found;
        }

        var now = clock?.UtcNow ?? known.Row.AvailableAt ?? DateTime.MinValue;
        var next = known.Row.AvailableAt is { } at && at > now ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : now;
        return new QueueHold(
            known.Row.IntentId ?? 0, known.Row.FailedAttempts ?? 0, next, Math.Max(1, (int)Math.Ceiling((next - now).TotalMinutes)));
    }

    /// <summary>The month of the last question, so that "nothing failed" is not asked from the database again.</summary>
    private (long DocumentId, int PeriodKey)? _asked;

    /// <summary><c>project5</c>, <c>project5:…</c> and <c>project5-…</c>, but not <c>project51</c>.</summary>
    private static bool IsOfProject(string key, string project)
        => key.StartsWith(project, StringComparison.Ordinal) && (key.Length == project.Length || !char.IsAsciiDigit(key[project.Length]));

    /// <summary>
    /// Remembers the intent that failed most when every row that holds the month is an intent that failed. A live job, or an intent
    /// whose first attempt is still ahead, means that the recalculation is on its way.
    /// </summary>
    private void RememberQueueHold(long documentId, int periodKey, List<GateRow> holding)
    {
        if (holding.TrueForAll(r => r.IntentId is not null && r.FailedAttempts > 0) && holding.MaxBy(r => r.FailedAttempts) is { } worst)
        {
            _queueHold = (documentId, periodKey, worst);
        }
    }
}
