using Ecr.Application.Calculations;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>A2 handler (integ-recalc-self-heal): <see cref="OpenedPeriodRecalculation.RequestOrThrowAsync"/>.</summary>
public sealed class OpenedPeriodIntentHandler(OpenedPeriodRecalculation recalculation) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.OpenedPeriod;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.OpenedPeriodPayload>(payloadJson);
        await recalculation.RequestOrThrowAsync(p.ProjectId, p.PeriodKeys, ct).ConfigureAwait(false);
        return new RecalcIntentOutcome(true);
    }
}

/// <summary>A4 handler (integ-recalc-self-heal): <see cref="SourceApprovalChangeTrigger.ApplyApprovalChangeAsync"/>.</summary>
public sealed class SourceApprovalIntentHandler(SourceApprovalChangeTrigger trigger) : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.SourceApproval;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.SourceApprovalPayload>(payloadJson);
        await trigger
            .ApplyApprovalChangeAsync(p.DocumentId, p.SheetDefId, p.PeriodKey, p.Change, p.UserId, p.ApprovedOverride, ct)
            .ConfigureAwait(false);
        return new RecalcIntentOutcome(true);
    }
}
