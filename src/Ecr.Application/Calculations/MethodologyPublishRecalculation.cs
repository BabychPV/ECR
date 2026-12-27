using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations;

/// <summary>
/// Template batch AC-3 (D-614, human 20.12: "yes, but for the validity period of the new methodology version; a version has a range"):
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
/// ONE job per document and year (review MED 1000 docs): the periods go through
/// <see cref="ICalculationTrigger.RequestSourceCascadeAsync"/> — the same coalesced per-document-year target as a registry or
/// source change (<c>doc{id}-y{year}-dependents</c>, merged with the UNION of periods, system job under the heavy-recalc
/// ceiling, so manual presses keep their reserved slots, D-564c). Closed / not yet open periods, archived projects and fully
/// approved periods are not queued, approved sheets are skipped by the job (B79; FV-9.7 closed half stays in force).
/// </para>
/// <para>
/// A library version reaches the documents through its importers (<c>calc.MethodologyImport</c>, transitively): the store
/// returns the importers' bound document periods, and the range is the LIBRARY version's (imports resolve by period date).
/// </para>
/// <para>
/// Other ways the effective version of a period could change — deprecating, unpublishing or moving a version's
/// <c>EffectiveFrom</c> — do not exist in the application today (<c>MethodologyVersion.Deprecate</c> has no caller, the date is
/// set only by publishing); a new one must call <see cref="EnqueueAsync"/> for the affected range.
/// </para>
/// <para>
/// Never throws: the publication is already committed; a failure is logged (like <c>MigrationRecalculation</c>) AND returned
/// in <see cref="PublishRecalculationOutcome"/>, so the publisher sees how many periods were queued and what was not
/// (fx-publish-failed-run-counts).
/// </para>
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

    /// <summary>What a publish recalculates: the calculated periods of the version's range, by document and year.</summary>
    /// <param name="bindings">Binding store (candidate periods).</param>
    /// <param name="methodology">Methodology with all its versions loaded.</param>
    /// <param name="version">The published version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Documents and years in order; empty - nothing to recalculate.</returns>
    public static Task<IReadOnlyList<PublishRecalculationPart>> PlanAsync(
        ICalculationBindingStore bindings, Methodology methodology, MethodologyVersion version, CancellationToken ct)
        => PlanAsync(bindings, methodology, version, documentIds: null, ct);

    /// <summary>The same plan, read only for some documents.</summary>
    /// <param name="bindings">Binding store (candidate periods).</param>
    /// <param name="methodology">Methodology with all its versions loaded.</param>
    /// <param name="version">The published version.</param>
    /// <param name="documentIds">Documents of interest; <c>null</c> - all.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Documents and years in order; empty - nothing to recalculate.</returns>
    public static async Task<IReadOnlyList<PublishRecalculationPart>> PlanAsync(
        ICalculationBindingStore bindings, Methodology methodology, MethodologyVersion version,
        IReadOnlyCollection<long>? documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        if (RangeOf(methodology, version) is not { } range)
        {
            return [];
        }

        var candidates = await bindings
            .ListBoundDocumentPeriodsAsync(methodology.Id, range.From, range.Before, documentIds, ct)
            .ConfigureAwait(false);
        return [.. InRange(methodology, version, candidates)
            .GroupBy(t => (t.DocumentId, t.PeriodKey.Year))
            .OrderBy(g => g.Key.DocumentId).ThenBy(g => g.Key.Year)
            .Select(g => new PublishRecalculationPart(g.Key.DocumentId, g.Key.Year, [.. g.Select(t => t.PeriodKey.Value).Order()], methodology.Id))];
    }

    /// <summary>
    /// The plan with the months that are being calculated for the first time: they have no numbers yet, so the plan does not know them, and their
    /// calculation may end with what the publication has replaced.
    /// </summary>
    /// <param name="plan">The plan.</param>
    /// <param name="going">Months of calculations that went on during the publication; the approved ones are left out.</param>
    /// <param name="methodologyId">The published methodology.</param>
    /// <returns>One line per document and year, in order; <paramref name="plan"/> itself when it has them all.</returns>
    internal static IReadOnlyList<PublishRecalculationPart> WithGoing(
        IReadOnlyList<PublishRecalculationPart> plan, IEnumerable<CalculatedTableMonth> going, int methodologyId)
    {
        var known = plan.SelectMany(p => p.PeriodKeys.Select(k => (p.DocumentId, PeriodKey: k))).ToHashSet();
        var missing = going.Where(m => !m.Approved && !known.Contains((m.DocumentId, m.PeriodKey))).Select(m => (m.DocumentId, m.PeriodKey)).Distinct().ToList();
        return missing.Count == 0
            ? plan
            : [.. known.Concat(missing)
                .GroupBy(m => (m.DocumentId, Year: m.PeriodKey / 100))
                .OrderBy(g => g.Key.DocumentId).ThenBy(g => g.Key.Year)
                .Select(g => new PublishRecalculationPart(g.Key.DocumentId, g.Key.Year, [.. g.Select(m => m.PeriodKey).Order()], methodologyId))];
    }

    /// <summary>Queues the recalculation of the version's range — one job per document and year; never throws.</summary>
    /// <param name="bindings">Binding store (candidate periods).</param>
    /// <param name="trigger">Calculation trigger (writable periods, coalesced per-document-year job).</param>
    /// <param name="log">Logger; null — silent.</param>
    /// <param name="methodology">Methodology with all its versions loaded.</param>
    /// <param name="version">The published version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Queued periods and jobs (document × year) and what failed to queue.</returns>
    public static async Task<PublishRecalculationOutcome> EnqueueAsync(
        ICalculationBindingStore bindings, ICalculationTrigger trigger, ILogger? log,
        Methodology methodology, MethodologyVersion version, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(methodology);
        ArgumentNullException.ThrowIfNull(version);

        try
        {
            var plan = await PlanAsync(bindings, methodology, version, ct).ConfigureAwait(false);
            var failedPeriods = 0;

            // One document failing to enqueue (race, transient DB error) does not stop the rest.
            var queued = (await SourceCascadeRequests
                    .RequestAsync(
                        trigger, [.. plan.Select(p => new SourceCascadeRequest(p.DocumentId, p.Year, p.PeriodKeys))], SourceHop,
                        CascadeOrigins.SettingsChanged,
                        (part, ex) =>
                        {
                            failedPeriods += part.PeriodKeys.Count;
                            if (log is not null)
                            {
                                LogDocumentFailed(log, ex, methodology.Id, version.Id, part.DocumentId, part.Year);
                            }
                        },
                        (count, ex) =>
                        {
                            if (log is not null)
                            {
                                LogPortionFailed(log, ex, methodology.Id, version.Id, count);
                            }
                        },
                        ct)
                    .ConfigureAwait(false))
                .Where(q => q.JobId is not null)
                .ToList();
            var jobs = queued.Count;
            var queuedPeriods = queued.Sum(q => q.Periods.Count);

            if (log is not null && RangeOf(methodology, version) is { } range)
            {
                var targets = plan.Sum(p => p.PeriodKeys.Count);
                LogQueued(log, methodology.Id, version.Id, range.From, range.Before, targets, jobs);
            }

            return new PublishRecalculationOutcome(queuedPeriods, jobs, failedPeriods, Failed: false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            if (log is not null)
            {
                LogFailed(log, ex, methodology.Id, version.Id);
            }

            return new PublishRecalculationOutcome(0, 0, 0, Failed: true);
        }
    }

    /// <summary>The months of a calculation that ran during the publication could not be marked again.</summary>
    /// <param name="log">Logger; null - silent.</param>
    /// <param name="exception">Error.</param>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="versionId">The published version.</param>
    internal static void NotMarked(ILogger? log, Exception exception, int methodologyId, int versionId)
    {
        if (log is not null)
        {
            LogNotMarked(log, exception, methodologyId, versionId);
        }
    }

    /// <summary>Hop of the queued jobs: the first link, like a registry change (<c>RegistryImpactRecalculationJob</c>).</summary>
    public const int SourceHop = 1;

    [LoggerMessage(EventId = 7341, Level = LogLevel.Information,
        Message = "Methodology {MethodologyId} version {VersionId} published: range {From}..{Before} (empty = open), {Targets} document periods, {Queued} document-year jobs queued.")]
    private static partial void LogQueued(
        ILogger logger, int methodologyId, int versionId, DateOnly from, DateOnly? before, int targets, int queued);

    [LoggerMessage(EventId = 7343, Level = LogLevel.Error,
        Message = "Methodology {MethodologyId} version {VersionId} published, but the recalculation of document {DocumentId} year {Year} was not queued.")]
    private static partial void LogDocumentFailed(
        ILogger logger, Exception exception, int methodologyId, int versionId, long documentId, int year);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Methodology {MethodologyId} version {VersionId} published: {Count} recalculations could not be queued together; they are queued one by one.")]
    private static partial void LogPortionFailed(ILogger logger, Exception exception, int methodologyId, int versionId, int count);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Methodology {MethodologyId} version {VersionId} published, but it is not known whether a calculation ran meanwhile: a month calculated during the publication may show a number of the old version. Recalculate the months that were calculated at that time.")]
    private static partial void LogNotMarked(ILogger logger, Exception exception, int methodologyId, int versionId);

    [LoggerMessage(EventId = 7342, Level = LogLevel.Error,
        Message = "Methodology {MethodologyId} version {VersionId} published, but its range recalculation was not queued.")]
    private static partial void LogFailed(ILogger logger, Exception exception, int methodologyId, int versionId);
}

