// src/Ecr.Application/Ports/ICollectionRunner.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Executor of collection from an external source.
/// </summary>
/// <remarks>
/// ⚠ The port exists for a composition reason, not out of love for abstractions:
/// <c>CollectionJob</c> lives in <c>Ecr.Infrastructure</c>, and
/// <c>CollectionRunner</c> in <c>Ecr.Adapters.PiAf</c>, and these are <b>sibling</b>
/// projects (05-skeleton §4). Without the port the job could not call the collector
/// at all — or infrastructure would have to be linked to the adapter by a reference
/// that the architecture test catches immediately.
/// </remarks>
public interface ICollectionRunner
{
    /// <summary>Collects entity data for a range.</summary>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="fromUtc">Start of the range, inclusive.</param>
    /// <param name="toUtc">End of the range, exclusive.</param>
    /// <param name="progress">Progress for the background job.</param>
    /// <param name="ct">Cancellation.</param>
    /// <remarks>
    /// ⚠ A source refusal does <b>not</b> throw: the range stays
    /// uncovered and falls into catch-up. An exception here means that collecting
    /// is impossible altogether — a broken configuration or a changed source unit.
    /// </remarks>
    /// <returns>
    /// What the run actually changed: catch-up also reads gaps BEFORE
    /// <paramref name="fromUtc"/>, and the job must know for which range
    /// to carry the collected data into cells (audit I1-01).
    /// </returns>
    public Task<CollectionRunSummary> RunAsync(
        int sourceEntityId, DateTime fromUtc, DateTime toUtc, IJobProgress progress, CancellationToken ct);
}

/// <summary>Summary of a collection run.</summary>
/// <param name="ReadFromUtc">
/// From which moment the raw layer data could have changed: the requested start or,
/// if catch-up wrote older points, the timestamp of the earliest of them.
/// </param>
/// <param name="PointsWritten">How many points were written.</param>
/// <param name="Degraded">
/// The run was closed as <c>Degraded</c>: the source refused or did not finish in time, part of the range was not read (it will go
/// to catch-up). Points that managed to be written are written; but this is NOT a successful schedule run (I1-06).
/// </param>
/// <param name="NothingRead">
/// Review #1092: the entity has no address to read at all (a template without mappings, a template attribute without
/// elements). The schedule run is recorded (<c>LastRunAt</c>, dependents do not wait), but the watermark does NOT move:
/// there is no "collected up to" moment.
/// </param>
/// <param name="ResumeFromUtc">
/// D-462: the run was cut off by the clock (Q-250) in the middle of the REQUESTED range — the moment from which to continue it;
/// <c>null</c> — the requested range was covered to the end or the run was cut off not by the clock.
/// </param>
/// <remarks>
/// ⛔ Audit I1-01: without this, materialization was enqueued only for the requested window, and
/// points that catch-up added for last month never
/// reached its cells — the report went out with an understated number.
/// </remarks>
public sealed record CollectionRunSummary(
    DateTime ReadFromUtc, int PointsWritten, bool Degraded = false, DateTime? ResumeFromUtc = null,
    bool NothingRead = false);
