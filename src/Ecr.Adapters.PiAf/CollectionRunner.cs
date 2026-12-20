using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Adapters.PiAf;

/// <summary>
/// Performs collection: idempotently, with catch-up and a coverage log (FR-11.3).
/// </summary>
/// <remarks>
/// AF maintenance will happen regardless of our consent, so a source
/// outage must be a **delay, not a loss**. The health indicator is the coverage
/// log, not silence: a system that "reports nothing" and a system that
/// "collected nothing" look the same from outside.
/// <para>
/// ⛔ Exactly one failure is an exception to this rule - <c>401</c>/<c>403</c>
/// (<c>H-20</c>). It is not a delay: credentials will not fix themselves, and
/// catch-up would knock on the same door every night, each time reporting success with
/// zero rows. Such a run is aborted immediately, becomes <c>Failed</c> and
/// leaves no work behind in the queue.
/// </para>
/// </remarks>
public sealed partial class CollectionRunner(
    IEnumerable<IExternalDataSource> sources,
    SourceUnitConverter unitConverter,
    CatchUpPlanner catchUp,
    ICollectionStore store,
    TimeSpan? maxRunDuration = null,
    ILogger<CollectionRunner>? logger = null,
    int? maxPagesPerRead = null,
    CollectionRunnerOptions? options = null) : ICollectionRunner
{
    /// <summary>Chunking and deletion of vanished points (D-462); <c>null</c> - both disabled.</summary>
    /// <remarks>
    /// ⚠ Without the parameter (direct constructor in tests) - pre-D-462 behavior: the interval is read whole, raw points
    /// are not deleted. The container always passes the configured values (<c>AddPiAfAdapters</c>).
    /// </remarks>
    private readonly CollectionRunnerOptions settings = options ?? CollectionRunnerOptions.Off;

    /// <summary>Run failure log; without registration (tests) - empty.</summary>
    private readonly ILogger log = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Ceiling of points per request to the source.</summary>
    /// <remarks>
    /// PI AF answers an excessive request with degradation for **all** clients,
    /// including those that are not ours. The batch is limited out of respect for other people's clients, not
    /// out of love for paging.
    /// </remarks>
    public const int MaxPointsPerRequest = 5_000;

    /// <summary>Ceiling of the duration of ONE collection run (Q-250).</summary>
    /// <remarks>
    /// ⚠ Fifteen minutes is not from the vendor's reference (there is no documented
    /// PI Web API response SLA in this repository) but a practical
    /// threshold: `GetAsync` in the worst case is ~96 s per request
    /// (30-second HttpClient timeout (`Q-250`, `DependencyInjection.cs`)
    /// plus retry pauses of 2 s and 4 s), and `RunAsync` goes through the catch-up
    /// intervals (up to 45 days, see <see cref="CatchUpLookback"/>) - without
    /// a ceiling a "half-alive" source (responds, but slowly) would hold a Quartz
    /// worker for hours instead of minutes.
    /// <para>
    /// ✎ P7: for the PI Web API (an adapter with <see cref="IBatchCollectionSource"/>)
    /// reading is now BATCHED and parallel - one <c>streamsets/recorded</c> per
    /// interval for all attributes, up to <see cref="DefaultMaxParallelReads"/>
    /// intervals at once, so catch-up over hundreds of intervals fits within the run limit.
    /// One request per interval/attribute pair, sequentially, is read
    /// only by an adapter without this capability (PiSqlClient) - for it fifteen
    /// minutes likewise give a reserve for a few dozen slow pairs.
    /// </para>
    /// </remarks>
    public static TimeSpan DefaultMaxRunDuration => TimeSpan.FromMinutes(15);

    /// <summary>Duration of this run: the constructor parameter or the default.</summary>
    /// <remarks>
    /// ⚠ An optional constructor parameter, not a mutable static field:
    /// tests substitute a shorter limit without sharing one common state between
    /// parallel runs. DI (<c>AddScoped&lt;ICollectionRunner,
    /// CollectionRunner&gt;</c>) does not know the type <c>TimeSpan?</c> and substitutes
    /// the parameter's default value - this is the standard behavior of the built-in
    /// container, not a workaround.
    /// </remarks>
    private readonly TimeSpan runDuration = maxRunDuration ?? DefaultMaxRunDuration;

    /// <summary>Ceiling of pages per interval/attribute pair per run (audit B3).</summary>
    /// <remarks>
    /// ⚠ A judgment, not a requirement: 200 pages of <see cref="MaxPointsPerRequest"/>
    /// is a million points, i.e. almost two years of a one-minute tag. It is a safeguard against a
    /// source that returns endlessly (the run clock would then fire
    /// much later), not a working mode: what was read is covered, the rest
    /// is picked up by catch-up from where it stopped.
    /// </remarks>
    public const int DefaultMaxPagesPerRead = 200;

    /// <summary>Page ceiling of this run: the constructor parameter (tests) or the default.</summary>
    private readonly int maxPages = maxPagesPerRead is > 0 ? maxPagesPerRead.Value : DefaultMaxPagesPerRead;

    /// <summary>
    /// How far back each run looks for gaps.
    /// </summary>
    /// <remarks>
    /// ⚠ Forty-five days is a reporting month plus a grace period. A hole
    /// older than that is no longer catch-up: the period for it is either closed or
    /// being closed now, and it must not be silently patched by a background job -
    /// a person is needed.
    /// </remarks>
    public static TimeSpan CatchUpLookback => TimeSpan.FromDays(45);

    private const string SourceUnavailable = "ECR-INT-0503";

    /// <summary>The source refused authentication - not the same as unavailability (<c>H-20</c>).</summary>
    private const string AuthenticationRefused = "ECR-INT-0502";

    /// <inheritdoc />
    public async Task<CollectionRunSummary> RunAsync(
        int sourceEntityId, DateTime fromUtc, DateTime toUtc, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var entity = await store.FindSourceEntityAsync(sourceEntityId, ct).ConfigureAwait(false)
                     ?? throw Unavailable(
                         $"Source entity {sourceEntityId} does not exist or is disabled: nothing to collect.",
                         sourceEntityId,
                         "err.ECR-INT-0503.sourceEntityUnavailable");

        var dataSource = await store.FindDataSourceAsync(entity.DataSourceId, ct).ConfigureAwait(false)
                         ?? throw Unavailable(
                             $"Джерело {entity.DataSourceId} не існує або вимкнене.",
                             sourceEntityId,
                             // The same key and the same sentence as SqlDataSource.cs: the same fact.
                             "err.ECR-INT-0503.sourceMissing",
                             ("dataSourceId", entity.DataSourceId.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        // ⚠ Transport is a SETTING, not a code branch (FR-11.2). The adapter
        // is chosen by the source's Transport; adding a third transport means
        // registering another implementation, not editing this method.
        var adapter = sources.FirstOrDefault(s => s.Transport == dataSource.Transport)
                      ?? throw Unavailable(
                          $"Транспорт {dataSource.Transport} не зареєстровано.",
                          sourceEntityId,
                          "err.ECR-INT-0503.transportNotRegistered",
                          ("transport", dataSource.Transport.ToString()));

        var maps = await store.GetFieldMapsAsync(sourceEntityId, ct).ConfigureAwait(false);
        var units = await unitConverter.UnitsAsync(ct).ConfigureAwait(false);
        var window = new TimeInterval(fromUtc, toUtc);
        var (work, requested) = await PlanAsync(sourceEntityId, fromUtc, toUtc, ct).ConfigureAwait(false);

        // ⚠ Catch-up is gaps OUTSIDE the requested range, not the number of intervals: the requested range
        // now goes in chunks (D-462), and "more than one interval" no longer means gaps.
        var isCatchUp = work.Count > requested;

        var runId = await store
            .StartRunAsync(sourceEntityId, work.Min(w => w.FromUtc), toUtc, isCatchUp, null, ct)
            .ConfigureAwait(false);

        // ⛔ Review #1092: expanding a template attribute goes to PI - therefore AFTER the run starts and with the same failure
        // handling as reading: an unavailable source gives a "Degraded" run row with the usual key, not an exception
        // without a log.
        List<string> paths;
        IReadOnlyDictionary<string, string> elementIds;
        try
        {
            (paths, elementIds) = await AddressesAsync(adapter, entity, maps, ct, store as ISourceElementKeyStore, sourceEntityId)
                .ConfigureAwait(false);

            // ✎ all1217-pi-data-flow: elements by ID - one query per run, before reading values.
            if (elementIds.Count > 0 && adapter is IElementIdPrimingSource priming)
            {
                await priming.PrimeElementIdsAsync(entity.DataSourceId, [.. elementIds.Values.Distinct(StringComparer.OrdinalIgnoreCase)], ct)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            await CloseAfterFailureAsync(
                    runId, sourceEntityId, [], "Degraded", 0,
                    Encode(WithCode(SourceUnavailable, Reason("jobs.collectionCancelled"))),
                    ex)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var outcome = Refused(ex);
            if (outcome.Unauthorized)
            {
                throw await FailAuthenticationAsync(runId, sourceEntityId, entity.Code, [], 0, outcome.Message)
                    .ConfigureAwait(false);
            }

            await CloseAfterFailureAsync(
                    runId, sourceEntityId, [], "Degraded", 0,
                    Encode(WithCode(
                        outcome.ErrorCode ?? SourceUnavailable,
                        outcome.Reason ?? Reason("jobs.collectionSourceUnavailable"))),
                    ex)
                .ConfigureAwait(false);
            await progress
                .ReportKeyAsync(100, "jobs.collectionDonePartial", Params(("points", Number(0))), ct)
                .ConfigureAwait(false);

            return new CollectionRunSummary(fromUtc, 0, Degraded: true, ResumeFromUtc: null);
        }

        if (paths.Count == 0)
        {
            // ⛔ PI-FLOW-C: an element template, view, event template, an event template attribute without mappings (or a template
            // attribute without elements) are not collected as points - the run row is "Succeeded", zero points and a clear
            // reason, not an exception.
            // ⛔ Review #1092: but nothing was read - and the schedule watermark MUST NOT advance (otherwise a collection that silently
            // lost addresses would look collected "up to" the moment). The `NothingRead` result: the job records the schedule run
            // without a watermark; the run row and progress stay honest: the source did not refuse.
            await store.FinishRunAsync(runId, "Succeeded", 0, null, ct).ConfigureAwait(false);
            await progress
                .ReportKeyAsync(100, "jobs.collectionNothingToRead", Params(("kind", entity.Kind.ToString())), ct)
                .ConfigureAwait(false);

            return new CollectionRunSummary(fromUtc, 0, ResumeFromUtc: null, NothingRead: true);
        }

        var covered = new List<TimeInterval>();
        var retrieved = 0;

        // Earliest timestamp of a written point (audit I1-01): the job starts materialization from it.
        DateTime? earliestWritten = null;
        string? failureCode = null;

        // ⚠ U12: the reason is an envelope (key + parameters, `Q-326`), not a ready
        // sentence: the run's `ErrorMessage` is read in the READER's language (run
        // drawer, summary), and the language at write time is unknown.
        JobProgressMessageEnvelope? failureReason = null;
        var step = 0;

        // ⚠ "The source has let us in during this run already". This is what distinguishes
        // an expired ticket from wrong credentials: the former
        // appears AFTER successful responses, the latter - from the very first.
        var accepted = false;

        // ⚠ There is one second attempt per run. Without a counter, "re-acquire the ticket"
        // would turn into an infinite loop exactly when the source
        // keeps refusing.
        var reacquired = false;

        // ⚠ D-462: the moment from which to RESUME the requested range if the run was cut off by the clock (Q-250);
        // `null` - the requested range was completed (or the run was cut off by something other than the clock).
        DateTime? resumeFrom = null;

        // Attributes whose mappings this run paused (FR-16.9).
        var pausedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ⚠ The interval being read now and the bound up to which it has been read
        // RELIABLY (by all attributes). Needed when a run is cut off
        // in the middle of paging (watchdog, cancellation, failure): coverage
        // is written for what was actually read, and catch-up continues from here, not
        // from the start of the interval (audit B3).
        TimeInterval? inFlight = null;
        var inFlightReached = DateTime.MinValue;

        List<TimeInterval> CoveredWithInFlight()
            => inFlight is { } open && inFlightReached > open.FromUtc
                ? [.. covered, new TimeInterval(open.FromUtc, inFlightReached)]
                : covered;

        // ⚠ Run clock (Q-250): counts ONLY from here, not from the start of
        // the method - preparation above (entity lookup, mappings, planning)
        // does not go to the source and is not included in this limit. Linked to
        // the external `ct`: cancelling the job from outside (Quartz `Interrupt`)
        // cancels the watchdog too, and the catch below deliberately tells one
        // case from the other by the state of precisely the external token.
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watchdog.CancelAfter(runDuration);
        var runToken = watchdog.Token;

        // P7: an adapter that reads attributes as a batch gets one request per
        // interval instead of one per attribute, and the following intervals are read
        // ahead (no more than the source's MaxParallel at once). An adapter without this
        // capability (PiSqlClient) is read sequentially, as before.
        var batch = adapter as IBatchCollectionSource;

        // One read page of one attribute: save what was read and
        // decide whether to read on (true - there is a tail, the cursor advanced).
        // Shared by sequential and batch reading - B3 lives in one place.
        async Task<bool> ApplyPageAsync(PathCursor state, ReadOutcome outcome, TimeInterval interval)
        {
            if (outcome.Collected is not { } result)
            {
                failureCode ??= outcome.ErrorCode ?? SourceUnavailable;

                // ⚠ A failure with a catalog code carries the adapter's OWN key and parameters
                // (`Reason`); only a raw exception - the sentence as is.
                failureReason ??= outcome.Reason ?? SourceDetail(outcome.Message);

                if (IsDataRefusal(outcome))
                {
                    // ⛔ A stuck interval is visible in the coverage log: the source
                    // RESPONDS, but does not return this data, and catch-up
                    // would knock on it every time. The event is not coverage: the interval
                    // stays a gap.
                    await store
                        .RecordCoverageEventAsync(
                            sourceEntityId,
                            state.Path,
                            state.Cursor,
                            interval.ToUtc,
                            CollectionCoverage.SourceDataRefused,
                            outcome.ErrorCode!,
                            Reason(
                                "coverageEvents.sourceDataRefused",
                                ("path", state.Path),
                                ("from", Instant(state.Cursor)),
                                ("to", Instant(interval.ToUtc))) with
                            {
                                Inner = WithCode(outcome.ErrorCode!, outcome.Reason!),
                            },
                            ct)
                        .ConfigureAwait(false);
                }

                return false;
            }

            accepted = true;

            // ✎ Audit 31.10 (G5/G6): the fallback address (may lag) and a response that does not prove absence.
            if (result.ServedBySecondary && !settings.DeleteMissingOnSecondary)
            {
                state.RemovalUnsafe ??= "secondary";
            }

            if (result.DeletionUnsafe)
            {
                state.RemovalUnsafe ??= "unreliable";
            }

            Track(state, result.Points, interval, window);

            // ⚠ Successful points are saved EVEN on a partial
            // batch failure: discarding what was read because the tail
            // of the range did not come through would mean reading it a second time -
            // and so on until the next failure.
            var saved = await SaveAsync(
                    runId, sourceEntityId, Fresh(result.Points, state.Carried), maps, units, pausedPaths, ct)
                .ConfigureAwait(false);
            retrieved += saved.Written;

            if (saved.Earliest is { } earliest && (earliestWritten is null || earliest < earliestWritten))
            {
                earliestWritten = earliest;
            }
            state.Pages++;

            if (saved.UnitChange is { } change)
            {
                failureCode ??= SourceUnitConverter.UnitChangedCode;
                failureReason ??= change;
                return false;
            }

            if (result.ErrorCode is not null)
            {
                failureCode ??= result.ErrorCode;
                return false;
            }

            if (result.FailedIntervals.Count == 0)
            {
                state.Cursor = interval.ToUtc;

                // ⛔ D-462: the attribute was read in the chunk COMPLETELY and without failures - only now is it known which points
                // in the source no longer exist for this chunk.
                if (await RemoveMissingAsync(runId, sourceEntityId, state, interval, window, pausedPaths)
                        .ConfigureAwait(false) > 0
                    && (earliestWritten is null || interval.FromUtc < earliestWritten))
                {
                    // A deletion is also a change of the raw layer: materialization must see it.
                    earliestWritten = interval.FromUtc;
                }

                return false;
            }

            // The batch was truncated by the ceiling: the next page starts from the first
            // unread moment. Adapters return the tail as
            // [timestamp of the LAST point, end) - i.e. the bound INCLUSIVE
            // (≥): points with the same timestamp that did not fit in the batch
            // would otherwise be lost. Those already read with this timestamp
            // will be returned again by the next page - Fresh discards them.
            var next = result.FailedIntervals.Min(i => i.FromUtc);

            if (next <= state.Cursor)
            {
                // The whole page is one timestamp: ≥ does not advance the cursor,
                // and > would lose points. This attribute cannot be read further in this
                // interval - so we write it down as such.
                failureCode ??= SourceUnavailable;
                failureReason ??= Reason(
                    "jobs.collectionSameTimestamp",
                    ("path", state.Path),
                    ("limit", Number(MaxPointsPerRequest)),
                    ("cursor", Instant(state.Cursor)),
                    ("to", Instant(interval.ToUtc)));
                return false;
            }

            state.Carried = Carried(result.Points, next);
            state.Cursor = next;

            if (state.Pages >= maxPages)
            {
                failureCode ??= SourceUnavailable;
                failureReason ??= Reason(
                    "jobs.collectionPageLimit",
                    ("path", state.Path),
                    ("pages", Number(state.Pages)),
                    ("limit", Number(MaxPointsPerRequest)),
                    ("cursor", Instant(state.Cursor)),
                    ("to", Instant(interval.ToUtc)));
                return false;
            }

            return true;
        }

        // Batch reading of an interval: a round is one page of each not yet
        // fully read attribute; the first round has already been started ahead. Returns
        // the bound up to which ALL attributes have read the interval.
        async Task<DateTime> ReadBatchedAsync(
            TimeInterval interval, (List<PathCursor> Cursors, Task<IReadOnlyList<ReadOutcome>> Round) first)
        {
            // An attribute on pause (including one paused AFTER read-ahead
            // started) is not read in this interval and keeps it
            // uncovered - just as in sequential reading.
            var floor = paths.Any(pausedPaths.Contains) ? interval.FromUtc : interval.ToUtc;
            var open = first.Cursors;
            var round = first.Round;

            DateTime Reached()
                => first.Cursors.Count == 0 ? floor : Min(floor, first.Cursors.Min(c => c.Cursor));

            while (open.Count > 0)
            {
                var outcomes = await round.ConfigureAwait(false);

                if (outcomes.Any(o => o.Unauthorized))
                {
                    // The same single second attempt per run as in sequential
                    // reading (the ticket may have expired) - for the refused attributes.
                    if ((accepted || outcomes.Any(o => o.Collected is not null)) && !reacquired)
                    {
                        reacquired = true;

                        var refused = Enumerable.Range(0, open.Count).Where(i => outcomes[i].Unauthorized).ToList();
                        var again = await ReadRoundAsync(
                                batch!, dataSource, sourceEntityId, [.. refused.Select(i => open[i])], interval.ToUtc, elementIds, runToken)
                            .ConfigureAwait(false);

                        var merged = outcomes.ToArray();

                        for (var k = 0; k < refused.Count; k++)
                        {
                            merged[refused[k]] = again[k];
                        }

                        outcomes = merged;
                    }

                    if (outcomes.FirstOrDefault(o => o.Unauthorized) is { } denied)
                    {
                        throw await FailAuthenticationAsync(
                                runId, sourceEntityId, entity.Code, CoveredWithInFlight(), retrieved, denied.Message)
                            .ConfigureAwait(false);
                    }
                }

                var unfinished = new List<PathCursor>();

                for (var i = 0; i < open.Count; i++)
                {
                    if (!pausedPaths.Contains(open[i].Path)
                        && await ApplyPageAsync(open[i], outcomes[i], interval).ConfigureAwait(false))
                    {
                        unfinished.Add(open[i]);
                    }
                }

                inFlightReached = Reached();
                open = unfinished;

                if (open.Count > 0)
                {
                    round = ReadRoundAsync(batch!, dataSource, sourceEntityId, open, interval.ToUtc, elementIds, runToken);
                }
            }

            return Reached();
        }

        try
        {
            await using var ahead = batch is null
                ? null
                : new ReadAhead(
                    work.Count,
                    ParallelReadsOf(dataSource),
                    (index, token) =>
                    {
                        List<PathCursor> cursors =
                        [
                            .. paths.Where(p => !pausedPaths.Contains(p))
                                .Select(p => new PathCursor(p, work[index].FromUtc)),
                        ];

                        return (cursors, ReadRoundAsync(
                            batch!, dataSource, sourceEntityId, cursors, work[index].ToUtc, elementIds, token));
                    },
                    runToken);

            foreach (var interval in work)
            {
                inFlight = interval;
                inFlightReached = interval.FromUtc;

                // The bound up to which ALL the attributes passed so far have read the interval.
                // `step` is the ordinal number of this interval in `work`.
                var reachedAll = ahead is null
                    ? interval.ToUtc
                    : await ReadBatchedAsync(interval, ahead.Take(step)).ConfigureAwait(false);

                for (var index = 0; ahead is null && index < paths.Count; index++)
                {
                    var path = paths[index];
                    var lastPath = index == paths.Count - 1;

                    // A mapping paused because of a unit change is no longer
                    // read in this run; the interval stays
                    // uncovered only in THIS run. ⛔ X3-01: catch-up
                    // will NOT pick up this hole - subsequent runs do not read the paused
                    // path and close the entity coverage along with the remaining
                    // attributes. Re-reading is set by the human's decision
                    // (`AcceptSourceUnitChangeHandler`, from the moment of the pause).
                    if (pausedPaths.Contains(path))
                    {
                        reachedAll = interval.FromUtc;
                        continue;
                    }

                    // ⛔ Audit B3: the interval is read in PAGES to the end, not
                    // by a single request with a ceiling. Previously the tail beyond
                    // MaxPointsPerRequest only dropped coverage, and every run
                    // re-read the same first 5000 points - the rest was
                    // NEVER collected, and the run became "Degraded" with a
                    // false "source unavailable".
                    var state = new PathCursor(path, interval.FromUtc);

                    while (true)
                    {
                        var page = new TimeInterval(state.Cursor, interval.ToUtc);

                        var outcome = await ReadAsync(
                            adapter, dataSource.Id, sourceEntityId, path, page, elementIds, runToken).ConfigureAwait(false);

                        if (outcome.Unauthorized)
                        {
                            // ⚠ The only exception to the ban on retrying: the ticket might
                            // simply have expired in the middle of a long run. The adapter
                            // request is rebuilt from scratch - the secret is read on
                            // every call - so this is truly RE-ACQUISITION, not
                            // the same header a second time.
                            if (accepted && !reacquired)
                            {
                                reacquired = true;

                                outcome = await ReadAsync(
                                    adapter, dataSource.Id, sourceEntityId, path, page, elementIds, runToken)
                                    .ConfigureAwait(false);
                            }

                            if (outcome.Unauthorized)
                            {
                                // ⛔ The run is aborted HERE. The remaining intervals and
                                // attributes are not read: the same credentials
                                // will give the same refusal, and the run would only
                                // get longer (`H-20`).
                                throw await FailAuthenticationAsync(
                                    runId, sourceEntityId, entity.Code, CoveredWithInFlight(), retrieved,
                                    outcome.Message)
                                    .ConfigureAwait(false);
                            }
                        }

                        var more = await ApplyPageAsync(state, outcome, interval).ConfigureAwait(false);

                        if (lastPath)
                        {
                            inFlightReached = Min(reachedAll, state.Cursor);
                        }

                        if (!more)
                        {
                            break;
                        }
                    }

                    reachedAll = Min(reachedAll, state.Cursor);

                    if (lastPath)
                    {
                        inFlightReached = reachedAll;
                    }
                }

                // ⛔ Coverage is written ONLY for what was actually read by ALL
                // attributes. Coverage written ahead is a hole that nobody will find
                // again: catch-up looks for gaps exactly here.
                if (reachedAll > interval.FromUtc)
                {
                    covered.Add(new TimeInterval(interval.FromUtc, reachedAll));
                }

                inFlight = null;

                step++;
                await progress
                    .ReportKeyAsync(
                        Percent(step, work.Count),
                        "jobs.collectionProgress",
                        Params(("points", Number(retrieved)), ("step", Number(step)), ("total", Number(work.Count))),
                        ct)
                    .ConfigureAwait(false);
            }
        }
        catch (BusinessRuleException ex)
        {
            // A rule that stops the whole run: what was already read
            // stays, coverage for unfinished intervals does not. (A unit
            // change no longer reaches here - it pauses only
            // its own mapping, see SaveAsync.)
            await store
                .WriteCoverageAsync(runId, sourceEntityId, CoveredWithInFlight(), CancellationToken.None)
                .ConfigureAwait(false);

            await store
                .FinishRunAsync(
                    runId,
                    "Failed",
                    retrieved,
                    Encode(RuleFailedReason(ex)),
                    CancellationToken.None)
                .ConfigureAwait(false);

            throw;
        }
        catch (OperationCanceledException) when (watchdog.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // ⚠ This is OUR watchdog (Q-250) firing, not an external cancellation
            // of the job: on external cancellation `ct.IsCancellationRequested`
            // would be true too, and this `when` deliberately would not catch the exception -
            // it would pass on just as before this change, rather than
            // pretending to be a "Degraded" run that finished by itself.
            //
            // ⛔ No rethrow. A source that responds but too slowly -
            // is a delay (FR-11.3), not a failure: what is unread below goes into
            // the same `Degraded` branch as an ordinary source failure, and
            // catch-up will pick it up next time without data loss.
            // Pages of the interval read before the cut-off are coverage too: otherwise
            // the next run would start this interval from scratch and hit
            // the same limit again (audit B3).
            covered = CoveredWithInFlight();

            // ⛔ D-462: a requested range that did not fit the clock is resumed from the FIRST unread
            // chunk (to the precision of read pages), not from the start - otherwise a long manual collection every time
            // would re-read the same head and hit the same limit. The chunks of the requested range are the first
            // `requested` in `work`, so a `step` beyond them means the requested range is already done.
            if (step < requested)
            {
                resumeFrom = inFlight is { } open && inFlightReached > open.FromUtc
                    ? inFlightReached
                    : work[step].FromUtc;
            }

            inFlight = null;

            failureCode ??= SourceUnavailable;
            failureReason ??= Reason(
                "jobs.collectionTimeout",
                ("minutes", runDuration.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)));
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            // ⚠ EXTERNAL cancellation (Quartz `Interrupt`, service stop) -
            // is neither a failure nor silence (audit B4). The run is closed as
            // "Degraded": what is unread stays without coverage and goes
            // to catch-up, as on a source failure. The run log knows no separate
            // "Cancelled" status
            // (`CollectionRunHandlers.KnownStates`), and introducing it is a
            // contract and screen change, not part of this fix. The exception goes
            // on: the job must see that it was cancelled.
            await CloseAfterFailureAsync(
                    runId, sourceEntityId, CoveredWithInFlight(), "Degraded", retrieved,
                    Encode(WithCode(SourceUnavailable, Reason("jobs.collectionCancelled"))),
                    ex)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not SourceAuthenticationException)
        {
            // ⛔ Audit B4: anything other than a rule and the watchdog - a storage failure
            // (`DbUpdateException`), progress, the collector itself - used to fly out
            // past `WriteCoverageAsync`/`FinishRunAsync`, and `itg.CollectionRun`
            // stayed "Running" FOREVER, and coverage of already read intervals
            // was lost. Now: coverage - for what was fully read, the run -
            // "Failed" with a reason, the exception - onward (we do not swallow it: the job must
            // become failed, and the reason must reach the job log).
            // An authentication failure does not come here: its run is already closed
            // (`FailAuthenticationAsync`).
            await CloseAfterFailureAsync(
                    runId, sourceEntityId, CoveredWithInFlight(), CollectionFailure.FailedStatus, retrieved,
                    Encode(FailureReason("jobs.collectionRunFailed", "jobs.collectionRunFailedInternal", ex, runId)),
                    ex)
                .ConfigureAwait(false);
            throw;
        }

        try
        {
            await store.WriteCoverageAsync(runId, sourceEntityId, covered, ct).ConfigureAwait(false);

            // ⚠ A source failure is "Degraded", not "Failed", and the exception is NOT
            // thrown: the range stayed uncovered, catch-up will take it
            // next time. This is a delay, not a failure.
            await store
                .FinishRunAsync(
                    runId,
                    failureCode is null ? "Succeeded" : "Degraded",
                    retrieved,
                    failureCode is null
                        ? null
                        : Encode(WithCode(failureCode, failureReason ?? Reason("jobs.collectionSourceUnavailable"))),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The same rule as above: the run does not stay "Running".
            // ⚠ Coverage is NOT written a second time (`[]`): if it was its write that failed,
            // a retry would add the same intervals again on top of already tracked ones.
            await CloseAfterFailureAsync(
                    runId, sourceEntityId, [], CollectionFailure.FailedStatus, retrieved,
                    Encode(FailureReason("jobs.collectionCloseFailed", "jobs.collectionCloseFailedInternal", ex, runId)),
                    ex)
                .ConfigureAwait(false);
            throw;
        }

        await progress
            .ReportKeyAsync(
                100,
                failureCode is null ? "jobs.collectionDone" : "jobs.collectionDonePartial",
                Params(("points", Number(retrieved))),
                ct)
            .ConfigureAwait(false);

        // ⛔ Audit I1-01: from the earliest WRITTEN point, not just the covered interval. Points
        // are written for the uncovered tail too (pages before the cut-off, attributes that managed), so the cells
        // need to carry over everything that changed. Not from the start of the gap: a gap for which the source
        // gave nothing would schedule materialization (and SkippedPeriodClosed) for a closed month on every run.
        return new CollectionRunSummary(
            earliestWritten is { } changed && changed < fromUtc ? changed : fromUtc,
            retrieved,
            Degraded: failureCode is not null,
            ResumeFromUtc: resumeFrom);
    }

    /// <summary>Reason envelope (<c>Q-326</c>): catalog key and substitution parameters.</summary>
    private static JobProgressMessageEnvelope Reason(string key, params (string Name, string Value)[] parameters)
        => new(key, parameters.Length == 0 ? null : Params(parameters));

    /// <summary>Failure reason with the code first - the same "code: reason" form as before U12.</summary>
    private static JobProgressMessageEnvelope WithCode(string code, JobProgressMessageEnvelope reason)
        => new("jobs.collectionRunReason", Params(("code", code)), reason);

    /// <summary>Failure text from the adapter; <c>null</c> - the adapter said nothing.</summary>
    /// <remarks>
    /// ⚠ The text itself is source DATA (the language of the transport or PI server), not our
    /// wording: it goes as a parameter as is, only the frame is translated.
    /// </remarks>
    private static JobProgressMessageEnvelope? SourceDetail(string? detail)
        => string.IsNullOrWhiteSpace(detail) ? null : Reason("jobs.collectionSourceError", ("detail", Trim(detail)));

    private static Dictionary<string, string> Params(params (string Name, string Value)[] parameters)
        => parameters.ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);

    private static string Encode(JobProgressMessageEnvelope envelope) => JobProgressMessageCodec.Encode(envelope);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Instant(DateTime value) => value.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>Free text - no longer than <see cref="MaxDetailLength"/> (column <c>nvarchar(2000)</c>).</summary>
    private static string Trim(string text) => JobProgressMessageCodec.Shorten(text, MaxDetailLength);

    /// <summary>
    /// Closes the run as failed due to an authentication failure and returns
    /// the exception with which it must be aborted.
    /// </summary>
    /// <param name="runId">Collection run.</param>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="sourceCode">Entity code - what a person will look for in the summary.</param>
    /// <param name="covered">Intervals read COMPLETELY before the failure.</param>
    /// <param name="retrieved">How many points managed to be written.</param>
    /// <param name="detail">Failure text from the adapter; without a stack (FR-6.11).</param>
    /// <returns>The exception that aborts the run.</returns>
    /// <remarks>
    /// ⛔ Returns the exception rather than throwing it itself: otherwise the compiler would not see
    /// that execution does not continue, and after the call there would remain a "collection continues" branch
    /// that nobody will ever execute - and such branches later start being edited
    /// seriously.
    ///
    /// ⚠ Coverage for intervals READ before the failure is written. Throwing it away
    /// together with the run would mean collecting them a second time after the credentials
    /// are fixed.
    ///
    /// ⚠ <c>CancellationToken.None</c> deliberately: the run log must close
    /// even when the job has already been cancelled - otherwise the run stays
    /// "Running" forever, and it will be waited on instead of looking at
    /// the source.
    /// </remarks>
    private async Task<Exception> FailAuthenticationAsync(
        long runId,
        int sourceEntityId,
        string sourceCode,
        IReadOnlyList<TimeInterval> covered,
        int retrieved,
        string? detail)
    {
        var message = Compose(CollectionFailure.AuthenticationRefused(sourceCode), detail);

        await store
            .WriteCoverageAsync(runId, sourceEntityId, covered, CancellationToken.None)
            .ConfigureAwait(false);

        // ⚠ U12: the run log gets an envelope (key `jobs.collectionAuthRefused`),
        // recognized by CollectionFailure.IsAuthenticationRefusal by the key.
        await store
            .FinishRunAsync(
                runId,
                CollectionFailure.FailedStatus,
                retrieved,
                CollectionFailure.AuthenticationRefusedReason(
                    sourceCode, string.IsNullOrWhiteSpace(detail) ? null : Trim(detail)),
                CancellationToken.None)
            .ConfigureAwait(false);

        return new SourceAuthenticationException(
            AuthenticationRefused,
            message,
            new Dictionary<string, object?>
            {
                // ⚠ Only Details carries the key - `message` (above) stays text:
                // it goes to the immediate alert (`CollectionJob.AlertAuthenticationAsync`)
                // and the job log, while messageKey only affects the Detail
                // of the http response (ResolveGenericMessageAsync), not ex.Message.
                ["messageKey"] = "err.ECR-INT-0502.authenticationRefused",
                ["sourceEntityId"] = sourceEntityId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["sourceCode"] = sourceCode,
            });
    }

    /// <summary>
    /// Closes the run after an unexpected exception: coverage for FULLY
    /// read intervals, status and reason go to <c>itg.CollectionRun</c>, the exception itself goes to the log.
    /// </summary>
    /// <param name="runId">Collection run.</param>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="covered">Fully read intervals; <c>[]</c> - coverage was already written.</param>
    /// <param name="status">Closing status.</param>
    /// <param name="retrieved">How many points managed to be written.</param>
    /// <param name="message">Reason for the run log - without a stack (FR-6.11).</param>
    /// <param name="cause">The exception that aborted the run; the stack goes to the log only.</param>
    /// <remarks>
    /// ⚠ <c>CancellationToken.None</c> - for the same reason as in
    /// <see cref="FailAuthenticationAsync"/>: the log must close even
    /// when the job has already been cancelled.
    /// <para>
    /// ⛔ The close's own failure (the database is down) is only logged and does NOT replace
    /// the primary exception: the caller keeps throwing the cause, not the consequence.
    /// </para>
    /// </remarks>
    private async Task CloseAfterFailureAsync(
        long runId,
        int sourceEntityId,
        IReadOnlyList<TimeInterval> covered,
        string status,
        int retrieved,
        string message,
        Exception cause)
    {
        LogRunFailed(log, runId, sourceEntityId, status, cause);

        try
        {
            await store
                .WriteCoverageAsync(runId, sourceEntityId, covered, CancellationToken.None)
                .ConfigureAwait(false);

            await store
                .FinishRunAsync(runId, status, retrieved, message, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception closeFailure)
        {
            LogRunNotClosed(log, runId, sourceEntityId, closeFailure);
        }
    }

    /// <summary>Type and the deepest message of an exception - without the stack.</summary>
    /// <remarks>
    /// ⚠ The deepest: in <c>DbUpdateException</c> the own text is "see inner
    /// exception", and it is the inner one that says WHICH constraint was violated.
    /// </remarks>
    private static string Describe(Exception ex, long runId)
        => SafeErrorText.IsOwn(ex)
            ? $"{ex.GetType().Name}: {ex.Message}"
            : $"{ex.GetType().Name} ({SafeErrorText.CodeOf(ex)}); the details are in the server log for run {runId.ToString(CultureInfo.InvariantCulture)}";

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "CollectionRunner: прогін {RunId} сутності {SourceEntityId} обірвано винятком; закривається як {Status}.")]
    private static partial void LogRunFailed(
        ILogger logger, long runId, int sourceEntityId, string status, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "CollectionRunner: прогін {RunId} сутності {SourceEntityId} не вдалося закрити після збою — лишається Running.")]
    private static partial void LogRunNotClosed(
        ILogger logger, long runId, int sourceEntityId, Exception exception);

    /// <summary>How many characters of text from the adapter go into the run log.</summary>
    /// <remarks>
    /// <c>itg.CollectionRun.ErrorMessage</c> is <c>nvarchar(2000)</c>. The failure
    /// reason must fit TOGETHER with our wording, otherwise the database
    /// would truncate the record, and truncate exactly what we added.
    /// </remarks>
    private const int MaxDetailLength = 900;

    /// <summary>Our wording plus the reason from the source.</summary>
    private static string Compose(string message, string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return message;
        }

        var trimmed = detail.Length > MaxDetailLength ? detail[..MaxDetailLength] : detail;

        return $"{message} Причина від джерела: {trimmed}";
    }

    /// <summary>What to read: the requested range plus older gaps - in chunks (D-462).</summary>
    /// <returns>Intervals to read and how many of the first ones are chunks of the requested range.</returns>
    /// <remarks>
    /// ⛔ Audit I1-04: the requested range goes FIRST, gaps after it (the oldest
    /// first among them). Coverage is written per entity, so an attribute that
    /// stably fails (deleted in AF, <c>ECR-INT-0503</c>/<c>0422</c>)
    /// keeps a gap of up to 45 days open, and every run re-reads it for
    /// all attributes. When the fresh range was last, a sequential adapter
    /// (PiSqlClient) exhausted the run limit (<see cref="DefaultMaxRunDuration"/>)
    /// on the gap, and new data for ALL attributes of the entity did not arrive at all.
    /// A gap does not suffer from the order: what was read before the cut-off is covered
    /// (audit B3), and the next run continues from where it stopped.
    /// <para>
    /// ⛔ D-462: both the requested range and the gaps are cut into chunks of <see cref="CollectionRunnerOptions.ChunkSize"/>
    /// in increasing time order. A sequential adapter reads an interval attribute by attribute, and coverage is counted only
    /// for what ALL attributes read - a yearly interval of fifty tags was not covered by a single minute until
    /// it was read completely, and a clock cut-off lost everything. A chunk is the unit of coverage and continuation.
    /// </para>
    /// </remarks>
    private async Task<(List<TimeInterval> Work, int Requested)> PlanAsync(
        int sourceEntityId, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var gaps = await catchUp
            .PlanAsync(sourceEntityId, fromUtc - CatchUpLookback, ct)
            .ConfigureAwait(false);

        // The requested range is ALWAYS read, even if coverage for it
        // already exists: the source rewrites values retroactively, and "already collected" does not
        // mean "the same number".
        var work = Chunks(new TimeInterval(fromUtc, toUtc), settings.ChunkSize).ToList();
        var requested = work.Count;

        work.AddRange(gaps
            .Where(g => g.From < fromUtc)
            .Select(g => new TimeInterval(g.From, g.To < fromUtc ? g.To : fromUtc))
            .Where(g => g.ToUtc > g.FromUtc)
            .SelectMany(g => Chunks(g, settings.ChunkSize)));

        return (work, requested);
    }

    /// <summary>Cuts an interval into chunks no longer than <paramref name="size"/>; <c>null</c> - the whole interval.</summary>
    /// <param name="interval">Interval.</param>
    /// <param name="size">Chunk length.</param>
    /// <returns>Chunks in increasing time order, without gaps or overlaps.</returns>
    /// <remarks>
    /// ⚠ Chunk boundaries are from the START of the interval, not aligned to the day: a continuation (D-462) starts from an arbitrary
    /// timestamp, and alignment would give a first stub chunk with no benefit.
    /// </remarks>
    internal static IEnumerable<TimeInterval> Chunks(TimeInterval interval, TimeSpan? size)
    {
        if (size is not { } step || step <= TimeSpan.Zero || interval.ToUtc - interval.FromUtc <= step)
        {
            yield return interval;
            yield break;
        }

        for (var start = interval.FromUtc; start < interval.ToUtc; start += step)
        {
            var end = interval.ToUtc - start > step ? start + step : interval.ToUtc;
            yield return new TimeInterval(start, end);
        }
    }

    /// <summary>Remembers the page timestamps if the chunk is subject to deletion of vanished points (D-462).</summary>
    /// <param name="state">Attribute cursor in the chunk.</param>
    /// <param name="points">Raw page - together with the points the previous page already returned.</param>
    /// <param name="interval">Chunk.</param>
    /// <param name="window">Requested range of the run.</param>
    private void Track(PathCursor state, IReadOnlyList<SourceDataPoint> points, TimeInterval interval, TimeInterval window)
    {
        if (!settings.DeleteMissingPoints || state.Untracked || !InWindow(interval, window))
        {
            return;
        }

        state.Seen ??= [];

        foreach (var point in points)
        {
            state.Seen.Add(point.Timestamp);

            // ⛔ Audit 31.10 (G1): a timestamp OUTSIDE the requested chunk [from, to) - a sign that the source returns time in a different
            // scale (RTQP without a zone, redefined as UTC but actually local): then "what is not among the timestamps" is
            // not what is absent in PI, and deletion would erase the untouched part of each chunk on every run. The
            // interpretation of the zone itself does not change - only deletion for such a chunk is not performed.
            if (point.Timestamp < interval.FromUtc || point.Timestamp >= interval.ToUtc)
            {
                state.RemovalUnsafe ??= "outOfChunk";
            }
        }

        // ⚠ A memory safeguard, not a rule: a chunk in which an attribute has more timestamps than the ceiling is not subject to deletion
        // at all (better an extra point than a set of timestamps of hundreds of megabytes).
        if (state.Seen.Count > CollectionRunnerOptions.MaxTrackedTimestamps)
        {
            state.Seen = null;
            state.Untracked = true;
        }
    }

    /// <summary>The chunk lies in the REQUESTED range of the run (the window), not in a catch-up gap.</summary>
    private static bool InWindow(TimeInterval interval, TimeInterval window)
        => interval.FromUtc >= window.FromUtc && interval.ToUtc <= window.ToUtc;

    /// <summary>
    /// Deletes raw points of an attribute that the source no longer returns for a FULLY read chunk of the window (D-462).
    /// </summary>
    /// <param name="runId">Run.</param>
    /// <param name="sourceEntityId">Entity.</param>
    /// <param name="state">Attribute cursor: the chunk is fully read, the timestamps are in <see cref="PathCursor.Seen"/>.</param>
    /// <param name="interval">Chunk.</param>
    /// <param name="window">Requested range of the run.</param>
    /// <param name="pausedPaths">Attributes on pause - this run did not write their points and does not delete them.</param>
    /// <returns>How many points were deleted.</returns>
    /// <remarks>
    /// ⛔ Deletion happens ONLY for a chunk that the attribute read to the end without a single failure (the call is from the
    /// "no tail" branch: no transport error, failure, partial failure or clock cut-off) and only in the window
    /// (the requested range). A successful EMPTY response is also a response (product owner decision, D-462):
    /// all our points of the chunk are deleted, and the number deleted goes to the log (Information), so that a silent archive
    /// failure would be visible. An error is never considered emptiness - it does not reach this branch.
    /// <para>
    /// ⚠ The consequences go the same way as any change of the raw layer: materialization recalculates the period (the
    /// materialization window contains the collection window), the patcher does not touch human edits, closed periods and submitted sheets, and
    /// recalculation triggers <c>ICalculationTrigger</c> only if the number in the cell actually changed.
    /// </para>
    /// </remarks>
    private async Task<int> RemoveMissingAsync(
        long runId, int sourceEntityId, PathCursor state, TimeInterval interval, TimeInterval window,
        HashSet<string> pausedPaths)
    {
        if (state.Seen is not { } seen || pausedPaths.Contains(state.Path) || !InWindow(interval, window))
        {
            return 0;
        }

        state.Seen = null;

        if (state.RemovalUnsafe is { } unsafeReason)
        {
            state.RemovalUnsafe = null;
            LogRemovalSkipped(log, runId, sourceEntityId, state.Path, unsafeReason, interval.FromUtc, interval.ToUtc);
            return 0;
        }

        // ⚠ Without the run token: deletion is one short statement under a table lock, the timestamps are already read, and
        // a cut-off in the middle would only mean a repeat next time.
        var removed = await store
            .DeleteMissingRawPointsAsync(
                sourceEntityId, state.Path, interval.FromUtc, interval.ToUtc, seen, CancellationToken.None)
            .ConfigureAwait(false);

        if (removed > 0)
        {
            LogPointsRemoved(log, runId, sourceEntityId, state.Path, removed, interval.FromUtc, interval.ToUtc);
        }

        return removed;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "CollectionRunner: прогін {RunId} сутності {SourceEntityId}: зниклі точки атрибута {SourcePath} за [{FromUtc}, {ToUtc}) НЕ видалено — відповідь не доводить відсутності ({Reason}: outOfChunk — мітка поза шматком, ймовірно зсув поясу; secondary — запасна адреса, Collection:DeleteMissingOnSecondary; unreliable — пропущені чи лише помилкові елементи). Прочитане збережено (D-462, аудит 31.10).")]
    private static partial void LogRemovalSkipped(
        ILogger logger, long runId, int sourceEntityId, string sourcePath, string reason, DateTime fromUtc, DateTime toUtc);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "CollectionRunner: прогін {RunId} сутності {SourceEntityId}: {Removed} сирих точок атрибута {SourcePath} видалено — джерело за [{FromUtc}, {ToUtc}) їх більше не віддає (D-462).")]
    private static partial void LogPointsRemoved(
        ILogger logger, long runId, int sourceEntityId, string sourcePath, int removed, DateTime fromUtc, DateTime toUtc);

    /// <summary>Reads one interval of one attribute, turning a failure into a result.</summary>
    /// <remarks>
    /// ⚠ A source exception is extinguished here and only here. Higher up it would mean that
    /// AF unavailability brings down the whole job - and with it the intervals that
    /// were read.
    /// </remarks>
    private async Task<ReadOutcome> ReadAsync(
        IExternalDataSource adapter,
        int dataSourceId,
        int sourceEntityId,
        string path,
        TimeInterval interval,
        IReadOnlyDictionary<string, string> elementIds,
        CancellationToken ct)
    {
        var request = new CollectionRequest(
            dataSourceId, sourceEntityId, path, interval.FromUtc, interval.ToUtc, MaxPointsPerRequest)
        {
            ElementId = elementIds.GetValueOrDefault(path),
        };

        try
        {
            // ⛔ source-test-hang: the ODBC driver (PI SQL Client) on a half-open socket honors neither CommandTimeout
            // nor token cancellation - without WaitAsync the run clock (watchdog, run limit) would fire only when
            // the Windows TCP stack closes the socket (minutes). The adapter closes an abandoned read itself: the token is already cancelled, and
            // the connection is not returned to the pool (ConnectionSlot).
            return new ReadOutcome(
                await adapter.ReadAsync(request, ct).WaitAsync(ct).ConfigureAwait(false), null, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SourceAuthenticationException ex)
        {
            // ⛔ An authentication failure is NOT reduced to "source unavailable"
            // (`H-20`). This is exactly where it used to be lost: the branch below extinguished any
            // exception into an ordinary failure, after which the run went to catch-up
            // and finished successfully.
            return new ReadOutcome(null, ex.ErrorCode, ex.Message, Unauthorized: true);
        }
        catch (Exception ex)
        {
            return Refused(ex);
        }
    }

    /// <summary>An adapter failure - as a read result, classified by exception type.</summary>
    /// <remarks>
    /// ⛔ An exception with a catalog code (<see cref="EcrException"/>,
    /// <see cref="DomainException"/>) keeps its OWN code, key
    /// (<c>Details["messageKey"]</c>) and parameters. Previously any exception
    /// became <c>ECR-INT-0503</c> with the adapter's sentence: "source data
    /// unreadable" (<c>ECR-INT-0422</c> <c>.timestampUnreadable</c>, HSE301 A7)
    /// was passed off as "source unavailable", and the reason went as a Ukrainian
    /// sentence in any UI language.
    /// <para>
    /// Only raw transport exceptions (<see cref="HttpRequestException"/>,
    /// <c>SqlException</c>, timeout, etc.) are <c>ECR-INT-0503</c>, as before.
    /// The text is without a stack (FR-6.11): it goes to <c>itg.CollectionRun</c>, and this
    /// log is visible in the maintenance interface.
    /// </para>
    /// </remarks>
    private ReadOutcome Refused(Exception ex) => ex switch
    {
        SourceAuthenticationException auth => new ReadOutcome(null, auth.ErrorCode, auth.Message, Unauthorized: true),
        EcrException coded when IsCatalogCode(coded.ErrorCode)
            => new ReadOutcome(null, coded.ErrorCode, coded.Message, Reason: CodedReason(coded.Details, coded.Message)),
        DomainException coded when IsCatalogCode(coded.ErrorCode)
            => new ReadOutcome(null, coded.ErrorCode, coded.Message, Reason: CodedReason(coded.Details, coded.Message)),
        _ => UnexpectedSourceOutcome(ex),
    };

    /// <summary>
    /// A raw transport exception: <see cref="ReadOutcome.Message"/> stays English text for the log, and the reason
    /// for the reader is a catalog KEY (b29, adapters-language): previously this text went into <c>jobs.collectionSourceError</c>
    /// as the <c>detail</c> parameter as is, i.e. in English in a Russian or Kazakh interface.
    /// </summary>
    private ReadOutcome UnexpectedSourceOutcome(Exception ex)
    {
        var message = UnexpectedSourceFailure(ex, out var correlationId);

        // The product's own exception (without a catalog code) carries the developer's own text - it goes as is (`SourceDetail`).
        JobProgressMessageEnvelope? reason = ex switch
        {
            HttpRequestException { StatusCode: { } status }
                => Reason("jobs.collectionSourceHttp", ("status", Number((int)status)), ("correlation", correlationId)),
            _ when SafeErrorText.IsOwn(ex) => null,
            _ when SafeErrorText.IsDatabaseError(ex)
                => Reason("jobs.collectionSourceDatabase", ("correlation", correlationId)),
            _ => Reason("jobs.collectionSourceUnexpected", ("code", SafeErrorText.CodeOf(ex)), ("correlation", correlationId)),
        };

        return new ReadOutcome(null, SourceUnavailable, message, Reason: reason);
    }

    /// <summary>
    /// A rule that stopped the run: with a catalog key in <c>Details</c> - a nested reason in the reader's language
    /// (<c>jobs.collectionRuleFailedKeyed</c>); without a key - the exception sentence as is (<c>jobs.collectionRuleFailed</c>, old rows).
    /// </summary>
    private static JobProgressMessageEnvelope RuleFailedReason(BusinessRuleException ex)
        => ex.Details?.GetValueOrDefault("messageKey") is string { Length: > 0 }
            ? Reason("jobs.collectionRuleFailedKeyed", ("code", ex.ErrorCode)) with { Inner = CodedReason(ex.Details, ex.Message) }
            : Reason("jobs.collectionRuleFailed", ("code", ex.ErrorCode), ("error", Trim(ex.Message)));

    /// <summary>
    /// Run failure reason: the product's own exception - its text (<paramref name="ownKey"/>, parameter <c>error</c>); the rest -
    /// key <paramref name="internalKey"/> with type, code and run number (the exception text goes to the server log, FR-6.11).
    /// </summary>
    private static JobProgressMessageEnvelope FailureReason(string ownKey, string internalKey, Exception ex, long runId)
        => SafeErrorText.IsOwn(ex)
            ? Reason(ownKey, ("error", Trim(Describe(ex, runId))))
            : Reason(
                internalKey, ("type", ex.GetType().Name), ("code", SafeErrorText.CodeOf(ex)),
                ("run", runId.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Failure text of a raw transport exception - without its <c>Message</c>.</summary>
    /// <remarks>
    /// ⛔ SEC (TIER2): the <c>Message</c> of a transport exception (<c>HttpRequestException</c>,
    /// <c>SqlException</c>, <c>SocketException</c>) names the host, port, URL, server; it
    /// landed in <c>itg.CollectionRun.ErrorMessage</c>, progress and further to the client and
    /// notifications. Now: the HTTP response code (if any) or the catalog code plus a correlation;
    /// the full exception is in the server log under the same correlation.
    /// </remarks>
    private string UnexpectedSourceFailure(Exception ex, out string correlationId)
    {
        correlationId = SafeErrorText.NewCorrelationId();
        LogSourceReadFailed(log, correlationId, ex);

        return ex is HttpRequestException { StatusCode: { } status }
            ? $"The source answered HTTP {(int)status} (correlation {correlationId})."
            : SafeErrorText.For(ex, correlationId, "the source request");
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "CollectionRunner: джерело відмовило несподіваним винятком; кореляція {CorrelationId}.")]
    private static partial void LogSourceReadFailed(ILogger logger, string correlationId, Exception exception);

    /// <summary>Error catalog code: <c>ECR-&lt;AREA&gt;-&lt;NNNN&gt;</c>.</summary>
    private static bool IsCatalogCode(string? code)
        => code is not null && CatalogCode().IsMatch(code);

    [System.Text.RegularExpressions.GeneratedRegex(@"^ECR-[A-Z]+-\d{4}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex CatalogCode();

    /// <summary>
    /// Failure reason with a catalog code: the adapter's key and substitutions; without a key - the sentence as is.
    /// </summary>
    /// <remarks>
    /// ⚠ Parameters are strings, each no longer than <see cref="MaxParamLength"/>:
    /// the reason goes both into the run's <c>ErrorMessage</c> and the event's <c>Details</c>
    /// (<c>nvarchar(1000)</c>).
    /// </remarks>
    private static JobProgressMessageEnvelope? CodedReason(IReadOnlyDictionary<string, object?>? details, string message)
    {
        if (details?.GetValueOrDefault("messageKey") is not string { Length: > 0 } key)
        {
            return SourceDetail(message);
        }

        var parameters = details
            .Where(d => d.Key != "messageKey" && d.Value is not null)
            .ToDictionary(
                d => d.Key,
                d => JobProgressMessageCodec.Shorten(
                    Convert.ToString(d.Value, CultureInfo.InvariantCulture) ?? string.Empty, MaxParamLength),
                StringComparer.Ordinal);

        return new JobProgressMessageEnvelope(key, parameters.Count == 0 ? null : parameters);
    }

    /// <summary>Ceiling of one failure reason parameter from the adapter.</summary>
    private const int MaxParamLength = 200;

    /// <summary>
    /// A DATA failure, not a source failure: a catalog code that is neither unavailability
    /// (<c>0503</c>) nor authentication (<c>0502</c>), and its own reason key.
    /// </summary>
    /// <remarks>
    /// ⚠ An unavailable source is a delay (FR-11.3), it passes by itself and is not an event in
    /// the coverage log; unreadable data will not pass by itself.
    /// </remarks>
    private static bool IsDataRefusal(ReadOutcome outcome)
        => outcome is { Collected: null, Unauthorized: false, Reason: not null, ErrorCode: { } code }
           && code != SourceUnavailable
           && code != AuthenticationRefused;

    /// <summary>
    /// Checks units and saves points. A mapping whose unit changed
    /// is paused with a mark, and its points are not written (FR-16.9).
    /// </summary>
    /// <remarks>
    /// ⛔ The MAPPING stops, not the run: previously `ECR-INT-0422` brought down the entire
    /// entity collection, and attributes with the correct unit were left without data too.
    /// There was no silent conversion before and there is none now - no point of a changed
    /// attribute is written until a person decides.
    /// </remarks>
    private async Task<SaveOutcome> SaveAsync(
        long runId,
        int sourceEntityId,
        IReadOnlyList<SourceDataPoint> points,
        IReadOnlyList<EntityFieldMap> maps,
        UnitCatalogSnapshot units,
        HashSet<string> pausedPaths,
        CancellationToken ct)
    {
        if (points.Count == 0)
        {
            return new SaveOutcome(0, null, null);
        }

        JobProgressMessageEnvelope? unitChange = null;

        foreach (var point in points)
        {
            var map = maps.FirstOrDefault(
                m => string.Equals(m.SourceField, point.SourcePath, StringComparison.OrdinalIgnoreCase));

            if (map is null
                || pausedPaths.Contains(map.SourceField)
                || SourceUnitConverter.IsDeclaredUnit(map.SourceUnitId, point.SourceUnitSymbol, units))
            {
                continue;
            }

            var actualCode = point.SourceUnitSymbol!;
            // ⛔ Z2-02: PI symbol (`Sm3/d`) → catalog unit by the same rule as the check above: otherwise the pause
            // would not know the new unit, and accepting it without a manual choice would be impossible (`pendingUnitNotInCatalog`).
            int? actualId = BoundaryUnitConversion.ResolveSourceSymbol(actualCode, units)?.Id;

            await store
                .PauseForSourceUnitChangeAsync(map.Id, actualCode, actualId, ct)
                .ConfigureAwait(false);

            pausedPaths.Add(map.SourceField);
            unitChange ??= Reason(
                "jobs.collectionUnitChanged",
                ("path", map.SourceField),
                ("actual", actualCode),
                ("declared", map.SourceUnitId?.ToString(CultureInfo.InvariantCulture) ?? "—"));
        }

        var accepted = pausedPaths.Count == 0
            ? points
            : points.Where(p => !pausedPaths.Contains(p.SourcePath)).ToList();

        var written = accepted.Count == 0
            ? 0
            : await store.UpsertRawPointsAsync(runId, sourceEntityId, accepted, ct).ConfigureAwait(false);

        // The timestamp comes from what went to the storage; if nothing was written there is nothing to materialize.
        return new SaveOutcome(written, unitChange, written > 0 ? accepted.Min(p => p.Timestamp) : null);
    }

    /// <summary>
    /// Page points without those the previous page already returned (bound ≥).
    /// </summary>
    /// <param name="points">Page in source order.</param>
    /// <param name="carried">How many points with each timestamp ≥ cursor have already been read.</param>
    /// <remarks>
    /// ⚠ Exactly as many first points with the timestamp are discarded as have already been
    /// read - not "all with this timestamp": points with an identical timestamp that did not
    /// fit in the previous batch come after those read and must stay.
    /// </remarks>
    private static IReadOnlyList<SourceDataPoint> Fresh(
        IReadOnlyList<SourceDataPoint> points, Dictionary<DateTime, int> carried)
    {
        if (carried.Count == 0)
        {
            return points;
        }

        var left = new Dictionary<DateTime, int>(carried);
        var fresh = new List<SourceDataPoint>(points.Count);

        foreach (var point in points)
        {
            if (left.TryGetValue(point.Timestamp, out var skip) && skip > 0)
            {
                left[point.Timestamp] = skip - 1;
                continue;
            }

            fresh.Add(point);
        }

        return fresh;
    }

    /// <summary>How many points with each timestamp ≥ <paramref name="cursor"/> are on the page.</summary>
    /// <remarks>
    /// Counted over the RAW page, including discarded duplicates: they too
    /// lie at ≥ cursor and the next page will return them again.
    /// </remarks>
    private static Dictionary<DateTime, int> Carried(IReadOnlyList<SourceDataPoint> points, DateTime cursor)
    {
        var carried = new Dictionary<DateTime, int>();

        foreach (var point in points)
        {
            if (point.Timestamp >= cursor)
            {
                carried[point.Timestamp] = carried.GetValueOrDefault(point.Timestamp) + 1;
            }
        }

        return carried;
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    /// <summary>Batch save result.</summary>
    /// <param name="Written">How many points were written.</param>
    /// <param name="UnitChange">Envelope reason for a unit change; <c>null</c> - there was none.</param>
    /// <param name="Earliest">Earliest timestamp of the written points; <c>null</c> - nothing was written.</param>
    private sealed record SaveOutcome(int Written, JobProgressMessageEnvelope? UnitChange, DateTime? Earliest);

    /// <summary>Attributes we read for the entity.</summary>
    /// <remarks>
    /// Field mappings define WHAT to read. If there are none, the entity
    /// itself is read - this is the normal case for a single-attribute tag.
    /// <para>
    /// ⛔ FEATURE-PI-DATA-FLOW §2.9: an entity saved by the flat catalog has code <c>0001|Name_En</c> and path
    /// <c>0001</c> (the element name) - the path gave the pair (0001, 0001) → 0 points. A path without <c>|</c> that is a prefix of
    /// the code before <c>|</c> is an element path, and the attribute address is the code.
    /// </para>
    /// <para>
    /// PI-FLOW-C: kinds that are not attributes (element template, view, event template, event template attribute) WITHOUT
    /// mappings are not collected as points - empty. ⛔ Review #1092: mappings first and for any kind: the collection
    /// job launches this run for an event template exactly when mappings EXIST, and the kind ahead of them lost points silently.
    /// </para>
    /// <para>
    /// ⛔ Review #1092: a path that starts with <c>?</c> is a catalog navigation token (<c>?element=ID</c>,
    /// <c>?template=...</c>; <c>?</c> is forbidden in AF names), not an address: it does not exist (rows saved before the
    /// client fix are read by code - for an element it is its name).
    /// </para>
    /// </remarks>
    internal static List<string> Paths(SourceEntity entity, IReadOnlyList<EntityFieldMap> maps)
    {
        if (maps.Count > 0)
        {
            return [.. maps.Select(m => m.SourceField)];
        }

        if (entity.Kind is SourceEntityKind.ElementTemplate or SourceEntityKind.TemplateView
            or SourceEntityKind.EventTemplate or SourceEntityKind.EventTemplateAttribute)
        {
            return [];
        }

        var entityPath = entity.EntityPath is { } raw && raw.StartsWith('?') ? null : entity.EntityPath;

        if (entityPath is { } path
            && !path.Contains('|', StringComparison.Ordinal)
            && entity.Code.StartsWith(path + "|", StringComparison.Ordinal))
        {
            return [entity.Code];
        }

        return [entityPath ?? entity.Code];
    }

    /// <summary>
    /// <see cref="Paths"/> + PI-FLOW-C (DESIGN §1a): a template attribute without mappings (<c>template|attribute</c>) is expanded by the adapter
    /// to <c>element|attribute</c> of each template element; raw keys are <c>element|attribute</c>.
    /// </summary>
    internal static async Task<List<string>> PathsAsync(
        IExternalDataSource adapter, SourceEntity entity, IReadOnlyList<EntityFieldMap> maps, CancellationToken ct)
        => (await AddressesAsync(adapter, entity, maps, ct).ConfigureAwait(false)).Paths;

    /// <summary>
    /// ✎ all1217-pi-data-flow: collection addresses + the AF element ID of each address (where known). AF element names are NOT unique
    /// (live source: two "1300-EDV-001" in different branches) - the adapter reads by ID when it is present
    /// (<see cref="CollectionRequest.ElementId"/>); the name in the address stays for display and the point's natural key.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>element / element attribute with <see cref="SourceElementIdState.Resolved"/> - the entity ID for each address whose
    /// element is <see cref="SourceEntity.ElementName"/>;</item>
    /// <item><see cref="SourceElementIdState.Ambiguous"/> - refusal <c>ECR-INT-0422</c> (<c>elementAmbiguous</c>): the system does not
    /// guess which of the same-named elements was meant; the administrator chooses in the reconciliation list;</item>
    /// <item>template attribute - expansion with the ID of each element; same-named template elements get different addresses
    /// <c>name{ID}|attribute</c> (<c>{}</c> are forbidden in AF names - there is no clash with a real name), rather than being merged into one.</item>
    /// </list>
    /// </remarks>
    /// <param name="adapter">Source adapter.</param>
    /// <param name="entity">Collection entity.</param>
    /// <param name="maps">Entity mappings.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="keyStore">
    /// ✎ review L #1312 MED-2: memory of issued addresses; <c>null</c> - no memory (same-named ones are all <c>name{ID}</c>).
    /// </param>
    /// <param name="sourceEntityId">Entity whose addresses are remembered.</param>
    internal static async Task<(List<string> Paths, IReadOnlyDictionary<string, string> ElementIds)> AddressesAsync(
        IExternalDataSource adapter, SourceEntity entity, IReadOnlyList<EntityFieldMap> maps, CancellationToken ct,
        ISourceElementKeyStore? keyStore = null, int sourceEntityId = 0)
    {
        var paths = Paths(entity, maps);
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (entity.AddressesElement && entity.ElementIdState == SourceElementIdState.Ambiguous)
        {
            throw new BusinessRuleException(
                IExternalDataSource.QueryRefusedCode,
                $"Ім'я елемента «{entity.ElementName}» неоднозначне в джерелі: оберіть елемент у звірці ID.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = ElementAmbiguousKey,
                    ["element"] = entity.ElementName,
                });
        }

        if (entity.Kind != SourceEntityKind.TemplateAttribute || maps.Count > 0)
        {
            if (entity.AddressesElement && entity.ElementIdState == SourceElementIdState.Resolved
                && entity.ExternalElementId is { } id)
            {
                foreach (var path in paths.Where(p => string.Equals(ElementOf(p), entity.ElementName, StringComparison.OrdinalIgnoreCase)))
                {
                    ids[path] = id;
                }
            }

            return (paths, ids);
        }

        // ✎ review L #1312 MED-2: issued addresses (address → element ID) - the point key does not move when a same-named
        // element appears in AF; new issues are remembered before reading values.
        IReadOnlyDictionary<string, string> owners = keyStore is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : await keyStore.GetElementKeysAsync(sourceEntityId, ct).ConfigureAwait(false);
        var issued = new List<SourceElementAddress>();

        var expanded = new List<string>();
        foreach (var path in paths)
        {
            var addresses = adapter is ITemplateElementExpansionSource withIds
                ? await withIds.ExpandTemplateAttributeElementsAsync(entity.DataSourceId, path, owners, ct).ConfigureAwait(false)
                : [.. (await adapter.ExpandTemplateAttributeAsync(entity.DataSourceId, path, ct).ConfigureAwait(false))
                    .Select(p => new SourceElementAddress(p, null))];

            issued.AddRange(addresses.Where(a => a.ElementId is not null && !owners.ContainsKey(a.Path)));

            foreach (var address in addresses)
            {
                if (expanded.Contains(address.Path, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                expanded.Add(address.Path);
                if (address.ElementId is { } elementId)
                {
                    ids[address.Path] = elementId;
                }
            }
        }

        if (keyStore is not null && issued.Count > 0)
        {
            await keyStore.AddElementKeysAsync(sourceEntityId, issued, ct).ConfigureAwait(false);
        }

        return (expanded, ids);
    }

    /// <summary>Failure key: the element name is ambiguous (<see cref="SourceElementIdState.Ambiguous"/>).</summary>
    public const string ElementAmbiguousKey = "err.ECR-INT-0422.elementAmbiguous";

    /// <summary>Element of the address <c>element|attribute</c> (or the whole address without <c>|</c>).</summary>
    /// <remarks>
    /// ✎ review L #1312 MED-2 (consumer audit): the <c>{ID}</c> suffix is DELIBERATELY not trimmed here - the address <c>name{ID}|attribute</c>
    /// carries its own ID (<c>PiSqlClientElementIds.RequestElementId</c>), and the entity ID must not override it. Reading the name -
    /// <c>PiSqlClientDataSource.Split</c> / <c>ElementNameOf</c>.
    /// </remarks>
    private static string ElementOf(string path)
    {
        var split = path.IndexOf('|', StringComparison.Ordinal);
        return split > 0 ? path[..split] : path;
    }

    private static int Percent(int done, int total)
        => total <= 0 ? 100 : Math.Clamp(done * 100 / total, 0, 99);

    /// <summary>The source is unavailable for one of three reasons - each with its own <c>messageKey</c>.</summary>
    /// <param name="message">Fallback server sentence (log; the resolver replaces it for the client).</param>
    /// <param name="sourceEntityId">Source entity that started the run.</param>
    /// <param name="messageKey">Catalog key - the same fact regardless of WHAT exactly is unavailable.</param>
    /// <param name="extra">Additional substitution (`dataSourceId`/`transport`) - as a raw string.</param>
    private static BusinessRuleException Unavailable(
        string message, int sourceEntityId, string messageKey, (string Key, string Value)? extra = null)
    {
        var details = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["messageKey"] = messageKey,
            ["sourceEntityId"] = sourceEntityId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        if (extra is { } pair)
        {
            details[pair.Key] = pair.Value;
        }

        return new(SourceUnavailable, message, details);
    }

    /// <summary>Result of one read attempt.</summary>
    /// <param name="Collected">What was read; <c>null</c> - the source refused.</param>
    /// <param name="ErrorCode">Failure code; <c>null</c> - there was no failure.</param>
    /// <param name="Message">Failure text - without a stack (FR-6.11).</param>
    /// <param name="Unauthorized">
    /// <c>true</c> - the source refused authentication (<c>H-20</c>): such a
    /// failure does not go to catch-up and is not retried.
    /// </param>
    /// <param name="Reason">
    /// Failure reason with a catalog code - the adapter's key and parameters
    /// (<see cref="CodedReason"/>); <c>null</c> - a raw exception or there was no failure.
    /// </param>
    /// <remarks>
    /// ⚠ The field is called <c>Collected</c>, not <c>Result</c>, deliberately:
    /// architecture rule 5 forbids blocking <c>.Result</c> and searches for it
    /// by text. A property with that name would make the rule noisy - and
    /// a rule that people are used to silencing with exceptions stops catching real cases.
    /// </remarks>
    private sealed record ReadOutcome(
        CollectionResult? Collected,
        string? ErrorCode,
        string? Message,
        bool Unauthorized = false,
        JobProgressMessageEnvelope? Reason = null);
}
