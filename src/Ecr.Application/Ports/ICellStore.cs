// src/Ecr.Application/Ports/ICellStore.cs

using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Access to cells. Hides the physical storage model: normalized or
/// hybrid (D-21). The use case does not know the difference.
/// </summary>
public interface ICellStore
{
    /// <summary>
    /// Table slice for a period. Empty cells are <b>not returned</b> — the client
    /// takes <c>ColumnDef.DefaultValue</c> (FR-3.8).
    /// Budget: p95 &lt; 600 ms on 500×60 (tz/08 §8.2).
    /// </summary>
    public Task<IReadOnlyList<CellRecord>> ReadSliceAsync(long tableInstanceId, CancellationToken ct);

    /// <summary>
    /// The same as <see cref="ReadSliceAsync(long, CancellationToken)"/> when
    /// the instance's period is already known to the caller.
    /// </summary>
    /// <remarks>
    /// ⚠ O3b (<c>WR-05</c>). The period is the partition key of <c>doc.TableInstance</c>;
    /// without it a lookup of the instance by <c>Id</c> reads all partitions. The period
    /// of the instance ITSELF must be passed: with a foreign one the result is empty.
    /// </remarks>
    public Task<IReadOnlyList<CellRecord>> ReadSliceAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ perf-doc93: the same as <see cref="ReadSliceAsync(long, PeriodKey, CancellationToken)"/>, but only cells of the rows
    /// <paramref name="rowIds"/> — the first screen of a large table (HSE401: 292 thousand cells, ~1 s of SQL for the whole slice).
    /// </summary>
    /// <remarks>The default implementation reads the whole slice and filters (test doubles); the DB store filters in SQL.</remarks>
    public async Task<IReadOnlyList<CellRecord>> ReadSliceOfRowsAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlySet<long> rowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowIds);
        var all = await ReadSliceAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false);
        return [.. all.Where(c => rowIds.Contains(c.Address.TableRowId))];
    }

    /// <summary>
    /// Slices of several tables in ONE query; an instance without a single non-empty
    /// cell does not appear in the result (look up its key via
    /// <see cref="IReadOnlyDictionary{TKey,TValue}.TryGetValue"/>, not via the
    /// indexer).
    /// </summary>
    /// <remarks>
    /// ⛔ Q-165 (phase 2 audit, performance). <see cref="ReadSliceAsync(long, CancellationToken)"/> in
    /// a loop over the document's tables is a database trip for each of ~90 tables;
    /// the calling method itself (<c>ValidateDocumentHandler</c>) already documents a
    /// budget of 3 s p95 per document, which ~90 queries do not fit.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesAsync(
        IReadOnlyList<long> tableInstanceIds, CancellationToken ct);

    /// <summary>
    /// The same as <see cref="ReadSlicesAsync(IReadOnlyList{long}, CancellationToken)"/>
    /// when all instances are of one known period (the document-period
    /// of a recalculation).
    /// </summary>
    /// <remarks>
    /// ⚠ O3b (<c>WR-05</c>): an instance of ANOTHER period does not appear in the result.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct);

    /// <summary>Values of specific cells.</summary>
    public Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadCellsAsync(
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct);

    /// <summary>
    /// ⚡ b31 issues-sql: the same as <see cref="ReadCellsAsync"/>, but the addresses of several periods in ONE query (the "by year"
    /// response: previously one query per period). The result is the same.
    /// </summary>
    /// <remarks>The default implementation — <see cref="ReadCellsAsync"/> (a query per period; test doubles).</remarks>
    public Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadCellsOfPeriodsAsync(
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
        => ReadCellsAsync(addresses, ct);

    /// <summary>
    /// Applies a set of changes in one transaction. Partial application is
    /// forbidden: either the whole batch or nothing (B04 §2.3).
    /// Budget: p95 &lt; 150 ms per 100 cells.
    /// </summary>
    /// <returns>
    /// New versions of the "touched" rows: <c>TableRow.Id</c> → <c>RowVersion</c> in
    /// Base64 — the same ones the commit will fix (there are no triggers on <c>doc.TableRow</c>,
    /// and after a "touch" the transaction does not change the rows).
    /// </returns>
    /// <remarks>
    /// ⚠ <c>WR-04</c> item 4: versions are returned from the "touch" <c>UPDATE</c>s themselves
    /// (<c>OUTPUT inserted.RowVersion</c>), so the caller does not need
    /// to re-read them after the commit. A row that the "touch" did not find (disappeared
    /// concurrently) is absent from the result — the caller decides whether to re-read.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, string>> ApplyAsync(CellChangeSet changes, CancellationToken ct);

    /// <summary>
    /// Applies the change sets of SEVERAL instances in one batch — the same as
    /// <see cref="ApplyAsync"/> for each, but each step (capture, deletion,
    /// <c>MERGE</c>, "touch") is one for the whole batch (P8, applying a workbook import).
    /// </summary>
    /// <returns>Instance → new versions of its rows (as in <see cref="ApplyAsync"/>).</returns>
    /// <remarks>
    /// ⚠ Instances in the batch are distinct (otherwise <see cref="ArgumentException"/>).
    ///
    /// ⚠ The transaction is as in <see cref="ApplyAsync"/>: opened by the caller —
    /// join it and do not commit (DAT-05 "all or nothing" is held by the caller); none —
    /// one short own transaction for the whole batch.
    ///
    /// ⛔ A version conflict is the same <c>ECR-CELL-0409</c> that a one-by-one
    /// call would give on the FIRST (in input order) set with stale rows:
    /// <see cref="CellChangeSet.StaleRowIdsDetail"/> — only its rows, and for
    /// a batch of several instances — also <c>tableInstanceId</c>.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>>> ApplyBatchAsync(
        IReadOnlyCollection<CellChangeSet> changes, CancellationToken ct);

    /// <summary>
    /// Limits lock waits in the open cell-write transaction — before the first statement
    /// that may run into someone else's lock (row ceiling, new rows).
    /// </summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Task.</returns>
    /// <remarks>
    /// ⛔ AN-106 (P1-01): without this, inserting new rows under an escalated version-transfer lock
    /// waited for the whole <c>CommandTimeout</c> and ended in a 500. An exhausted wait is <c>409
    /// ECR-DOC-4091</c> (<c>err.ECR-DOC-4091.lockTimeout</c>). Outside a transaction and in stores without SQL —
    /// nothing.
    /// </remarks>
    public Task LimitLockWaitAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Cell with an address and a value.</summary>
