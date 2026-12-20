using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations;

/// <summary>
/// Template batch AC-3 (D-NEW, human 20.12: "yes, but for the validity period of the new methodology version; a version has a range"):
/// after a methodology version is published, recalculate the bound documents ONLY for the periods inside the version's
/// validity range.
/// </summary>
/// <remarks>
/// <para>
/// The range has no stored end (<see cref="MethodologyVersion"/> has <c>EffectiveFrom</c> only, by design): a version is valid
/// from its <c>EffectiveFrom</c> until the <c>EffectiveFrom</c> of the next published/deprecated version. A period belongs to the
/// version iff <see cref="Methodology.VersionOn"/> of the period END date returns it — the same rule the engine uses
/// (<c>MethodologyQueryHandlers</c>, <c>bounds.PeriodEnd</c>), so ties and deprecated versions resolve identically.
/// </para>
/// <para>
/// Closed / not yet open periods, archived projects and approved sheets (B79) are NOT recalculated: the pairs go through
/// <see cref="ICalculationTrigger.RequestManyAsync"/>, which applies exactly those rules (FV-9.7 closed half stays in force)
/// with a constant number of queries per call.
/// </para>
/// <para>Never throws: the publication is already committed; a failure is logged (like <c>MigrationRecalculation</c>).</para>
/// </remarks>
public static partial class MethodologyPublishRecalculation
{
    /// <summary>Validity range of the version: [EffectiveFrom, next version's EffectiveFrom).</summary>
    /// <param name="methodology">Methodology with all its versions loaded.</param>
    /// <param name="version">The published version.</param>
    /// <returns>Inclusive start and exclusive end (null — open-ended); null when the version has no EffectiveFrom.</returns>
    public static (DateOnly From, DateOnly? Before)? RangeOf(Methodology methodology, MethodologyVersion version)
    {
        ArgumentNullException.ThrowIfNull(methodology);
        ArgumentNullException.ThrowIfNull(version);
        if (version.EffectiveFrom is not { } from)
        {
            return null;
        }

        var next = methodology.Versions
            .Where(v => !ReferenceEquals(v, version)
                        && v.Status is TemplateVersionStatus.Published or TemplateVersionStatus.Deprecated
                        && v.EffectiveFrom is { } f && f > from)
            .Select(v => v.EffectiveFrom)
            .Min();

        return (from, next);
    }

    /// <summary>Pairs whose period resolves to <paramref name="version"/> (exact engine rule on the period end).</summary>
    /// <param name="methodology">Methodology with all its versions loaded.</param>
    /// <param name="version">The published version.</param>
    /// <param name="candidates">Candidate document periods.</param>
    /// <returns>Distinct targets in the version's range.</returns>
    public static IReadOnlyList<CalculationTarget> InRange(
        Methodology methodology, MethodologyVersion version, IEnumerable<BoundDocumentPeriod> candidates)
    {
        ArgumentNullException.ThrowIfNull(methodology);
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(candidates);

        return [.. candidates
            .Where(c => ReferenceEquals(methodology.VersionOn(c.PeriodEnd), version))
            .Select(c => new CalculationTarget(c.DocumentId, new PeriodKey(c.PeriodKey)))
            .Distinct()];
    }

    /// <summary>Queues the recalculation of the version's range; never throws.</summary>
    /// <param name="bindings">Binding store (candidate periods, one query).</param>
    /// <param name="trigger">Calculation trigger (closed/approved rules, batched enqueue).</param>
    /// <param name="log">Logger; null — silent.</param>
    /// <param name="methodology">Methodology with all its versions loaded.</param>
    /// <param name="version">The published version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Number of (document, period) jobs queued; 0 on failure.</returns>
    public static async Task<int> EnqueueAsync(
        ICalculationBindingStore bindings, ICalculationTrigger trigger, ILogger? log,
        Methodology methodology, MethodologyVersion version, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(methodology);
        ArgumentNullException.ThrowIfNull(version);

        try
        {
            if (RangeOf(methodology, version) is not { } range)
            {
                return 0;
            }

            var candidates = await bindings
                .ListBoundDocumentPeriodsAsync(methodology.Id, range.From, range.Before, ct)
                .ConfigureAwait(false);
            var targets = InRange(methodology, version, candidates);
            if (targets.Count == 0)
            {
                return 0;
            }

            var queued = await trigger.RequestManyAsync(targets, ct).ConfigureAwait(false);
            if (log is not null)
            {
                LogQueued(log, methodology.Id, version.Id, range.From, range.Before, targets.Count, queued.Count);
            }

            return queued.Count;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            if (log is not null)
            {
                LogFailed(log, ex, methodology.Id, version.Id);
            }

            return 0;
        }
    }

    [LoggerMessage(EventId = 7341, Level = LogLevel.Information,
        Message = "Methodology {MethodologyId} version {VersionId} published: range {From}..{Before} (empty = open), {Targets} document periods, {Queued} recalculations queued.")]
    private static partial void LogQueued(
        ILogger logger, int methodologyId, int versionId, DateOnly from, DateOnly? before, int targets, int queued);

    [LoggerMessage(EventId = 7342, Level = LogLevel.Error,
        Message = "Methodology {MethodologyId} version {VersionId} published, but its range recalculation was not queued.")]
    private static partial void LogFailed(ILogger logger, Exception exception, int methodologyId, int versionId);
}
