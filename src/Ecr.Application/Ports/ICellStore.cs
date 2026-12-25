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
    /// Зріз таблиці за період. Порожні комірки <b>не повертаються</b> — клієнт
    /// бере <c>ColumnDef.DefaultValue</c> (ФВ-3.8).
    /// Бюджет: p95 &lt; 600 мс на 500×60 (tz/08 §8.2).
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
    /// ✎ perf-doc93: те саме, що <see cref="ReadSliceAsync(long, PeriodKey, CancellationToken)"/>, але лише комірки рядків
    /// <paramref name="rowIds"/> — перший екран великої таблиці (HSE401: 292 тис. комірок, ~1 с SQL на весь зріз).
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
    /// ⛔ Q-165 (аудит фази 2, продуктивність). <see cref="ReadSliceAsync(long, CancellationToken)"/> у
    /// циклі по таблицях документа — це похід у базу на кожну з ~90 таблиць;
    /// сам метод-виклювач (<c>ValidateDocumentHandler</c>) вже документує
    /// бюджет 3с p95 на документ, у який ~90 запитів не вкладаються.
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

    /// <summary>
    /// The cells of a few rows of several tables of one period: <see cref="ReadSliceOfRowsAsync"/> for many tables in one query.
    /// </summary>
    /// <param name="tableInstanceIds">Instances of the period.</param>
    /// <param name="periodKey">Their period.</param>
    /// <param name="rowIds">The rows, of all these tables together.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>The default implementation reads the whole slices and filters (test doubles); the DB store filters in SQL.</remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesOfRowsAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, IReadOnlySet<long> rowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowIds);
        var all = await ReadSlicesAsync(tableInstanceIds, periodKey, ct).ConfigureAwait(false);
        return all.ToDictionary(t => t.Key, t => (IReadOnlyList<CellRecord>)[.. t.Value.Where(c => rowIds.Contains(c.Address.TableRowId))]);
    }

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

    /// <summary>
    /// Names the rows of ALL cell writes of the open transaction, before the first of them; that one then holds them all in front of
    /// its first cell. Needed only when a transaction writes more than once: the rows of the second write would otherwise come
    /// after the cells of the first, against the order "rows, then cells" that keeps edits and calculations from a deadlock.
    /// </summary>
    /// <param name="rows">Period and <c>TableRow.Id</c>.</param>
    /// <param name="forEdit">The rows are updated (an edit); <c>false</c> - only cells are inserted into them (a calculation).</param>
    /// <remarks>No command. A repeated call replaces the list; outside a transaction and in stores without SQL - nothing.</remarks>
    public void PlanRows(IEnumerable<(int Period, long RowId)> rows, bool forEdit)
    {
    }
}

/// <summary>Cell with an address and a value.</summary>
public sealed record CellRecord(CellAddress Address, int TableDefId, CellValueData Value);