public sealed record CellRecord(CellAddress Address, int TableDefId, CellValueData Value);

/// <summary>
/// A set of cell changes in one transaction.
/// </summary>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="Upserts">Cells to write or update.</param>
/// <param name="Deletes">Cells to delete (<c>"value": null</c>, R-B4).</param>
/// <param name="TouchedRowIds">Rows whose <c>ModifiedAt</c> must be raised — otherwise
/// <c>RowVersion</c> will not change and optimistic locking silently does not work (B04 §2.4).</param>
/// <param name="ChangedByUserId">Author of the change (R-A2).</param>
/// <param name="IsLateEdit">Change in the <c>Grace</c> state or after <c>Reopen</c> (D-70).</param>
/// <param name="ExpectedRowVersions">
/// <c>TableRow.Id</c> → <c>RowVersion</c> in Base64, which the batch
/// author starts from. The implementation must check the version <b>in the same query</b>
/// that writes — see below. <c>null</c> or empty = nothing to check.
/// </param>
/// <remarks>
/// ⛔ <paramref name="ExpectedRowVersions"/> was introduced following a silently
/// lost update on the document grid. Before it, the <c>baseVersion</c> check
/// lived ONLY in C# memory (<c>PatchCellsHandler.EnsureNoVersionConflicts</c>)
/// and ran OUTSIDE the write transaction, and the write itself carried no predicate
/// on <c>RowVersion</c>. Between reading the version and writing there remained a window that
/// fit someone else's ENTIRE batch: both analysts got <c>200</c>, the second
/// silently overwrote the first, and the audit row claimed a transition of a value that
/// never existed. A check detached from the write is not a check.
///
/// ⚠ <c>null</c> is not "overwriting is allowed" but "the batch author did not
/// declare a version": this is how <c>RecalculationService</c> writes, whose source of truth is formulas,
/// not someone's open grid. Making the check mandatory would mean demanding a
/// version where there is nobody to name it.
/// </remarks>
public sealed record CellChangeSet(
    long TableInstanceId,
    IReadOnlyList<CellRecord> Upserts,
    IReadOnlyList<CellAddress> Deletes,
    IReadOnlyList<long> TouchedRowIds,
    int ChangedByUserId,
    bool IsLateEdit,
    IReadOnlyDictionary<long, string>? ExpectedRowVersions = null)
{
    /// <summary>
    /// Key in the conflict <c>Details</c>: the list of <c>TableRow.Id</c> whose version
    /// changed between the read and the write.
    /// </summary>
    /// <remarks>
    /// ⚠ The constant lives here, not in <c>Ecr.Infrastructure</c>: the store throws the conflict,
    /// and the application layer translates it to <c>RowKey</c>, and the dependency
    /// goes only inward. A string literal in two places would diverge at the
    /// first edit of one of them.
    /// </remarks>
    public const string StaleRowIdsDetail = "staleRowIds";
}