/// <summary>One document and year of a publish recalculation: one job.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="Year">Year.</param>
/// <param name="PeriodKeys">Its periods in the range of the version.</param>
/// <param name="MethodologyId">The published methodology: the refusal of submit names it.</param>
/// <param name="SettledPeriodKeys">
/// Periods which another recalculation of the whole document has done meanwhile. All of them - the part is closed without a job.
/// </param>
public sealed record PublishRecalculationPart(
    long DocumentId, int Year, IReadOnlyList<int> PeriodKeys, int? MethodologyId = null, IReadOnlyList<int>? SettledPeriodKeys = null);

/// <summary>
/// What the recalculation after a methodology publish queued (fx-publish-failed-run-counts AC-2): shown to the publisher
/// with the results diff, so a failure to queue is not only a log line.
/// </summary>
/// <param name="QueuedPeriods">Document periods queued for recalculation (closed periods and approved sheets are not).</param>
/// <param name="QueuedJobs">Queued jobs, one per document and year.</param>
/// <param name="FailedPeriods">Document periods whose enqueue failed — to be recalculated manually.</param>
/// <param name="Failed">The candidates could not be read at all: nothing was queued and the count is unknown.</param>
public sealed record PublishRecalculationOutcome(int QueuedPeriods, int QueuedJobs, int FailedPeriods, bool Failed);