/// <summary>
/// A set of cell changes in one transaction.
/// </summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="Upserts">Комірки для запису або оновлення.</param>
/// <param name="Deletes">Комірки для видалення (<c>"value": null</c>, R-B4).</param>
/// <param name="TouchedRowIds">Рядки, яким треба підняти <c>ModifiedAt</c> — інакше
/// <c>RowVersion</c> не зміниться і оптимістичне блокування тихо не працює (B04 §2.4).</param>
/// <param name="ChangedByUserId">Автор зміни (R-A2).</param>
/// <param name="IsLateEdit">Зміна в стані <c>Grace</c> або після <c>Reopen</c> (D-70).</param>
/// <param name="ExpectedRowVersions">
/// <c>TableRow.Id</c> → <c>RowVersion</c> in Base64, which the batch
/// author starts from. The implementation must check the version <b>in the same query</b>
/// that writes — see below. <c>null</c> or empty = nothing to check.
/// </param>
/// <param name="PeriodKey">
/// Period of the instance, that is of every row in <paramref name="TouchedRowIds"/> and
/// <paramref name="ExpectedRowVersions"/>. Needed when the set has row versions but no cells (all edited cells belong to
/// other months): without it the row claim cannot name the partition. <c>null</c> - taken from the cells.
/// </param>
/// <param name="ExpectedCells">
/// Cells whose stored value must still be the given one (<c>null</c> - no value) once the row is locked: the rows of
/// another month, whose version nobody declared. Checked in the command that touches the rows, before any cell is written;
/// a cell computed by the system is not checked - no one's value is lost. <c>null</c> - nothing to check.
/// </param>
/// <param name="AlreadyHeld">
/// Filled by the store: cells of <paramref name="ExpectedCells"/> that somebody has changed meanwhile to the very value
/// being written. Not a conflict, and not a change either - the caller leaves them out of the journal.
/// </param>
/// <remarks>
/// ⛔ <paramref name="ExpectedRowVersions"/> заведено по сліду тихого
/// загубленого оновлення на сітці документа. До нього звірка <c>baseVersion</c>
/// жила ТІЛЬКИ в пам'яті C# (<c>PatchCellsHandler.EnsureNoVersionConflicts</c>)
/// і виконувалась ПОЗА транзакцією запису, а сам запис не ніс жодного предиката
/// на <c>RowVersion</c>. Між читанням версії й записом лишалося вікно, у яке
/// вміщався ВЕСЬ чужий батч: обидва аналітики діставали <c>200</c>, другий
/// мовчки затирав першого, і рядок аудиту стверджував перехід значення, якого
/// ніколи не було. Перевірка, відірвана від запису, не є перевіркою.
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
    IReadOnlyDictionary<long, string>? ExpectedRowVersions = null,
    PeriodKey? PeriodKey = null,
    IReadOnlyDictionary<CellAddress, CellValueData?>? ExpectedCells = null,
    ISet<CellAddress>? AlreadyHeld = null)
{
    /// <summary>
    /// The set changes calculated numbers without touching their rows (<see cref="TouchedRowIds"/> is empty on purpose: the person who
    /// edits the row must not get a conflict). The store then raises the version of the table INSTANCE in the same transaction, so
    /// that documents reading this one can tell that a number changed.
    /// </summary>
    public bool TouchesInstance { get; init; }

    /// <summary>
    /// For a set that does not touch its rows (<see cref="TouchesInstance"/>): the rows of the upserts that have no stored cell yet.
    /// An insert needs its row, so the store holds these rows before the first cell. <c>null</c> - not known: the
    /// rows of all upserts are held.
    /// </summary>
    public IReadOnlyCollection<long>? RowsOfNewCells { get; init; }

    /// <summary>Rows whose version is checked and raised: period and id.</summary>
    public IEnumerable<(int Period, long RowId)> ClaimedRows()
        => RowPeriod is { } period && ExpectedRowVersions is { } versions ? versions.Keys.Select(id => (period, id)) : [];

    /// <summary>Rows that are touched without a declared version: period and id.</summary>
    public IEnumerable<(int Period, long RowId)> TouchedRows()
        => RowPeriod is { } period
            ? TouchedRowIds.Distinct().Where(id => ExpectedRowVersions?.ContainsKey(id) != true).Select(id => (period, id))
            : [];

    /// <summary>Rows that an insert of a calculated cell will ask for: period and id.</summary>
    public IEnumerable<(int Period, long RowId)> RowsOfInsertedCells()
        => TouchesInstance && RowPeriod is { } period
            ? (RowsOfNewCells ?? Upserts.Select(u => u.Address.TableRowId)).Distinct().Select(id => (period, id))
            : [];

    private int? RowPeriod
        => Upserts.Count > 0 ? Upserts[0].Address.PeriodKey.Value : Deletes.Count > 0 ? Deletes[0].PeriodKey.Value : PeriodKey?.Value;

    /// <summary>
    /// Key in the conflict's <c>Details</c>: the cells that no longer hold the expected value, with the value they hold
    /// (<c>IReadOnlyDictionary&lt;CellAddress, CellValueData?&gt;</c>).
    /// </summary>
    public const string StaleCellsDetail = "staleCells";

    /// <summary>
    /// Ключ у <c>Details</c> конфлікту: перелік <c>TableRow.Id</c>, чия версія
    /// змінилася між читанням і записом.
    /// </summary>
    /// <remarks>
    /// ⚠ The constant lives here, not in <c>Ecr.Infrastructure</c>: the store throws the conflict,
    /// and the application layer translates it to <c>RowKey</c>, and the dependency
    /// goes only inward. A string literal in two places would diverge at the
    /// first edit of one of them.
    /// </remarks>
    public const string StaleRowIdsDetail = "staleRowIds";
}
