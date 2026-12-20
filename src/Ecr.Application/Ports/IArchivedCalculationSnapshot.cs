// src/Ecr.Application/Ports/IArchivedCalculationSnapshot.cs
namespace Ecr.Application.Ports;

/// <summary>
/// ✎ project-window stage 7, §10.4 (P6): snapshot of the computed values of an archived period (<c>arc.CalcSnapshotPeriod</c>,
/// <c>arc.CalcSnapshotRun</c>, <c>arc.CalcSnapshotBinding</c>, <c>arc.CalculationResult</c>; written only by
/// <c>arc.usp_ArchiveYear</c>, P4) — the source of bindings and overlay numbers in the API slice for a period with a marker.
/// </summary>
/// <remarks>
/// ⛔ Read only on <c>arc.*</c> (owner decision: the archive changes only by an explicit transfer/restore).
/// ⚠ A period WITHOUT a marker (live or archived before P4 — P6, without backfill) has no snapshot: the caller reads the live
/// <c>calc.*</c>/<c>cfg.*</c>, as before.
/// </remarks>
public interface IArchivedCalculationSnapshot
{
    /// <summary>Whether the period has a snapshot marker (<c>arc.CalcSnapshotPeriod</c>).</summary>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<bool> IsSnapshotPeriodAsync(int periodKey, CancellationToken ct);

    /// <summary>
    /// Active snapshot bindings of the period for the named tables — in the same shape as
    /// <see cref="IMethodologyStore.GetColumnResultBindingsAsync"/> (ascending <c>Id</c>; methodology versions — all).
    /// </summary>
    /// <param name="periodKey">Period with a marker.</param>
    /// <param name="tableDefIds">Tables.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ColumnResultBinding>> GetColumnResultBindingsAsync(
        int periodKey, IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// Snapshot numbers of a document for a period — by the same run selection rule as
    /// <see cref="ICalculationResultStore.ReadCurrentAsync"/> (the document's own run takes precedence over the project one).
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period with a marker.</param>
    /// <param name="filter">Narrowing (as <see cref="ICurrentResultFilterReader"/>); <c>null</c> = all numbers of the document.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentAsync(
        long documentId, int periodKey, CurrentResultFilter? filter, CancellationToken ct);

    /// <summary>
    /// ✎ P6b: resets this process's snapshot marker cache. Call AFTER a committed transfer of a year to the archive or
    /// restore from it (conductor P7/P8): otherwise until <c>MarkerLifetime</c> (30 s) the period would be read by the old marker —
    /// after a restore, from a snapshot that no longer exists (empty), after a transfer — live (the numbers are still the same).
    /// </summary>
    /// <remarks>Other processes (several nodes) pick up the change within <c>MarkerLifetime</c> at most.</remarks>
    public void InvalidatePeriodMarkers();
}
