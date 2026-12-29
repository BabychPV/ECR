// src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Security;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Integration;

/// <summary>
/// Writing cells from the integration through the <b>shared</b> handler (<c>D-118</c>).
/// </summary>
/// <remarks>
/// ⛔ There is no SQL of its own here and there must not be. The directive forbids a second
/// path of writing to cells outright, and the reason is named: the second path is what produced
/// `A7-27` — the column map was built there differently than on the main one, and
/// addressing diverged. This implementation only **prepares the request** and hands it to
/// the same <see cref="PatchCellsHandler"/> that a human writes through.
///
/// ⚠ Cells with a human edit are filtered out BEFORE the call, not after: the handler
/// does not know the origin of the previous value, and asking it about that would mean
/// teaching the main path the integration's rules.
///
/// ⛔ An existing row is addressed by ITS current version, <c>null</c> — only a
/// row that does not exist yet (R-B2: <c>null</c> = "create"). Until then <c>null</c>
/// was always used here, and a write to an EXISTING row — fixed rows are created
/// when a period is opened, and any second run writes to the same ones — failed with
/// <c>ECR-ROW-0409</c> "rows with such keys already exist" for the whole run.
///
/// ⚠ The row was changed between reading the version and writing (<c>ECR-CELL-0409</c>) —
/// a bounded retry: re-read the state and try again, at most
/// <see cref="MaxAttempts"/> times. After that the cells are returned in
/// <see cref="IntegrationWriteResult.WriteConflicts"/> — and the job puts them into the
/// coverage log with the status <c>SkippedWriteConflict</c>, rather than failing the run
/// with an exception (<c>D-118</c>: "collected but not written" — not silently, but not
/// a crash either). ⛔ Not into <see cref="IntegrationWriteResult.KeptManual"/>: a human
/// did not edit the cell, and the log would state a falsehood "has a human edit".
///
/// ⚠ Unchanged values are filtered out here, before the handler (idempotence of
/// a repeated run). The handler itself does not produce an audit row for an unchanged
/// value (`U-22`), but still WRITES the cell: the row version, the document "touch"
/// and the recalculation job — on every run in which nothing
/// changed.
/// </remarks>
public sealed partial class IntegrationCellPatcher(
    EcrDbContext db,
    IRowStore rowStore,
    ICellStore cellStore,
    PatchCellsHandler patch,
    IAccessDecisionService access,
    ICurrentUser currentUser,

    // ⛔ PRMG: the target of a Lookup column can be a GROUP of permit types; comparing the target — only via `LookupTargetMatcher`.
    // `null` (a direct constructor in tests) — there are no groups.
    Application.Permits.Groups.ILookupTargetResolver? groups = null,

    // ⛔ D-462 (Q-17 together with collection): with <c>Collection:MonthColumnRouting</c> enabled, the values and the log of a column with a foreign
    // owner live in the OWNER instance. `null` (a direct constructor in tests) — no routing.
    IMonthColumnRouter? monthRouter = null,

    // ✎ recalc-window (decision 9-A, "project window" plan §6 item 8): the effective month state FOR THE DOCUMENT (template rule,
    // window, document exception) — the same one the write handler gates on. `null` (a direct constructor in tests) —
    // the saved project period state, as before.
    IPeriodStore? periods = null,

    // Values held back by an approved month. `null` (a direct constructor in tests) — nothing is recorded.
    Application.Documents.Waiting.WaitingValueRecorder? waiting = null,
    // The intent to recalculate the written documents, in the transaction of the write (RecalcIntentsAtCommit); `null` - a direct
    // constructor in tests.
    IRecalcOutbox? outbox = null,

    // The moves to months in columns, remembered between the loads. `null` (a direct constructor in tests) - each patcher reads them.
    Caching.MonthMoveMemory? moves = null,

    // How long a write has waited since its plan (OwnerCellsAtCommit); `null` - the time of the machine.
    TimeProvider? time = null) : ICellPatcher
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Intents of the writes whose recalculation the caller has not queued yet.</summary>
    private List<RecalcIntentTicket> _stored = [];

    /// <inheritdoc />
    public async Task RecalculationQueuedAsync(CancellationToken ct)
    {
        if (outbox is null || _stored.Count == 0)
        {
            return;
        }

        var queued = _stored;
        _stored = [];
        await outbox.DoneByCallerAsync(queued, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void LeaveRecalculationToDispatcher() => _stored = [];

    /// <summary>How many times to try a write if the row was changed between reading and writing.</summary>
    public const int MaxAttempts = 3;

    /// <inheritdoc />
    /// <remarks>
    /// ✎ D-118 / D-603 (owner decision 18.12): a one-at-a-time write is <see cref="ApplyIntegrationBatchAsync"/> with a single
    /// instance (with one — exactly the same one-at-a-time reads as before); a refusal, as before, is an exception.
    /// </remarks>
    public async Task<IntegrationWriteResult> ApplyIntegrationAsync(
        long documentId,
        long tableInstanceId,
        PeriodKey periodKey,
        IReadOnlyList<IntegrationCellValue> cells,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);

        if (cells.Count == 0)
        {
            return new IntegrationWriteResult(0, []);
        }

        var outcome = (await ApplyIntegrationBatchAsync(
                [new IntegrationInstanceWrite(documentId, tableInstanceId, periodKey, cells)], ct)
            .ConfigureAwait(false))[0];

        if (outcome.Refusal is { } refusal)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(refusal);
        }

        return outcome.Written!;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ The same plan (<see cref="PlanAsync"/>), the same filtering of human edits, the same handler
    /// (<see cref="PatchCellsHandler.HandleManyAsync"/> — the batch mode of the SINGLE write path) and the same bounded
    /// retry on a row race — only for many instances at once: plan reads are batched per call (rows, marks,
    /// effective values, access decisions), the write is one handler transaction per batch.
    /// </remarks>
    public async Task<IReadOnlyList<IntegrationBatchOutcome>> ApplyIntegrationBatchAsync(
        IReadOnlyList<IntegrationInstanceWrite> writes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writes);

        if (writes.Select(w => w.TableInstanceId).Distinct().Count() != writes.Count)
        {
            throw new ArgumentException("Integration write batch: instances must be distinct.", nameof(writes));
        }

        var targets = writes
            .Select(w => new Target(
                w.TableInstanceId,
                w.PeriodKey,
                [.. w.Cells.Select(c => new PlannedCell(c.RowKey, c.ColumnDefId, c.Value)
                {
                    Governed = c.Governed, JustBound = c.JustBound, Waiting = c.Waiting, Source = c.Source, OwnMonth = c.OwnMonth,
                    YearWindow = c.YearWindow,
                })],
                rowsOf: null))
            .ToList();

        foreach (var target in targets.Where(t => t.Cells.Count == 0))
        {
            target.Written = new IntegrationWriteResult(0, []);
        }

        await WriteAsync([.. targets.Where(t => t.Pending)], ct).ConfigureAwait(false);

        return [.. targets.Select(t => new IntegrationBatchOutcome(t.Written, t.Failure))];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ The same path as <see cref="ApplyIntegrationAsync"/> (HR-15): the
    /// same plan, the same filtering of human edits (<see cref="KeepManual"/>),
    /// the same handler and retry. There are two differences, and both stem from the fact that
    /// the batch here carries DIFFERENT events and the handler rejects a batch as a whole:
    /// <list type="bullet">
    /// <item>a value the column will not accept (kind, type, a record not from the column's
    /// registry) is filtered out BEFORE the handler into <see cref="IntegrationWriteResult.Rejected"/>
    /// (<see cref="RejectedValuesAsync"/>) — otherwise a single corrupted event
    /// would stop the write of all;</item>
    /// <item>a row created between the handler's read and the insert
    /// (<c>UQ_TableRow_Key</c> → <c>ECR-ROW-0409</c> <c>rowKeyExists</c>) is also
    /// a race, removed by re-reading (<see cref="IsCreatedMeanwhile"/>).</item>
    /// </list>
    /// </remarks>
    /// <exception cref="ArgumentException">The row key does not match <see cref="RowKey.Pattern"/>.</exception>
    public async Task<IntegrationWriteResult> ApplyIntegrationRowsAsync(
        long documentId,
        long tableInstanceId,
        PeriodKey periodKey,
        IReadOnlyList<IntegrationRowUpsert> rows,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);

        // ⚠ An invalid key is a caller error (`IntegrationRowUpsert.EventRowKey`
        // does not produce one), not data: the handler would fail on it only during
        // the insert, and with it the entire batch.
        var invalid = rows.Where(r => !RowKey.TryCreate(r.RowKey, out _)).Select(r => r.RowKey).ToList();
        if (invalid.Count > 0)
        {
            throw new ArgumentException($"Invalid row keys: {string.Join(", ", invalid)}.", nameof(rows));
        }

        var cells = rows
            .SelectMany(r => r.Cells.Select(c => new PlannedCell(r.RowKey, c.ColumnDefId, c.Value.Raw, c.Value.Kind) { Waiting = r.Waiting, Source = r.Source }))
            .ToList();

        if (cells.Count == 0)
        {
            return new IntegrationWriteResult(0, []);
        }

        var target = new Target(tableInstanceId, periodKey, cells, new RowsOf(documentId));
        await WriteAsync([target], ct).ConfigureAwait(false);

        if (target.Failure is { } refusal)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(refusal);
        }

        return target.Written!;
    }

    /// <summary>One value to write — the shared shape of both port methods.</summary>
    /// <param name="RowKey">Target row.</param>
    /// <param name="ColumnDefId">Target column.</param>
    /// <param name="Value">The value as <see cref="CellValueReader.Read"/> will accept it.</param>
    /// <param name="Kind">Value kind — only for rows (<see cref="ApplyIntegrationRowsAsync"/>).</param>
    private sealed record PlannedCell(string RowKey, int ColumnDefId, object? Value, IntegrationValueKind? Kind = null)
    {
        /// <summary>✎ D-603: "manual" is decided only by the override mark, not the log (<see cref="IntegrationCellValue.Governed"/>).</summary>
        public bool Governed { get; init; }

        /// <summary>Bound a moment ago (<see cref="IntegrationCellValue.JustBound"/>).</summary>
        public bool JustBound { get; init; }

        /// <summary>The journal of changes says whether a person holds the cell; for a cell bound a moment ago the mark says so too.</summary>
        public bool ByJournal => !Governed || JustBound;

        /// <summary>What brings the value (<see cref="IntegrationCellValue.Waiting"/>).</summary>
        public WaitingValueSource? Waiting { get; init; }

        /// <summary>Code of the source, for the journal of changes.</summary>
        public string? Source { get; init; }

        /// <summary>Belongs to the month it is written from (<see cref="IntegrationCellValue.OwnMonth"/>).</summary>
        public bool OwnMonth { get; init; }

        /// <summary>A number of the whole year (<see cref="IntegrationCellValue.YearWindow"/>).</summary>
        public (int BindingId, DateTime WindowStartUtc)? YearWindow { get; init; }
    }

    /// <summary>Codes of the sources by cell; <c>null</c> — the caller named none.</summary>
    private static Dictionary<(string, int), string>? SourcesOf(IReadOnlyList<PlannedCell> cells)
        => cells.Any(c => c.Source is not null)
            ? cells.Where(c => c.Source is not null).DistinctBy(c => (c.RowKey, c.ColumnDefId))
                .ToDictionary(c => (c.RowKey, c.ColumnDefId), c => c.Source!)
            : null;

    /// <summary>Writing document rows (<see cref="ApplyIntegrationRowsAsync"/>), not collection cells.</summary>
    /// <param name="DocumentId">Document — for the period bounds in the check of registry entry validity.</param>
    private sealed record RowsOf(long DocumentId);

    /// <summary>The instance the call writes to, and everything found out about it.</summary>
    private sealed class Target(long tableInstanceId, PeriodKey periodKey, IReadOnlyList<PlannedCell> cells, RowsOf? rowsOf)
    {
        public long TableInstanceId { get; } = tableInstanceId;

        public PeriodKey PeriodKey { get; } = periodKey;

        public IReadOnlyList<PlannedCell> Cells { get; } = cells;

        /// <summary>Document rows (<see cref="ApplyIntegrationRowsAsync"/>); <c>null</c> — collection cells.</summary>
        public RowsOf? RowsOf { get; } = rowsOf;

        public long DocumentId { get; set; }

        public int ProjectId { get; set; }

        public int TableDefId { get; set; }

        public Dictionary<int, ColumnDef> ColumnById { get; set; } = [];

        public Routing? Routing { get; set; }

        /// <summary>Whether this table of the document had waiting values when the instance was read.</summary>
        public bool HasWaiting { get; set; }

        /// <summary>Sheet of the table; <c>0</c> — not read: only values held back need it.</summary>
        public int SheetDefId { get; set; }

        /// <summary>Column → the instance and period that own its cells, where a table keeps a value of the year once.</summary>
        public Dictionary<int, (long InstanceId, int PeriodKey)> OwnerOf { get; } = [];

        /// <summary>What the owners of the cells hold, read for the whole batch; <c>null</c> — read for this target alone.</summary>
        public OwnerFacts? Owners { get; set; }

        /// <summary>Numbers of the whole year for which a later month has stored its number: <c>rowKey</c> and column.</summary>
        public HashSet<(string RowKey, int ColumnDefId)> Superseded { get; } = [];

        /// <summary>Column of a mapped cell → the month that keeps it, for the CURRENT attempt.</summary>
        public Dictionary<int, int> MonthOf { get; } = [];

        /// <summary>The newest entry of a person the plan has seen, by <c>rowKey:columnCode</c>.</summary>
        public Dictionary<string, long> LastHumanEntry { get; set; } = [];

        /// <summary>Rows a person has deleted: they are not made again.</summary>
        public HashSet<string> Deleted { get; } = new(StringComparer.Ordinal);

        /// <summary>Sheets and months that hold a cell back, by <c>rowKey:columnCode</c>, for the CURRENT attempt.</summary>
        public Dictionary<string, List<WaitingBlocker>> Blockers { get; } = new(StringComparer.Ordinal);

        /// <summary>Instance rows for the CURRENT attempt.</summary>
        public Dictionary<string, RowState> Existing { get; set; } = [];

        public WritePlan? Plan { get; set; }

        public IntegrationWriteResult? Written { get; set; }

        public Exception? Failure { get; set; }

        /// <summary>A month that held its cells back was returned meanwhile: the next attempt plans the write from the present states.</summary>
        public bool PlanAgain { get; set; }

        /// <summary>The same at the LAST attempt: these cells are neither written nor waiting, so they are told as a conflict.</summary>
        public HashSet<string> Unsettled { get; } = new(StringComparer.Ordinal);

        public bool Pending => Written is null && Failure is null;
    }

    /// <summary>
    /// The shared write core: a plan from the current state, the handler, a bounded retry — for one instance or a batch.
    /// </summary>
    /// <param name="targets">Instances with non-empty values.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task WriteAsync(List<Target> targets, CancellationToken ct)
    {
        if (targets.Count == 0)
        {
            return;
        }

        await ResolveTargetsAsync(targets, ct).ConfigureAwait(false);

        var pending = targets.Where(t => t.Pending).ToList();
        for (var attempt = 1; pending.Count > 0; attempt++)
        {
            var writing = new List<Target>();
            Dictionary<Target, PatchCellsOutcome> outcomes;
            HashSet<Target> taken = [];
            var planned = _time.GetTimestamp();

            // ✎ D-603/D-118: slice access conditions are one per attempt: the "confirmation required" filtering in the plan and the handler's decisions
            // ask about the same instances (both outside the write transaction; under the lock the handler reads
            // its own anew). A new attempt (a row race) — new conditions.
            // Direct construction in old tests passes access = null — then conditions are not reused.
            using (access?.ReuseSliceContexts())
            {
                await PlanAsync(pending, ct).ConfigureAwait(false);
                await HoldAsync(pending, attempt, ct).ConfigureAwait(false);

                foreach (var target in pending.Where(t => t.Pending))
                {
                    var plan = target.Plan!;
                    if (target.PlanAgain)
                    {
                        continue;
                    }

                    if (plan.Rows.Count == 0)
                    {
                        target.Written = new IntegrationWriteResult(
                            0, plan.Kept, plan.AwaitingConfirmation, Rejected: RejectedOf(plan), SkippedClosedPeriod: ClosedOf(plan),
                            SkippedApprovedMonth: ApprovedOf(plan));
                        continue;
                    }

                    writing.Add(target);
                }

                if (writing.Count == 0)
                {
                    // Still not the end: a month returned meanwhile is planned again, and the values that do not wait any more are released.
                    outcomes = [];
                }
                else
                {
                    (outcomes, taken) = await HandAsync(writing, () => _time.GetElapsedTime(planned), ct).ConfigureAwait(false);
                }
            }

            var raced = pending.Where(t => t.PlanAgain).ToList();
            var anyRace = false;
            foreach (var target in writing)
            {
                var plan = target.Plan!;
                var refusal = outcomes.GetValueOrDefault(target)?.Refusal;

                if (refusal is null && !taken.Contains(target))
                {
                    target.Written = new IntegrationWriteResult(
                        plan.Applied, plan.Kept, plan.AwaitingConfirmation, Rejected: RejectedOf(plan), SkippedClosedPeriod: ClosedOf(plan),
                            SkippedApprovedMonth: ApprovedOf(plan));
                    continue;
                }

                if (taken.Contains(target)
                    || (refusal is EcrException ex
                        && (IsRowRace(ex) || IsCreatedMeanwhile(ex) || await OwnMonthReturnedAsync(target, ex, ct).ConfigureAwait(false))))
                {
                    anyRace = true;
                    if (attempt >= MaxAttempts)
                    {
                        target.Written = new IntegrationWriteResult(
                            0,
                            plan.Kept,
                            plan.AwaitingConfirmation,
                            [.. plan.Rows.SelectMany(r => r.Cells.Select(c => $"{r.RowKey}:{c.ColumnCode}"))],
                            RejectedOf(plan),
                            ClosedOf(plan),
                            ApprovedOf(plan));
                        continue;
                    }

                    raced.Add(target);
                    continue;
                }

                target.Failure = refusal;
            }

            if (anyRace)
            {
                // ⚠ A rejected batch may have left changes in the context tracker that
                // are no longer in the database (the write transaction was rolled back) — the next
                // attempt must not write them again.
                db.ChangeTracker.Clear();
            }

            pending = raced;
        }

        await ReleaseAsync(targets, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// F109b: rows of the plan that the table has not and that a person has deleted. They stay deleted: a new row would meet the key of the old
    /// one. In a year table a new row goes into every month, so a row deleted in any of them counts. One command for the whole batch, and none
    /// when no row is missing.
    /// </summary>
    private async Task FindDeletedAsync(IEnumerable<Target> targets, CancellationToken ct)
    {
        const int monthsOfYear = 12;
        var asked = targets
            .Where(t => t.RowsOf is null)
            .Select(t => (Target: t, Keys: t.Cells.Select(c => c.RowKey).Where(k => !t.Existing.ContainsKey(k)).ToHashSet(StringComparer.Ordinal)))
            .Where(a => a.Keys.Count > 0)
            .ToList();
        if (asked.Count == 0)
        {
            return;
        }

        var months = asked
            .SelectMany(a => a.Target.Routing is null
                ? [a.Target.PeriodKey.Value]
                : Enumerable.Range(1, monthsOfYear).Select(m => (a.Target.PeriodKey.Year * 100) + m))
            .Distinct()
            .ToList();
        var documents = asked.Select(a => a.Target.DocumentId).Distinct().ToList();
        var tables = asked.Select(a => a.Target.TableDefId).Distinct().ToList();
        var keys = asked.SelectMany(a => a.Keys).Distinct(StringComparer.Ordinal).ToList();
        var deleted = (await db.TableInstances
                .AsNoTracking()
                .Where(i => months.Contains(i.PeriodKeyValue) && documents.Contains(i.DocumentId) && tables.Contains(i.TableDefId)
                            && i.SheetCopyId == null)
                .Join(
                    db.TableRows.Where(r => months.Contains(r.PeriodKeyValue) && r.IsDeleted && keys.Contains(r.RowKeyValue)),
                    i => new { i.PeriodKeyValue, i.Id },
                    r => new { r.PeriodKeyValue, Id = r.TableInstanceId },
                    (i, r) => new { i.DocumentId, i.TableDefId, i.PeriodKeyValue, r.RowKeyValue })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(r => (r.DocumentId, r.TableDefId));

        foreach (var (target, missing) in asked)
        {
            target.Deleted.UnionWith(deleted[(target.DocumentId, target.TableDefId)]
                .Where(r => (target.Routing is not null || r.PeriodKeyValue == target.PeriodKey.Value) && missing.Contains(r.RowKeyValue))
                .Select(r => r.RowKeyValue));
        }
    }

    /// <summary>
    /// Hands the plans to the write path. Tables whose cells were taken in the month that keeps them are left out together, and the rest is
    /// written at once: one transaction more, whatever the number of these tables.
    /// </summary>
    /// <param name="writing">Instances with a plan.</param>
    /// <param name="sincePlan">The time since the plans began to be made.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The outcomes, and the instances left out: they are planned anew.</returns>
    private async Task<(Dictionary<Target, PatchCellsOutcome> Outcomes, HashSet<Target> Taken)> HandAsync(
        List<Target> writing, Func<TimeSpan> sincePlan, CancellationToken ct)
    {
        var taken = new HashSet<Target>();
        while (writing.Count > 0)
        {
            using var intents = RecalcIntentsAtCommit.Begin(
                db, outbox, writing.Select(t => (t.ProjectId, new CalculationTarget(t.DocumentId, t.PeriodKey))), _stored);
            using var owners = OwnerCellsAtCommit.Begin(db, writing.SelectMany(CellsOfOwners), sincePlan);
            try
            {
                var outcomes = await patch
                    .HandleManyAsync(
                        [.. writing.Select(t => new PatchCellsRequest(
                            t.TableInstanceId, t.PeriodKey.Value, Ecr.Application.Documents.CellChangeOrigins.Integration, t.Plan!.Rows)
                        {
                            Sources = SourcesOf(t.Cells),
                        })],
                        ct)
                    .ConfigureAwait(false);
                return (writing.Zip(outcomes).ToDictionary(o => o.First, o => o.Second), taken);
            }
            catch (OwnerCellsAtCommit.TakenException ex)
            {
                foreach (var (cell, typed) in ex.Cells)
                {
                    var target = writing.Find(t => t.TableInstanceId == cell.WrittenFrom)!;
                    taken.Add(target);
                    if (!typed)
                    {
                        target.Superseded.Add((cell.RowKey, cell.ColumnDefId));
                    }
                }

                // Nothing of the transaction is in the database; the next one must not write what it left in the context.
                db.ChangeTracker.Clear();
                writing = [.. writing.Where(t => !taken.Contains(t))];
            }
        }

        return ([], taken);
    }

    /// <summary>
    /// The cells of the plan that somebody may change without touching the row the write is checked by: those kept in another month, and the
    /// numbers of the whole year, which the jobs of all months write. A bound cell is judged by its mark, a mapped one by the journal.
    /// </summary>
    private static IEnumerable<OwnerCellsAtCommit.Cell> CellsOfOwners(Target target)
    {
        var written = target.Plan!.Rows.SelectMany(r => r.Cells.Select(c => (r.RowKey, c.ColumnCode))).ToHashSet();
        foreach (var cell in target.Cells)
        {
            // Written from the month that keeps it: no other owner was looked up (KeepsOwnMonthAsync), and a later month may still have answered.
            var month = target.PeriodKey.Value;
            if ((cell.Governed ? target.Owners?.Months : target.MonthOf) is { } months && !months.TryGetValue(cell.ColumnDefId, out month))
            {
                continue;
            }

            if ((month != target.PeriodKey.Value || cell.YearWindow is not null)
                && target.ColumnById[cell.ColumnDefId].Code is var code
                && written.Contains((cell.RowKey, code)))
            {
                yield return new OwnerCellsAtCommit.Cell(
                    target.TableInstanceId, target.DocumentId, target.TableDefId, month, cell.RowKey, cell.ColumnDefId,
                    cell.YearWindow?.BindingId, cell.YearWindow?.WindowStartUtc,
                    cell.ByJournal ? target.LastHumanEntry.GetValueOrDefault($"{cell.RowKey}:{code}") : null, cell.Governed);
            }
        }
    }

    private static List<string>? RejectedOf(WritePlan plan) => plan.Rejected.Count == 0 ? null : plan.Rejected;

    private static List<ApprovedMonthSkip>? ApprovedOf(WritePlan plan) => plan.SkippedApproved.Count == 0 ? null : plan.SkippedApproved;

    private static List<string>? ClosedOf(WritePlan plan) => plan.SkippedClosed.Count == 0 ? null : plan.SkippedClosed;

    /// <summary>
    /// The instance, its live columns and Q-17 routing. One instance — the same two queries as before; a batch —
    /// one per batch.
    /// </summary>
    /// <remarks>
    /// ⚠ Column codes are taken from the table description, not from the mapping: the mapping
    /// stores `ColumnDefId`, while the write path addresses by CODE. We do the translation
    /// here and within THIS table — narrowing to the table was exactly
    /// the fix of `A7-27`.
    /// </remarks>
    private async Task ResolveTargetsAsync(List<Target> targets, CancellationToken ct)
    {
        // Asked in the query that runs anyway: with nothing waiting there is not one command more.
        var asksWaiting = waiting is not null && targets.Any(t => t.Cells.Any(c => c.Waiting is not null));
        Dictionary<long, (int TableDefId, long DocumentId, long? SheetCopyId, int PeriodKey, int ProjectId, bool HasWaiting)> found;
        if (targets.Count == 1)
        {
            var only = targets[0];
            var one = await db.TableInstances
                .AsNoTracking()
                .Where(t => t.Id == only.TableInstanceId && t.PeriodKeyValue == only.PeriodKey.Value)
                .Join(db.Documents, t => t.DocumentId, d => d.Id, (t, d) => new
                {
                    t.Id,
                    t.TableDefId,
                    t.DocumentId,
                    t.SheetCopyId,
                    t.PeriodKeyValue,
                    d.ProjectId,
                    HasWaiting = asksWaiting && db.WaitingCellValues.Any(w => w.DocumentId == t.DocumentId && w.TableDefId == t.TableDefId),
                })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            found = one is null ? [] : new() { [one.Id] = (one.TableDefId, one.DocumentId, one.SheetCopyId, one.PeriodKeyValue, one.ProjectId, one.HasWaiting) };
        }
        else
        {
            var ids = targets.Select(t => t.TableInstanceId).ToList();
            var periods = targets.Select(t => t.PeriodKey.Value).Distinct().ToList();
            found = await db.TableInstances
                .AsNoTracking()
                .Where(t => periods.Contains(t.PeriodKeyValue) && ids.Contains(t.Id))
                .Join(db.Documents, t => t.DocumentId, d => d.Id, (t, d) => new
                {
                    t.Id,
                    t.TableDefId,
                    t.DocumentId,
                    t.SheetCopyId,
                    t.PeriodKeyValue,
                    d.ProjectId,
                    HasWaiting = asksWaiting && db.WaitingCellValues.Any(w => w.DocumentId == t.DocumentId && w.TableDefId == t.TableDefId),
                })
                .ToDictionaryAsync(t => t.Id, t => (t.TableDefId, t.DocumentId, t.SheetCopyId, t.PeriodKeyValue, t.ProjectId, t.HasWaiting), ct)
                .ConfigureAwait(false);
        }

        foreach (var target in targets)
        {
            if (!found.TryGetValue(target.TableInstanceId, out var instance) || instance.PeriodKey != target.PeriodKey.Value)
            {
                target.Failure = new InvalidOperationException(
                    $"Table instance {target.TableInstanceId} for period {target.PeriodKey.Value} does not exist.");
                continue;
            }

            // ⛔ RS (Q5): the integration writes only to the sheet original. The targets (MaterializationTargets, SourceEventSyncJob)
            // do not contain copies; a copy instance here is a caller error, and silently writing to a copy is not allowed.
            if (instance.SheetCopyId is not null)
            {
                target.Failure = new InvalidOperationException(
                    $"Table instance {target.TableInstanceId} belongs to sheet copy {instance.SheetCopyId}: integration writes only to the original.");
                continue;
            }

            target.TableDefId = instance.TableDefId;
            target.DocumentId = instance.DocumentId;
            target.HasWaiting = instance.HasWaiting;
            target.ProjectId = instance.ProjectId;
        }

        var live = targets.Where(t => t.Pending).ToList();
        var tableIds = live.Select(t => t.TableDefId).Distinct().ToList();
        if (tableIds.Count == 0)
        {
            return;
        }

        var columns = tableIds.Count == 1
            ? await db.ColumnDefs
                .AsNoTracking()
                .Where(c => c.TableDefId == tableIds[0] && !c.IsDeleted)
                .ToListAsync(ct)
                .ConfigureAwait(false)
            : await db.ColumnDefs
                .AsNoTracking()
                .Where(c => tableIds.Contains(c.TableDefId) && !c.IsDeleted)
                .ToListAsync(ct)
                .ConfigureAwait(false);

        var byTable = columns.GroupBy(c => c.TableDefId).ToDictionary(g => g.Key, g => g.ToDictionary(c => c.Id));
        foreach (var target in live)
        {
            target.ColumnById = byTable.GetValueOrDefault(target.TableDefId) ?? [];
        }

        await ResolveRoutingAsync(live, tableIds, ct).ConfigureAwait(false);
    }

    /// <summary>What the months that keep the cells of a target hold, by the addresses of the month it is written from.</summary>
    /// <param name="Marks">Cells a person holds: <c>rowKey:columnCode</c>.</param>
    /// <param name="Values">Present values.</param>
    /// <param name="Closed">Those of the months that are closed for the document; <c>null</c> — not read.</param>
    /// <param name="Months">Column → the month that keeps its cells.</param>
    private sealed record OwnerFacts(
        HashSet<string> Marks, Dictionary<CellAddress, CellValueData> Values, HashSet<int>? Closed, Dictionary<int, int> Months)
    {
        /// <summary>Cells with a value whose row is missing in the month it is written from: <c>rowKey:columnCode</c>.</summary>
        public HashSet<string> ValuesWithoutRow { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// pi-binding-year: bound cells that a year table keeps in another month than the one they are written from: a row with a month, or a
    /// number of the year while its first month is closed.
    /// </summary>
    /// <remarks>
    /// Whatever the number of documents: one command for the rows, one for the values, and per owner month (the first of the year) one for
    /// the marks and one for its state. The logical slice (<see cref="LogicalValuesAsync"/>) would read the whole table once a document.
    /// </remarks>
    private async Task ReadOwnersAsync(List<Target> targets, CancellationToken ct)
    {
        if (targets.Count == 0)
        {
            return;
        }

        var ownerOf = new Dictionary<(Target Target, int ColumnDefId), PeriodKey>();
        foreach (var target in targets)
        {
            foreach (var id in target.Cells.Select(c => c.ColumnDefId).Distinct().Where(target.ColumnById.ContainsKey))
            {
                ownerOf[(target, id)] = await monthRouter!
                    .OwnerPeriodAsync(target.Routing!.Document, target.Routing.Table, target.ColumnById[id], target.PeriodKey, ct)
                    .ConfigureAwait(false);
            }
        }

        var documents = targets.Select(t => t.DocumentId).Distinct().ToList();
        var tables = targets.Select(t => t.TableDefId).Distinct().ToList();
        var months = ownerOf.Values.Select(p => p.Value).Distinct().ToList();
        var keys = targets.SelectMany(t => t.Cells.Select(c => c.RowKey)).Distinct(StringComparer.Ordinal).ToList();
        var rows = (await db.TableInstances
                .AsNoTracking()
                .Where(i => months.Contains(i.PeriodKeyValue) && tables.Contains(i.TableDefId) && documents.Contains(i.DocumentId)
                            && i.SheetCopyId == null)
                .Join(
                    db.TableRows.Where(r => months.Contains(r.PeriodKeyValue) && keys.Contains(r.RowKeyValue) && !r.IsDeleted),
                    i => new { i.PeriodKeyValue, i.Id },
                    r => new { r.PeriodKeyValue, Id = r.TableInstanceId },
                    (i, r) => new { i.DocumentId, i.TableDefId, i.PeriodKeyValue, r.RowKeyValue, r.Id })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(r => (r.DocumentId, r.TableDefId, r.PeriodKeyValue, r.RowKeyValue), r => r.Id);

        var kept = new List<(Target Target, PlannedCell Cell, CellAddress Address)>();
        foreach (var target in targets)
        {
            foreach (var cell in target.Cells)
            {
                if (ownerOf.TryGetValue((target, cell.ColumnDefId), out var month)
                    && rows.TryGetValue((target.DocumentId, target.TableDefId, month.Value, cell.RowKey), out var rowId))
                {
                    kept.Add((target, cell, new CellAddress(month, rowId, cell.ColumnDefId)));
                }
            }
        }

        var marked = new HashSet<CellAddress>();
        foreach (var month in kept.GroupBy(k => k.Address.PeriodKey))
        {
            var (period, ids) = (month.Key.Value, month.Select(k => k.Address.TableRowId).Distinct().ToList());
            marked.UnionWith((await db.CellFormulaOverrides
                    .AsNoTracking()
                    .Where(o => o.PeriodKeyValue == period && ids.Contains(o.TableRowId))
                    .Select(o => new { o.TableRowId, o.ColumnDefId })
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .Select(o => new CellAddress(month.Key, o.TableRowId, o.ColumnDefId)));
        }

        var values = kept.Count == 0
            ? new Dictionary<CellAddress, CellValueData>()
            : await cellStore.ReadCellsAsync([.. kept.Select(k => k.Address).Distinct()], ct).ConfigureAwait(false);

        var closed = await ClosedOwnersAsync(targets, ownerOf, ct).ConfigureAwait(false);
        var cellsOf = kept.ToLookup(k => k.Target);
        foreach (var target in targets)
        {
            var facts = new OwnerFacts(
                new HashSet<string>(StringComparer.Ordinal), [], closed?[target],
                target.Cells.Select(c => c.ColumnDefId).Distinct().Where(target.ColumnById.ContainsKey)
                    .ToDictionary(id => id, id => ownerOf[(target, id)].Value));
            foreach (var (_, cell, address) in cellsOf[target])
            {
                var column = target.ColumnById[cell.ColumnDefId];
                if (marked.Contains(address))
                {
                    facts.Marks.Add($"{cell.RowKey}:{column.Code}");
                }

                if (!values.TryGetValue(address, out var value))
                {
                    continue;
                }

                if (target.Existing.TryGetValue(cell.RowKey, out var row))
                {
                    facts.Values[new CellAddress(target.PeriodKey, row.Id, cell.ColumnDefId)] = value;
                }
                else if (!value.IsEmpty)
                {
                    facts.ValuesWithoutRow.Add($"{cell.RowKey}:{column.Code}");
                }
            }

            target.Owners = facts;
        }
    }

    /// <summary>The closed ones among the other months that keep the cells; <c>null</c> — a direct constructor without the store of periods.</summary>
    private async Task<Dictionary<Target, HashSet<int>>?> ClosedOwnersAsync(
        List<Target> targets, Dictionary<(Target Target, int ColumnDefId), PeriodKey> ownerOf, CancellationToken ct)
    {
        if (periods is null)
        {
            return null;
        }

        var closed = targets.ToDictionary(t => t, _ => new HashSet<int>());
        var asked = targets
            .SelectMany(t => t.Cells
                .Where(c => !c.OwnMonth && ownerOf.TryGetValue((t, c.ColumnDefId), out var month) && month != t.PeriodKey)
                .Select(c => (Target: t, Month: ownerOf[(t, c.ColumnDefId)].Value)))
            .Distinct()
            .GroupBy(a => a.Month, a => a.Target);
        foreach (var month in asked)
        {
            var states = await periods
                .FindPeriodStatesOfDocumentsAsync([.. month.Select(t => t.DocumentId).Distinct()], month.Key, ct)
                .ConfigureAwait(false);
            foreach (var target in month.Where(t => states.GetValueOrDefault(t.DocumentId) == PeriodState.Closed))
            {
                closed[target].Add(month.Key);
            }
        }

        return closed;
    }

    private static List<ApprovedMonthSkip> SkipsOf(
        List<(PlannedCell Cell, ColumnDef Column)> cells, Dictionary<string, string> monthsOf)
        => [.. cells
            .Select(c => (Key: $"{c.Cell.RowKey}:{c.Column.Code}", c.Cell.Value))
            .Where(c => monthsOf.ContainsKey(c.Key))
            .Select(c => new ApprovedMonthSkip(c.Key, c.Value, monthsOf[c.Key]))];

    /// <summary>The approved months a refusal names: a sheet that only reads the value is named, the month is returned there.</summary>
    private static string MonthsOf(EditDecision decision, Target target)
        => decision.BlockingSheets is { Count: > 0 } sheets
            ? string.Join("; ", sheets.Select(s => $"{s.SheetCode} {string.Join(", ", s.Months)}".Trim()))
            : string.Join(", ", decision.BlockingMonths ?? [target.PeriodKey.Value]);

    /// <summary>What goes into the handler for one attempt, and what is left out.</summary>
    private sealed record WritePlan(
        List<PatchRow> Rows,
        List<string> Kept,
        int Applied,
        List<string> AwaitingConfirmation,
        List<string> Rejected,
        List<string> SkippedClosed,
        List<ApprovedMonthSkip> SkippedApproved);

    /// <summary>Q-17 routing of the table: the table description and the monthly project document.</summary>
    private sealed record Routing(TableDef Table, MonthRoutingDocument Document);

    /// <summary>
    /// A row that did not exist was created between the handler's read and the insert:
    /// <c>UQ_TableRow_Key</c> does not allow a duplicate, and <c>RowStore</c> yields
    /// <c>ECR-ROW-0409</c> <c>rowKeyExists</c> (singular — one new row in the batch).
    /// </summary>
    /// <remarks>
    /// ⛔ RC15: for collection cells too. Previously the retry here was only for event rows; two materialization jobs
    /// that simultaneously create the same dynamic row (`SRC_GEN1`) — the loser failed with an exception without writing.
    /// The retry is safe: <c>PlanAsync</c> re-reads rows and writes to the EXISTING one (version) rather than creating.
    /// </remarks>
    private static bool IsCreatedMeanwhile(EcrException ex)
        => string.Equals(ex.ErrorCode, ErrorCodes.RowDuplicate, StringComparison.Ordinal)
           && ex.Details?.GetValueOrDefault("messageKey") is "err.ECR-ROW-0409.rowKeyExists";

    /// <summary>
    /// Whether this is a row race removed by re-reading: the version was changed
    /// (<c>ECR-CELL-0409</c>) or a row that did not exist was just created
    /// (<c>ECR-ROW-0409</c> "keys already exist").
    /// </summary>
    private static bool IsRowRace(EcrException ex)
        => string.Equals(ex.ErrorCode, ErrorCodes.CellConflict, StringComparison.Ordinal)
           || (string.Equals(ex.ErrorCode, ErrorCodes.RowDuplicate, StringComparison.Ordinal)
               && ex.Details?.GetValueOrDefault("messageKey") is "err.ECR-ROW-0409.rowKeysExist");

    /// <summary>Builds the batch of each instance from the CURRENT table state.</summary>
    /// <remarks>
    /// ⛔ The order of reads is part of the <c>D-118</c> rule, not style. First
    /// row VERSIONS, then human edits, then values. A human who got in
    /// before the version read is visible in the log; a human who got in after changed the
    /// row version, and the handler will reject the batch (<c>ECR-CELL-0409</c>) — and the
    /// retry will already see their edit. The reverse (log, then versions) would leave
    /// a window in which the integration silently overwrites a human edit.
    /// <para>
    /// ✎ D-603 (batch): the same order for the whole batch — each read (rows, marks, values, access decisions)
    /// is one per batch; a plan refusal for one instance is its own consequence, not the batch's.
    /// </para>
    /// </remarks>
    private async Task PlanAsync(List<Target> targets, CancellationToken ct)
    {
        foreach (var target in targets)
        {
            target.Blockers.Clear();
            target.MonthOf.Clear();
            target.PlanAgain = false;
        }

        // 1. Row versions.
        if (targets.Count == 1)
        {
            var only = targets[0];
            only.Existing = (await rowStore.GetRowsAsync(only.TableInstanceId, only.PeriodKey, ct).ConfigureAwait(false))
                .ToDictionary(r => r.RowKey, StringComparer.Ordinal);
        }
        else
        {
            foreach (var byPeriod in targets.GroupBy(t => t.PeriodKey))
            {
                var rows = await rowStore
                    .GetRowsBatchAsync([.. byPeriod.Select(t => t.TableInstanceId)], byPeriod.Key, ct)
                    .ConfigureAwait(false);
                foreach (var target in byPeriod)
                {
                    target.Existing = rows.GetValueOrDefault(target.TableInstanceId, Array.Empty<RowState>())
                        .ToDictionary(r => r.RowKey, StringComparer.Ordinal);
                }
            }
        }

        await FindDeletedAsync(targets.Where(t => t.Pending), ct).ConfigureAwait(false);

        // 2. Human edits (log) — only for instances that have cells not under a PI binding.
        // ✎ D-603: a batch of only PI-bound cells does not read the edit log at all — it is not their judge.
        // The project may have moved since the last write of this load (F187).
        _entries.ReadMovesAgain();
        var manual = new Dictionary<Target, HumanEntries>();
        foreach (var target in targets)
        {
            await PlanStepAsync(target, async () =>
                manual[target] = !target.Cells.Any(c => c.ByJournal)
                    ? HumanEntries.None()
                    : target.Routing is not null
                        ? await UnderCodesOfTodayAsync(
                                target, targets, renamed => ManualCellsRoutedAsync(target.DocumentId, target.Routing.Table.Id, target.PeriodKey, renamed, ct), ct)
                            .ConfigureAwait(false)
                        : await UnderCodesOfTodayAsync(
                                target, targets, renamed => ManualCellsAsync(target.DocumentId, target.TableInstanceId, target.PeriodKey, renamed, ct), ct)
                            .ConfigureAwait(false))
                .ConfigureAwait(false);
        }

        // 3. Manual value marks (D-603) — one query per batch period. Where the year table keeps bound cells in another month, the marks and
        // the values are there; also when mapped cells come in the same write.
        await ReadOwnersAsync([.. targets.Where(t => t.Pending && t.Routing is not null && t.Cells.Any(c => c.Governed))], ct).ConfigureAwait(false);
        var overridden = await OverriddenCellsAsync([.. targets.Where(t => t.Pending && t.Owners is null)], ct).ConfigureAwait(false);

        var candidates = new Dictionary<Target, List<(PlannedCell Cell, ColumnDef Column)>>();
        var kept = new Dictionary<Target, List<string>>();
        foreach (var target in targets.Where(t => t.Pending))
        {
            var keptOfTarget = new List<string>();
            candidates[target] = KeepManual(
                target.Cells, target.ColumnById, manual[target].Held, keptOfTarget,
                target.Owners?.Marks ?? overridden.GetValueOrDefault(target) ?? []);
            kept[target] = keptOfTarget;
        }

        // 4. Effective values: without routing — one read per batch; with it — the instance's logical slice.
        var current = await CurrentValuesAsync([.. targets.Where(t => t.Pending && t.Routing is null)], candidates, ct)
            .ConfigureAwait(false);

        var changedOf = new Dictionary<Target, List<(PlannedCell Cell, ColumnDef Column)>>();
        var closedOf = new Dictionary<Target, List<string>>();
        var ownerApprovedOf = new Dictionary<Target, List<ApprovedMonthSkip>>();
        var rejectedOf = new Dictionary<Target, HashSet<string>>();
        foreach (var target in targets.Where(t => t.Pending))
        {
            await PlanStepAsync(target, async () =>
            {
                var values = target.Routing is null
                    ? current
                    : target.Owners?.Values ?? await LogicalValuesAsync(target.TableInstanceId, target.PeriodKey, ct).ConfigureAwait(false);

                // ⚠ D-462: clearing (Value = null) a row that does not exist yet is not a write: a row must not be created for the sake of
                // emptiness. A year table may hold the number in another month all the same: then it is cleared there.
                var changed = candidates[target]
                    .Where(c => !target.Superseded.Contains((c.Cell.RowKey, c.Cell.ColumnDefId))
                        && !target.Deleted.Contains(c.Cell.RowKey)
                        && (target.Existing.TryGetValue(c.Cell.RowKey, out var row)
                            ? !Unchanged(c.Cell, c.Column, row.Id, target.PeriodKey, values)
                            : c.Cell.Value is not null
                              || target.Owners?.ValuesWithoutRow.Contains($"{c.Cell.RowKey}:{c.Column.Code}") == true))
                    .ToList();

                var (skippedClosed, skippedApproved) = target.Routing is null
                    ? ([], [])
                    : await LockedOwnersAsync(
                            target.Routing, target.PeriodKey, [.. changed.Where(c => !c.Cell.OwnMonth)], target.Owners?.Closed, ct).ConfigureAwait(false);

                if (skippedClosed.Count > 0)
                {
                    var skipped = skippedClosed.Select(c => c[..c.LastIndexOf('@')]).ToHashSet(StringComparer.Ordinal);
                    changed = [.. changed.Where(c => !skipped.Contains($"{c.Cell.RowKey}:{c.Column.Code}"))];
                }

                if (skippedApproved.Count > 0)
                {
                    ownerApprovedOf[target] = SkipsOf(changed, skippedApproved);
                    foreach (var (cell, month) in skippedApproved)
                    {
                        target.Blockers[cell] = [OwnMonth(int.Parse(month, System.Globalization.CultureInfo.InvariantCulture))];
                    }

                    changed = [.. changed.Where(c => !skippedApproved.ContainsKey($"{c.Cell.RowKey}:{c.Column.Code}"))];
                }

                var rejected = target.RowsOf is null
                    ? new HashSet<string>(StringComparer.Ordinal)
                    : await RejectedValuesAsync(target.RowsOf.DocumentId, target.PeriodKey, changed, ct).ConfigureAwait(false);

                if (rejected.Count > 0)
                {
                    changed = [.. changed.Where(c => !rejected.Contains($"{c.Cell.RowKey}:{c.Column.Code}"))];
                }

                if (target.Routing is { } routing)
                {
                    target.LastHumanEntry = manual[target].Last;
                    foreach (var column in changed.Where(c => !c.Cell.Governed).Select(c => c.Column).DistinctBy(c => c.Id))
                    {
                        target.MonthOf[column.Id] = (await monthRouter!
                            .OwnerPeriodAsync(routing.Document, routing.Table, column, target.PeriodKey, ct)
                            .ConfigureAwait(false)).Value;
                    }
                }

                changedOf[target] = changed;
                closedOf[target] = skippedClosed;
                rejectedOf[target] = rejected;
            }).ConfigureAwait(false);
        }

        // 5. Human confirmation (FR-2.16) and shared values of a year with an approved month — two batch decisions of the
        // access service.
        var (awaitingOf, approvedOf) = await WithheldAsync([.. targets.Where(t => t.Pending)], changedOf, ct).ConfigureAwait(false);

        foreach (var target in targets.Where(t => t.Pending))
        {
            var awaiting = awaitingOf.GetValueOrDefault(target) ?? [];
            var approved = approvedOf.GetValueOrDefault(target) ?? [];
            var rows = new List<PatchRow>();
            var applied = 0;

            foreach (var group in changedOf[target].GroupBy(c => c.Cell.RowKey, StringComparer.Ordinal))
            {
                target.Existing.TryGetValue(group.Key, out var row);

                var patchCells = group
                    .Where(c => !awaiting.Contains($"{c.Cell.RowKey}:{c.Column.Code}")
                                && !approved.ContainsKey($"{c.Cell.RowKey}:{c.Column.Code}"))
                    .Select(c => new PatchCell(c.Column.Code, c.Cell.Value))
                    .ToList();

                if (patchCells.Count == 0)
                {
                    continue;
                }

                // ⚠ An existing row — with its version (update), a missing one — `null`
                // (create, R-B2): the target row is described in the template, and its
                // appearance is not a conflict.
                rows.Add(new PatchRow(group.Key, BaseVersion: row?.RowVersion, patchCells));
                applied += patchCells.Count;
            }

            target.Plan = new WritePlan(
                rows,
                kept[target],
                applied,
                [.. awaiting.Order(StringComparer.Ordinal)],
                [.. rejectedOf[target].Order(StringComparer.Ordinal)],
                closedOf[target],
                [.. SkipsOf(changedOf[target], approved).Concat(ownerApprovedOf.GetValueOrDefault(target) ?? [])
                    .OrderBy(s => s.Cell, StringComparer.Ordinal)]);
        }
    }

    /// <summary>A plan step for one instance: a refusal is the instance's consequence (the one-at-a-time call rethrows it).</summary>
    private static async Task PlanStepAsync(Target target, Func<Task> step)
    {
        if (!target.Pending)
        {
            return;
        }

        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            target.Failure = ex;
        }
    }

    /// <summary>
    /// D-462 (Q-17, option A of the product owner's decision): changed cells of columns whose owner is another and CLOSED
    /// period (the year anchor): <c>rowKey:columnCode@periodKey</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ The write handler rejects the WHOLE batch if even one cell lands in the owner's closed period, and
    /// materialization of an open month failed because of one column of the closed anchor. Now such cells are removed from
    /// the batch before the handler (the rest is written), and the job puts the event into the coverage log. There are no values in the list.
    /// <para>
    /// ✎ recalc-window (decision 9-A, "project window" plan §6 item 8): "closed" — by the DOCUMENT TEMPLATE RULE
    /// (<see cref="IPeriodStore.FindPeriodStatesAsync"/>: the effective state on the clock, the template window in the project, the exception
    /// "month opened for the document"), not by the saved project <c>doc.Period.State</c>. Until then: a template with its own
    /// (narrower) rule had already closed the month while the project state was still <c>Grace</c> — cells stayed in the batch, the write handler
    /// rejected it entirely, and materialization of an open month failed; and vice versa — a month opened for the document
    /// by an exception was removed from the batch although the handler would have accepted it. A single query, as before.
    /// </para>
    /// <para>
    /// fx-integration-approved-month: the second list is <c>rowKey:columnCode</c> of the columns of another month for which
    /// the sheet is approved, with that month. A write into the sheet's own month is refused there; a write from another month
    /// has no decision about the owner's state, so it is taken out here. Shared columns are not in it: they have their own
    /// rule (<c>WithheldAsync</c>). A version without a workflow has no such states.
    /// </para>
    /// </remarks>
    private async Task<(List<string> Closed, Dictionary<string, string> Approved)> LockedOwnersAsync(
        Routing routing, PeriodKey periodKey, List<(PlannedCell Cell, ColumnDef Column)> changed, HashSet<int>? knownClosed, CancellationToken ct)
    {
        var owners = new Dictionary<int, PeriodKey>();
        foreach (var column in changed.Select(c => c.Column).DistinctBy(c => c.Id))
        {
            var owner = await monthRouter!
                .OwnerPeriodAsync(routing.Document, routing.Table, column, periodKey, ct)
                .ConfigureAwait(false);
            if (owner != periodKey)
            {
                owners[column.Id] = owner;
            }
        }

        if (owners.Count == 0)
        {
            return ([], []);
        }

        var keys = owners.Values.Select(o => o.Value).Distinct().ToList();
        var closedKeys = knownClosed ?? (periods is not null
            ? (await periods.FindPeriodStatesAsync(routing.Document.DocumentId, keys, ct).ConfigureAwait(false))
                .Where(s => s.Value == PeriodState.Closed)
                .Select(s => s.Key)
                .ToHashSet()
            : (await db.Periods.AsNoTracking()
                .Where(p => p.ProjectId == routing.Document.ProjectId && keys.Contains(p.PeriodKeyValue)
                            && p.State == PeriodState.Closed)
                .Select(p => p.PeriodKeyValue)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToHashSet());

        var documentId = routing.Document.DocumentId;
        var sheetDefId = routing.Table.SheetDefId;
        var monthOwners = changed.Select(c => c.Column)
            .Where(c => c.IsMonthColumn && owners.TryGetValue(c.Id, out var owner) && !closedKeys.Contains(owner.Value))
            .Select(c => owners[c.Id].Value)
            .Distinct()
            .ToList();
        var approvedKeys = monthOwners.Count == 0
            ? []
            : (await db.ApprovalStates.AsNoTracking().ExceptWorkflowNone(db)
                .Where(a => a.DocumentId == documentId && a.SheetDefId == sheetDefId && a.SheetCopyId == null
                            && monthOwners.Contains(a.PeriodKey)
                            && SourceMonthRule.KeepingStates.Contains(a.Status))
                .Select(a => a.PeriodKey)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToHashSet();
        var approved = changed
            .Where(c => c.Column.IsMonthColumn && owners.TryGetValue(c.Column.Id, out var owner) && approvedKeys.Contains(owner.Value))
            .DistinctBy(c => $"{c.Cell.RowKey}:{c.Column.Code}", StringComparer.Ordinal)
            .ToDictionary(
                c => $"{c.Cell.RowKey}:{c.Column.Code}",
                c => owners[c.Column.Id].Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparer.Ordinal);

        List<string> closed =
        [
            .. changed
                .Where(c => owners.TryGetValue(c.Column.Id, out var owner) && closedKeys.Contains(owner.Value))
                .Select(c => c.Cell.RowKey + ":" + c.Column.Code + "@"
                             + owners[c.Column.Id].Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Order(StringComparer.Ordinal),
        ];
        return (closed, approved);
    }

    /// <summary>
    /// Changed row values the column will not accept: <c>rowKey:columnCode</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ A registry record must belong to the registry of the COLUMN and be in circulation — the same
    /// conditions by which the handler rejects the batch (<c>C7</c>, <c>ECR-CELL-4223</c>:
    /// foreign, missing, deleted, disabled, not effective on the last day of the
    /// period), and the same projection (<see cref="RegistryStore.FindEntryStandingsAsync"/>).
    /// The rules are not substituted: the handler will check again; here only that which it would use
    /// to reject the WHOLE event batch because of one is filtered out.
    ///
    /// ⚠ Only changed values: the same as what already stands in the cell, the handler
    /// skips without checking (<c>C7</c>), and it does not reach it anyway.
    ///
    /// ⚠ Value kind and column type: <see cref="IntegrationValueKind.Lookup"/> —
    /// only into a <c>Lookup</c> column and vice versa (a record Id and a number are both integers alike,
    /// and an Id would be silently written into a numeric column); the rest is parsed by
    /// <see cref="CellValueReader.Read"/> — the same parsing as in the handler.
    /// </remarks>
    private async Task<HashSet<string>> RejectedValuesAsync(
        long documentId,
        PeriodKey periodKey,
        List<(PlannedCell Cell, ColumnDef Column)> changed,
        CancellationToken ct)
    {
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        var lookups = new List<(string Address, long EntryId, int? RegistryDefId)>();

        foreach (var (cell, column) in changed)
        {
            var address = $"{cell.RowKey}:{column.Code}";

            var isLookup = cell.Kind == IntegrationValueKind.Lookup;

            if (isLookup != (column.DataType == CellDataType.Lookup) || !Readable(cell, column))
            {
                rejected.Add(address);
                continue;
            }

            if (isLookup)
            {
                lookups.Add((address, (long)cell.Value!, column.LookupRegistryDefId));
            }
        }

        if (lookups.Count == 0)
        {
            return rejected;
        }

        var standings = (await new RegistryStore(db)
                .FindEntryStandingsAsync([.. lookups.Select(l => l.EntryId).Distinct()], ct)
                .ConfigureAwait(false))
            .ToDictionary(s => s.Id);

        // The effective date is the last day of the period: D-158, as in the handler, the picker and OrphanScanner.
        var bounds = await new PeriodStore(db)
            .FindPeriodBoundsAsync(documentId, periodKey.Value, ct)
            .ConfigureAwait(false);

        // PRMG: the group snapshot is refreshed only on a registry mismatch (Land — unreachable).
        await Application.Permits.Groups.LookupTargetMatcher.EnsureFreshOnMismatchAsync(
            groups,
            lookups.Where(l => standings.ContainsKey(l.EntryId)).Select(l => (l.RegistryDefId, standings[l.EntryId].RegistryDefId)),
            ct).ConfigureAwait(false);

        foreach (var (address, entryId, registryDefId) in lookups)
        {
            // ⚠ Without a profile (null): the registry Deny is not filtered out here — a write on behalf of the integration; the PatchCells
            // handler checks again with the executor's profile (S18).
            if (!standings.TryGetValue(entryId, out var standing)
                || !Application.Permits.Groups.LookupTargetMatcher.Belongs(groups, null, registryDefId, standing.RegistryDefId)
                || standing.IsDeleted
                || !standing.IsActive
                || (bounds is { } period && !standing.IsValidOn(period.PeriodEnd)))
            {
                rejected.Add(address);
            }
        }

        return rejected;
    }

    /// <summary>Whether the column will parse the value (<see cref="CellValueReader.Read"/>).</summary>
    private static bool Readable(PlannedCell cell, ColumnDef column)
    {
        try
        {
            _ = CellValueReader.Read(cell.Value, column);
            return true;
        }
        catch (EcrException)
        {
            return false;
        }
    }

    /// <summary>
    /// Filtering out what stays with the human (<c>D-118</c>): returns the candidates
    /// for writing, and appends what is kept to <paramref name="kept"/> (<c>rowKey:columnCode</c>).
    /// </summary>
    /// <param name="cells">Values to write.</param>
    /// <param name="columnById">Live columns of the table.</param>
    /// <param name="manual">Cells with the last human edit (<see cref="ManualCellsAsync"/>).</param>
    /// <param name="kept">Kept for the human.</param>
    /// <param name="overridden">✎ D-603: cells with a manual value mark (<see cref="OverriddenCellsAsync"/>).</param>
    /// <remarks>
    /// ⛔ One helper for both port methods — both collection cells and event
    /// rows. Two filters of one rule would diverge just as the
    /// addressing of the two write paths diverged (<c>A7-27</c>).
    /// </remarks>
    private static List<(PlannedCell Cell, ColumnDef Column)> KeepManual(
        IReadOnlyList<PlannedCell> cells,
        Dictionary<int, ColumnDef> columnById,
        HashSet<string> manual,
        List<string> kept,
        HashSet<string> overridden)
    {
        var candidates = new List<(PlannedCell Cell, ColumnDef Column)>();

        foreach (var cell in cells)
        {
            if (!columnById.TryGetValue(cell.ColumnDefId, out var column))
            {
                // The column is not among the live columns of this table. Mappings
                // of other tables no longer reach here (the job narrows them to the
                // table of the instance, adjacent D16-03), so what remains is
                // a deleted column — a configuration error, and it must not be
                // passed over silently, but must not crash in the middle of the transfer either.
                kept.Add($"{cell.RowKey}:columnDef={cell.ColumnDefId}");
                continue;
            }

            // ⛔ Cells edited by a human are not touched (`D-118`). The sign is
            // the origin of the last change in the cell log: `UserEdit` (grid)
            // and `Import` (Excel workbook, D2-01) mean a deliberate decision, and
            // the integration has no right to erase it.
            //
            // ✎ D-603: a cell under a PI binding (`Governed`) is judged ONLY by the manual value mark
            // (`doc.CellFormulaOverride`): the log lies here — a human who erased the manual value leaves the last
            // entry human, and PI would never return. Only a cell bound a moment ago is asked both ways: an emptied cell holds nothing there.
            var address = $"{cell.RowKey}:{column.Code}";
            if ((cell.Governed && overridden.Contains(address)) || (cell.ByJournal && manual.Contains(address)))
            {
                kept.Add(address);
                continue;
            }

            // ⛔ Z2-01: a boundary number (fold, conversion, event point) is calculated, not entered: rounded to the column's `Scale`
            // (at most 16) BEFORE the filtering of unchanged values and before the handler (<see cref="IntegrationValueScale"/>).
            // Otherwise a column with `Scale = 3` rejected `1.3333333333333333` (`ValidateValue` item 7), the handler — the
            // whole table batch, and comparing with the effective value would see a "change" on every run.
            candidates.Add((cell.Value is null ? cell : cell with { Value = IntegrationValueScale.ToColumn(cell.Value, column) }, column));
        }

        return candidates;
    }

    /// <summary>
    /// ✎ D-603: cells under a PI binding (<see cref="PlannedCell.Governed"/>) with a manual value mark
    /// (<c>doc.CellFormulaOverride</c>, of any kind): <c>rowKey:columnCode</c> of each instance.
    /// </summary>
    /// <remarks>
    /// ⚠ Read AFTER the row versions (the order of <see cref="PlanAsync"/>): a mark set after the read is accompanied by
    /// a human write to the row — the version changed, the handler will reject the batch, the retry will see the mark. Zero queries if
    /// there are no governed cells or their rows do not exist yet (a mark without a row is impossible). Lookup is by PK
    /// <c>(PeriodKey, TableRowId, ColumnDefId)</c>; a batch — one query per period.
    /// </remarks>
    private async Task<Dictionary<Target, HashSet<string>>> OverriddenCellsAsync(List<Target> targets, CancellationToken ct)
    {
        var result = targets.ToDictionary(t => t, _ => new HashSet<string>(StringComparer.Ordinal));

        foreach (var byPeriod in targets.GroupBy(t => t.PeriodKey))
        {
            var rowIds = byPeriod
                .SelectMany(t => t.Cells
                    .Where(c => c.Governed && t.Existing.ContainsKey(c.RowKey))
                    .Select(c => t.Existing[c.RowKey].Id))
                .Distinct()
                .ToList();

            if (rowIds.Count == 0)
            {
                continue;
            }

            var periodValue = byPeriod.Key.Value;
            var marks = await db.CellFormulaOverrides
                .AsNoTracking()
                .Where(o => o.PeriodKeyValue == periodValue && rowIds.Contains(o.TableRowId))
                .Select(o => new { o.TableRowId, o.ColumnDefId })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var ownerOfRow = byPeriod
                .SelectMany(t => t.Existing.Values.Select(r => (r.Id, Target: t, r.RowKey)))
                .ToDictionary(r => r.Id, r => (r.Target, r.RowKey));
            foreach (var mark in marks)
            {
                if (ownerOfRow.TryGetValue(mark.TableRowId, out var owner)
                    && owner.Target.ColumnById.TryGetValue(mark.ColumnDefId, out var column))
                {
                    result[owner.Target].Add($"{owner.RowKey}:{column.Code}");
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Cells into which the period rule allows writing only with human
    /// confirmation (<c>FR-2.16</c>, <c>AllowWithConfirmation</c>): <c>rowKey:columnCode</c> of each instance.
    /// </summary>
    /// <remarks>
    /// ⛔ Confirmation is a human action, and the integration cannot and must not
    /// confirm: a write into such a cell from a technical write would mean
    /// an automatic confirmation that nobody gave. So such cells are NOT
    /// written, but returned as a separate list — the job puts them into the coverage
    /// log (<c>D-118</c>: "collected but not written" — not silently).
    ///
    /// ⚠ We ask the same access service with the same profile with which the write handler
    /// will make its decision — we do not repeat the rules here. The remaining refusals
    /// (closed period, submitted sheet, calculated column) are given by the handler, as
    /// before: here only what the handler WOULD have allowed without
    /// a confirmation that was not given is filtered out, and the shared values of a year sheet with an
    /// approved month (<c>DependentMonthsLocked</c>): the handler refuses the whole batch for one such cell, and the
    /// values of the open month would be lost with it.
    ///
    /// ⚠ Zero queries when there is nothing to write: the mapping scope guard
    /// (<c>MaterializeMappingScopeTests</c>) runs the patcher without access services.
    /// ✎ D-603 (batch): one instance — one-at-a-time decisions, as before; several — two batch decisions per call.
    /// </remarks>
    private async Task<(Dictionary<Target, HashSet<string>> Awaiting, Dictionary<Target, Dictionary<string, string>> Approved)> WithheldAsync(
        List<Target> targets,
        Dictionary<Target, List<(PlannedCell Cell, ColumnDef Column)>> changedOf,
        CancellationToken ct)
    {
        var result = new Dictionary<Target, HashSet<string>>();
        var approvedOf = new Dictionary<Target, Dictionary<string, string>>();
        var asking = targets.Where(t => changedOf.TryGetValue(t, out var changed) && changed.Count > 0).ToList();

        if (asking.Count == 0)
        {
            return (result, approvedOf);
        }

        var userId = currentUser.UserId
                     ?? throw new InvalidOperationException(
                         "Integration write outside a job: no author (IntegrationActor.EnterAsync was not called).");

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        var inExistingOf = asking.ToDictionary(
            t => t,
            t => changedOf[t]
                .Where(c => t.Existing.ContainsKey(c.Cell.RowKey))
                .Select(c => (c.Cell.RowKey, c.Column.Code, Address: new CellAddress(t.PeriodKey, t.Existing[c.Cell.RowKey].Id, c.Column.Id)))
                .ToList());
        var inNewOf = asking.ToDictionary(
            t => t, t => changedOf[t].Where(c => !t.Existing.ContainsKey(c.Cell.RowKey)).ToList());

        Dictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>> cellDecisions = [];
        Dictionary<long, IReadOnlyDictionary<string, NewRowAccess>> rowDecisions = [];

        if (asking.Count == 1)
        {
            var only = asking[0];
            if (inExistingOf[only].Count > 0)
            {
                cellDecisions[only.TableInstanceId] = await access
                    .CanEditCellsAsync(
                        profile, only.TableInstanceId, only.PeriodKey, [.. inExistingOf[only].Select(c => c.Address).Distinct()], ct)
                    .ConfigureAwait(false);
            }

            if (inNewOf[only].Count > 0)
            {
                rowDecisions[only.TableInstanceId] = await access
                    .CanCreateRowsAsync(
                        profile, only.TableInstanceId, [.. inNewOf[only].Select(c => c.Cell.RowKey).Distinct(StringComparer.Ordinal)], ct)
                    .ConfigureAwait(false);
            }
        }
        else
        {
            var cellRequests = asking
                .Where(t => inExistingOf[t].Count > 0)
                .Select(t => new CellsAccessRequest(
                    t.TableInstanceId, t.PeriodKey, [.. inExistingOf[t].Select(c => c.Address).Distinct()]))
                .ToList();
            if (cellRequests.Count > 0)
            {
                foreach (var (id, decisions) in await access.CanEditCellsBatchAsync(profile, cellRequests, ct).ConfigureAwait(false))
                {
                    cellDecisions[id] = decisions;
                }
            }

            var rowRequests = asking
                .Where(t => inNewOf[t].Count > 0)
                .ToDictionary(
                    t => t.TableInstanceId,
                    IReadOnlyCollection<string> (t) => [.. inNewOf[t].Select(c => c.Cell.RowKey).Distinct(StringComparer.Ordinal)]);
            if (rowRequests.Count > 0)
            {
                foreach (var (id, decisions) in await access.CanCreateRowsBatchAsync(profile, rowRequests, ct).ConfigureAwait(false))
                {
                    rowDecisions[id] = decisions;
                }
            }
        }

        foreach (var target in asking)
        {
            var awaiting = new HashSet<string>(StringComparer.Ordinal);
            var approved = new Dictionary<string, string>(StringComparer.Ordinal);

            if (cellDecisions.TryGetValue(target.TableInstanceId, out var decisions))
            {
                foreach (var (rowKey, code, address) in inExistingOf[target])
                {
                    if (!decisions.TryGetValue(address, out var decision))
                    {
                        continue;
                    }

                    if (decision.RequiresConfirmation)
                    {
                        awaiting.Add($"{rowKey}:{code}");
                    }
                    else if (decision is { IsAllowed: false, Reason: EditDenyReason.DependentMonthsLocked })
                    {
                        var held = $"{rowKey}:{code}";
                        approved[held] = MonthsOf(decision, target);
                        target.Blockers[held] = BlockersOf(decision);
                    }
                }
            }

            if (rowDecisions.TryGetValue(target.TableInstanceId, out var rows))
            {
                foreach (var (cell, column) in inNewOf[target])
                {
                    if (rows.TryGetValue(cell.RowKey, out var row)
                        && row.Columns.TryGetValue(column.Id, out var decision)
                        && decision.RequiresConfirmation)
                    {
                        awaiting.Add($"{cell.RowKey}:{column.Code}");
                    }
                }
            }

            result[target] = awaiting;
            approvedOf[target] = approved;
        }

        return (result, approvedOf);
    }

    /// <summary>Effective values of candidate cells in existing rows — one read per call.</summary>
    private async Task<IReadOnlyDictionary<CellAddress, CellValueData>> CurrentValuesAsync(
        List<Target> targets,
        Dictionary<Target, List<(PlannedCell Cell, ColumnDef Column)>> candidates,
        CancellationToken ct)
    {
        var addresses = targets
            .SelectMany(t => candidates[t]
                .Where(c => t.Existing.ContainsKey(c.Cell.RowKey))
                .Select(c => new CellAddress(t.PeriodKey, t.Existing[c.Cell.RowKey].Id, c.Column.Id)))
            .Distinct()
            .ToList();

        return addresses.Count == 0
            ? new Dictionary<CellAddress, CellValueData>()
            : await cellStore.ReadCellsAsync(addresses, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether Q-17 routing applies to the targets (<c>Collection:MonthColumnRouting</c> or a year layout, monthly project document).
    /// Two commands per batch at most: the tables and the documents.
    /// </summary>
    /// <remarks>
    /// ⚠ The flag is off — no database access at all (like the rest of the router's consumers).
    /// <para>
    /// pi-binding-year: cells bound to PI are written into the month that owns them, so nothing of another month takes part and the
    /// batch goes the way of an ordinary table: with <c>Routing</c> each document costs a read of its whole year.
    /// </para>
    /// </remarks>
    private async Task ResolveRoutingAsync(List<Target> live, List<int> tableIds, CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true })
        {
            return;
        }

        var tables = (await db.TableDefs.AsNoTracking().Where(t => tableIds.Contains(t.Id)).ToListAsync(ct).ConfigureAwait(false))
            .Where(monthRouter.AppliesToTable)
            .ToDictionary(t => t.Id);
        var routed = live.Where(t => tables.ContainsKey(t.TableDefId)).ToList();
        await monthRouter.PrimeDocumentsAsync([.. routed.Select(t => t.DocumentId)], ct).ConfigureAwait(false);

        foreach (var target in routed)
        {
            if (await monthRouter.GetDocumentAsync(target.DocumentId, ct).ConfigureAwait(false) is { } document
                && !await KeepsOwnMonthAsync(target, tables[target.TableDefId], document, ct).ConfigureAwait(false))
            {
                target.Routing = new Routing(tables[target.TableDefId], document);
            }
        }
    }

    /// <summary>Every cell of the target is bound to PI and belongs to the month it is written from.</summary>
    private async Task<bool> KeepsOwnMonthAsync(Target target, TableDef table, MonthRoutingDocument document, CancellationToken ct)
    {
        if (!target.Cells.All(c => c.Governed))
        {
            return false;
        }

        foreach (var columnId in target.Cells.Select(c => c.ColumnDefId).Distinct())
        {
            if (target.ColumnById.TryGetValue(columnId, out var column)
                && await monthRouter!.OwnerPeriodAsync(document, table, column, target.PeriodKey, ct).ConfigureAwait(false) != target.PeriodKey)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Effective table values as a human sees them: the LOGICAL slice (Q-17) — entered cells of columns with a foreign
    /// owner are taken from the owner instance, on the row identifiers of the request instance (D-462).
    /// </summary>
    /// <remarks>
    /// ⛔ A physical read by the request instance addresses (<see cref="CurrentValuesAsync"/>) sees
    /// nothing for such a column — and an unchanged value "changed" on every run: a write, a row "touch" and a recalculation on
    /// every collection. The slice is read by <c>MonthRoutedCellStore</c> with the same rule as the grid.
    /// </remarks>
    private async Task<IReadOnlyDictionary<CellAddress, CellValueData>> LogicalValuesAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var slice = await cellStore.ReadSliceAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false);

        var values = new Dictionary<CellAddress, CellValueData>(slice.Count);
        foreach (var record in slice)
        {
            values[new CellAddress(periodKey, record.Address.TableRowId, record.Address.ColumnDefId)] = record.Value;
        }

        return values;
    }

    /// <summary>Whether the written value would match the effective one.</summary>
    /// <remarks>
    /// ⚠ The comparison uses the same criterion by which the handler decides "there was no
    /// change" for the log (`U-22`): the value parsed per the column
    /// (<see cref="CellValueReader.Read"/>) equals the stored one as a record,
    /// including <c>IsCalculated</c> and <c>IsEmpty</c>. A value the column does not
    /// accept is "changed": the refusal with a reason must come from the handler, not from a
    /// silent skip here.
    /// </remarks>
    private static bool Unchanged(
        PlannedCell cell,
        ColumnDef column,
        long rowId,
        PeriodKey periodKey,
        IReadOnlyDictionary<CellAddress, CellValueData> current)
    {
        var found = current.TryGetValue(new CellAddress(periodKey, rowId, column.Id), out var stored);

        // ⚠ D-462: clearing is "unchanged" if there is no cell or it is already empty (otherwise a write and recalculation on every run).
        if (cell.Value is null)
        {
            return !found || stored!.IsEmpty;
        }

        if (!found)
        {
            return false;
        }

        try
        {
            return CellValueReader.Read(cell.Value, column) == stored;
        }
        catch (EcrException)
        {
            return false;
        }
    }

    /// <summary>
    /// One line for each cell a person has written; the last two say on which versions of the table anybody wrote, the first and the last of them: a
    /// later entry of the source on another version ends the hold as well, and the time of the oldest entry. <c>@renamed</c>: the columns of
    /// other versions whose code does not say which column they are today, mostly none; <c>n</c> is the code of today, without one the entries are of a
    /// column that is no more. <c>d</c>: it is not certain. Such a column only holds a cell, when a person typed its own last entry later than
    /// everything that is certain; what the source wrote or a person emptied there says nothing. <c>m</c>: only its entries of this month; a move to
    /// months in columns gave each month a column of its own (F188).
    /// </summary>
    private const string CellsOfPeopleSql = """
        SELECT p.RowKey, p.Code, p.Held, p.HumanId, p.FirstTable, p.LastTable, p.OldestAt
          FROM (
        SELECT lc.RowKey, x.Code,
               CAST(CASE WHEN MAX(CASE WHEN x.Doubt = 0 THEN lc.TypedId END) = MAX(CASE WHEN x.Doubt = 0 THEN lc.LastId END)
                           OR MAX(CASE WHEN x.Doubt = 1 AND lc.TypedId = lc.LastId THEN lc.LastId END) > ISNULL(MAX(CASE WHEN x.Doubt = 0 THEN lc.LastId END), 0)
                         THEN 1 ELSE 0 END AS bit) AS Held,
               MAX(lc.HumanId) AS HumanId,
               MIN(MIN(cd.TableDefId)) OVER () AS FirstTable,
               MAX(MAX(cd.TableDefId)) OVER () AS LastTable,
               MIN(MIN(lc.FirstAt)) OVER () AS OldestAt
          FROM last_change AS lc
          JOIN cfg.ColumnDef AS cd ON cd.Id = lc.ColumnDefId
          LEFT JOIN @name AS k
            ON k.ColumnDefId = lc.ColumnDefId AND k.Visit = lc.Visit AND (k.[Month] IS NULL OR k.[Month] = lc.[Month])
         CROSS APPLY (SELECT cd.Code, 0 AS Doubt WHERE k.ColumnDefId IS NULL UNION ALL SELECT k.Code, CAST(k.Doubt AS int) WHERE k.Code IS NOT NULL) AS x
         GROUP BY lc.RowKey, x.Code
               ) AS p
         WHERE p.HumanId IS NOT NULL;
        """;

    /// <summary>
    /// <c>@renamed</c> as a table: read once. Joined as JSON it was parsed again for each entry of the journal, 1.5 s for a document with 120 columns.
    /// </summary>
    private const string NamesSql = $"""
        SET NOCOUNT ON;
        DECLARE @name TABLE (ColumnDefId int NOT NULL, Code nvarchar(200) NULL, Doubt bit NOT NULL, [Month] int NULL, {EntriesUnderCodesOfToday.StayTableSql},
                             INDEX IX_name CLUSTERED (ColumnDefId));
        INSERT INTO @name (ColumnDefId, Code, Doubt, [Month], Visit, FromTime, ToTime, FirstKey, LastKey)
        SELECT j.ColumnDefId, j.Code, j.Doubt, j.[Month], {EntriesUnderCodesOfToday.StayValuesSql}
          FROM OPENJSON(@renamed) WITH (ColumnDefId int '$.c', Code nvarchar(200) '$.n', Doubt bit '$.d', [Month] int '$.m', {EntriesUnderCodesOfToday.StayColumnsSql}) AS j;
        """;

    /// <summary>The month of the entry, for the columns whose entries are told apart by it.</summary>
    private const string MonthOfEntrySql = "CASE WHEN b.ByMonth = 1 THEN c.PeriodKey % 100 END";

    /// <summary>
    /// Whether the entries of a column are told apart by month, and on which stay of the project on that version this one was written (F187).
    /// </summary>
    /// <remarks>The stays of a column do not overlap, so an entry finds one line at the most.</remarks>
    private const string ColumnsByMonthSql =
        "LEFT JOIN (SELECT m.ColumnDefId, m.Visit, m.FromTime, m.ToTime, m.FirstKey, m.LastKey, MAX(CASE WHEN m.[Month] IS NOT NULL THEN 1 ELSE 0 END) AS ByMonth "
        + "FROM @name AS m GROUP BY m.ColumnDefId, m.Visit, m.FromTime, m.ToTime, m.FirstKey, m.LastKey) AS b ON " + EntriesUnderCodesOfToday.CoversSql;

    /// <summary>
    /// The text of the "cells whose last change was made by a human" query is production, and the test measures it as well.
    /// </summary>
    /// <remarks>
    /// ⛔ R5-Q1-01: <c>c.DocumentId = @document</c> — the leading column of <c>IX_CellChange_Cell
    /// (DocumentId, TableRowId, ColumnDefId, ChangedAt DESC)</c>. Without it no index of
    /// <c>aud.CellChange</c> gave a seek (the PK is <c>(ChangedAt, Id)</c>, partitions by <c>ChangedAt</c>),
    /// and the query scanned the ENTIRE system audit log for every integration write, every retry attempt
    /// and every cell of the one-at-a-time fallback. The semantics are the same: the log of an instance row always
    /// belongs to the instance's document, and the join with <c>r.Id</c> already discarded the audit of
    /// deleted/recreated rows.
    /// <para>
    /// F145: a cell a person emptied (<c>NewValue</c> NULL or an empty text) is not held: the next load writes the number of the source again.
    /// F109: the last entry is the one with the highest <c>Id</c>. Entries of one cell get their numbers one after another, because their writers
    /// wait for the row; the clocks of two servers may differ. The column is known by its CODE: a new version of the template gives it another id.
    /// <c>@renamed</c> names the columns whose code has changed since (<see cref="UnderCodesOfTodayAsync"/>): their entries count under the code of today.
    /// </para>
    /// </remarks>
    public const string ManualCellsSql = $"""
        {NamesSql}
        WITH last_change AS (
            SELECT c.RowKey, c.ColumnDefId, {MonthOfEntrySql} AS [Month], b.Visit, MIN(c.ChangedAt) AS FirstAt, MAX(c.Id) AS LastId, MAX(CASE WHEN c.Origin IN ({CellChangeOrigins.HumanOriginsSql}) THEN c.Id END) AS HumanId,
                   MAX(CASE WHEN c.Origin IN ({CellChangeOrigins.HumanOriginsSql}) AND DATALENGTH(c.NewValue) > 0 THEN c.Id END) AS TypedId
              FROM doc.TableRow AS r
              JOIN aud.CellChange AS c
                ON c.DocumentId = @document
               AND c.TableRowId = r.Id
               AND c.PeriodKey = r.PeriodKey
              {ColumnsByMonthSql}
             WHERE r.PeriodKey = @period AND r.TableInstanceId = @instance
             GROUP BY c.RowKey, c.ColumnDefId, b.Visit, {MonthOfEntrySql}
        )
        {CellsOfPeopleSql}
        """;

    /// <summary>
    /// The same for a table with Q-17 routing (D-462): the cell log of ALL instances of this document table
    /// in the period's year — a human edit of a column with a foreign owner lies at the owner's physical address.
    /// </summary>
    /// <remarks>
    /// One month keeps the cell, as <c>MonthColumnRouter.OwnerOf</c> says: that of its column, otherwise the first of the year in the calendar of the
    /// project. A column whose month the calendar lacks, and a period outside it, stay with the month that is loaded (<c>@period</c>). A month column has
    /// only the entries of its own month; in a shared one the other months may have entries from the time when each had a copy
    /// of its own. The move to a year layout left the number of the month that keeps the cell, or, when it had none, brought that of the latest month
    /// with one (<c>AnchorFillSql</c>, without an entry). So the last entry of THAT month decides, not the last of the year. An emptying in the
    /// month that keeps the cell counts only when the cell is empty now: otherwise it came before the move that brought the number.
    /// </remarks>
    public const string ManualCellsRoutedSql = $"""
        {NamesSql}
        DECLARE @month TABLE (PeriodKey int NOT NULL PRIMARY KEY);
        INSERT INTO @month (PeriodKey)
        SELECT p.PeriodKey
          FROM doc.Document AS d
          JOIN doc.Period AS p ON p.ProjectId = d.ProjectId
         WHERE d.Id = @document AND p.PeriodKey BETWEEN @yearFrom AND @yearTo;
        DECLARE @owner TABLE (Code nvarchar(200) NOT NULL, ColumnDefId int NOT NULL, PeriodKey int NOT NULL, IsAlone bit NOT NULL, INDEX IX_owner CLUSTERED (Code));
        INSERT INTO @owner (Code, ColumnDefId, PeriodKey, IsAlone)
        SELECT c.Code, c.Id,
               CASE WHEN f.HasPeriod = 0 THEN @period WHEN c.IsMonthColumn = 1 THEN ISNULL(m.PeriodKey, @period) ELSE f.FirstKey END,
               CASE WHEN f.HasPeriod = 0 OR c.IsMonthColumn = 1 THEN 1 ELSE 0 END
          FROM cfg.ColumnDef AS c
         CROSS JOIN (SELECT MIN(a.PeriodKey) AS FirstKey, ISNULL(MAX(CASE WHEN a.PeriodKey = @period THEN 1 ELSE 0 END), 0) AS HasPeriod FROM @month AS a) AS f
          LEFT JOIN @month AS m ON c.IsMonthColumn = 1 AND m.PeriodKey = @yearFrom - 1 + c.MonthNumber
         WHERE c.TableDefId = @table AND c.IsDeleted = 0;
        WITH last_change AS (
            SELECT c.RowKey, c.ColumnDefId, c.PeriodKey, c.TableRowId, b.Visit, MIN(c.ChangedAt) AS FirstAt, MAX(c.Id) AS LastId,
                   MAX(CASE WHEN DATALENGTH(c.NewValue) > 0 THEN c.Id END) AS NumberId,
                   MAX(CASE WHEN c.Origin IN ({CellChangeOrigins.HumanOriginsSql}) THEN c.Id END) AS HumanId,
                   MAX(CASE WHEN c.Origin IN ({CellChangeOrigins.HumanOriginsSql}) AND DATALENGTH(c.NewValue) > 0 THEN c.Id END) AS TypedId
              FROM doc.TableInstance AS i
              JOIN doc.TableRow AS r
                ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
              JOIN aud.CellChange AS c
                ON c.DocumentId = @document
               AND c.TableRowId = r.Id
               AND c.PeriodKey = r.PeriodKey
              {ColumnsByMonthSql}
             WHERE i.DocumentId = @document AND i.TableDefId = @table AND i.SheetCopyId IS NULL
               AND i.PeriodKey BETWEEN @yearFrom AND @yearTo
             GROUP BY c.RowKey, c.ColumnDefId, c.PeriodKey, c.TableRowId, b.Visit
        ), by_month AS (
            SELECT lc.RowKey, x.Code, lc.PeriodKey, MAX(lc.TableRowId) AS TableRowId, MAX(lc.HumanId) AS HumanId,
                   ISNULL(MAX(CASE WHEN x.Doubt = 0 THEN lc.LastId END), 0) AS LastId,
                   MAX(CASE WHEN x.Doubt = 0 THEN lc.NumberId END) AS NumberId,
                   MAX(CASE WHEN x.Doubt = 0 THEN lc.TypedId END) AS TypedId,
                   MAX(CASE WHEN x.Doubt = 1 AND lc.TypedId = lc.LastId THEN lc.LastId END) AS DoubtId,
                   MIN(MIN(cd.TableDefId)) OVER () AS FirstTable,
                   MAX(MAX(cd.TableDefId)) OVER () AS LastTable,
                   MIN(MIN(lc.FirstAt)) OVER () AS OldestAt
              FROM last_change AS lc
              JOIN cfg.ColumnDef AS cd ON cd.Id = lc.ColumnDefId
              LEFT JOIN @name AS k
                ON k.ColumnDefId = lc.ColumnDefId AND k.Visit = lc.Visit AND (k.[Month] IS NULL OR k.[Month] = lc.PeriodKey % 100)
             CROSS APPLY (SELECT cd.Code, 0 AS Doubt WHERE k.ColumnDefId IS NULL UNION ALL SELECT k.Code, CAST(k.Doubt AS int) WHERE k.Code IS NOT NULL) AS x
             GROUP BY lc.RowKey, x.Code, lc.PeriodKey
        ), judged AS (
            SELECT b.RowKey, b.Code, b.PeriodKey, b.HumanId, b.FirstTable, b.LastTable, b.OldestAt, o.ColumnDefId,
                   CASE WHEN o.PeriodKey = b.PeriodKey THEN 1 ELSE 0 END AS IsOwner,
                   CASE WHEN b.NumberId = b.LastId OR b.DoubtId > b.LastId THEN 1 ELSE 0 END AS HasNumber,
                   CASE WHEN b.TypedId = b.LastId OR b.DoubtId > b.LastId THEN 1 ELSE 0 END AS IsTyped,
                   CASE WHEN b.DoubtId > b.LastId THEN b.DoubtId ELSE b.LastId END AS CountsId,
                   CASE WHEN o.PeriodKey = b.PeriodKey THEN b.TableRowId END AS OwnerRowId,
                   CASE WHEN o.PeriodKey = b.PeriodKey AND b.LastId > ISNULL(b.NumberId, 0) THEN b.LastId END AS EmptiedId
              FROM by_month AS b
              LEFT JOIN @owner AS o ON o.Code = b.Code
             WHERE o.PeriodKey IS NULL OR o.IsAlone = 0 OR o.PeriodKey = b.PeriodKey
        ), placed AS (
            SELECT j.RowKey, j.Code, j.ColumnDefId, j.IsTyped, j.CountsId, j.FirstTable, j.LastTable, j.OldestAt,
                   ROW_NUMBER() OVER (PARTITION BY j.RowKey, j.Code ORDER BY j.HasNumber DESC, j.IsOwner DESC, j.PeriodKey DESC) AS Place,
                   MAX(j.HumanId) OVER (PARTITION BY j.RowKey, j.Code) AS HumanId,
                   MAX(CASE WHEN j.IsOwner = 1 THEN j.PeriodKey END) OVER (PARTITION BY j.RowKey, j.Code) AS OwnerKey,
                   MAX(j.OwnerRowId) OVER (PARTITION BY j.RowKey, j.Code) AS OwnerRowId,
                   MAX(j.EmptiedId) OVER (PARTITION BY j.RowKey, j.Code) AS EmptiedId
              FROM judged AS j
        )
        SELECT p.RowKey, p.Code,
               CAST(CASE WHEN p.IsTyped = 1
                              AND (p.EmptiedId IS NULL OR p.EmptiedId < p.CountsId
                                   OR EXISTS (SELECT 1 FROM doc.CellValue AS v
                                               WHERE v.PeriodKey = p.OwnerKey AND v.TableRowId = p.OwnerRowId AND v.ColumnDefId = p.ColumnDefId AND v.IsEmpty = 0))
                         THEN 1 ELSE 0 END AS bit) AS Held,
               p.HumanId, p.FirstTable, p.LastTable, p.OldestAt
          FROM placed AS p
         WHERE p.Place = 1 AND p.HumanId IS NOT NULL;
        """;

    /// <summary>Cells of a table with Q-17 routing whose last change was made by a human (D-462).</summary>
    private Task<HumanEntries> ManualCellsRoutedAsync(
        long documentId, int tableDefId, PeriodKey periodKey, string renamed, CancellationToken ct)
        => ReadManualAsync(
            ManualCellsRoutedSql,
            parameters =>
            {
                parameters.Add("@document", System.Data.SqlDbType.BigInt).Value = documentId;
                parameters.Add("@table", System.Data.SqlDbType.Int).Value = tableDefId;
                parameters.Add("@period", System.Data.SqlDbType.Int).Value = periodKey.Value;
                parameters.Add("@yearFrom", System.Data.SqlDbType.Int).Value = (periodKey.Year * 100) + 1;
                parameters.Add("@yearTo", System.Data.SqlDbType.Int).Value = (periodKey.Year * 100) + 99;
                parameters.Add("@renamed", System.Data.SqlDbType.NVarChar, -1).Value = renamed;
            },
            ct);

    /// <summary>Cells whose last change was made by a human.</summary>
    /// <param name="documentId">The instance's document — the leading column of the log index (R5-Q1-01).</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="renamed">Columns of other versions with another code today: <see cref="UnderCodesOfTodayAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ A raw query, not LINQ: <c>aud.CellChange</c> is an immutable log, and
    /// it is deliberately NOT an EF entity. Giving it a <c>DbSet</c> would mean
    /// opening up the possibility of writing to it from application code, and an "immutable
    /// log" holds exactly on there being no such possibility (B01 §6.4).
    ///
    /// ⚠ The LAST change of each cell is taken, not any: a cell could
    /// first be filled by hand and then deliberately handed over to the integration.
    /// </remarks>
    private Task<HumanEntries> ManualCellsAsync(
        long documentId, long tableInstanceId, PeriodKey periodKey, string renamed, CancellationToken ct)
        => ReadManualAsync(
            ManualCellsSql,
            parameters =>
            {
                parameters.AddWithValue("@period", periodKey.Value);
                parameters.AddWithValue("@instance", tableInstanceId);
                parameters.Add("@document", System.Data.SqlDbType.BigInt).Value = documentId;
                parameters.Add("@renamed", System.Data.SqlDbType.NVarChar, -1).Value = renamed;
            },
            ct);

    /// <summary>What the journal says about people, by <c>rowKey:columnCode</c>.</summary>
    /// <param name="Held">Cells whose last entry is a value of a person.</param>
    /// <param name="Last">The newest entry of a person, also where a machine has written since.</param>
    private sealed record HumanEntries(HashSet<string> Held, Dictionary<string, long> Last)
    {
        /// <summary>Tables, one for each version, the entries were written in, those of the source too; the first and the last are enough.</summary>
        public HashSet<int> Tables { get; } = [];

        /// <summary>The time of the oldest entry of the instance, of anybody.</summary>
        public DateTime Oldest { get; set; }

        public static HumanEntries None() => new(new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, long>(StringComparer.Ordinal));
    }

    private readonly EntriesUnderCodesOfToday _entries = new(db, moves);

    /// <summary>What <see cref="EntriesUnderCodesOfToday"/> said about a table.</summary>
    /// <param name="Lines"><c>@renamed</c>.</param>
    /// <param name="Since">It holds for entries from this moment on; the smallest time - for all.</param>
    /// <param name="LastMove">The newest kept move of the project then.</param>
    private sealed record RenamedColumns(string Lines, DateTime Since, long? LastMove);

    /// <summary>The columns of the other versions with another code today, by project and table; lives as long as the patcher, or until the project moves.</summary>
    private readonly Dictionary<(int ProjectId, int TableDefId), RenamedColumns> _renamed = [];

    /// <summary>
    /// The entries of people under the codes the columns have today. A move to another version of the template does not touch the journal: an entry from
    /// before keeps the id of the former column, and the column may have another code since (<c>cfg.ColumnRename</c>), or one for each month (F188).
    /// </summary>
    /// <remarks>
    /// The renames are looked up once for each table of a project, and only when a person has written and somebody, a person or the source, did so
    /// on another version; the journal of that one instance is then read again if there are any. Entries that all name the version of today are looked up
    /// only for a project whose kept moves say that it has been there before (F187, one command for the projects of the batch).
    /// ⛔ Each batch asks anew whether the project has moved, with that same command: a load is many transactions, and a move may end between two of them.
    /// The moves that ended before the oldest entry of the instance are not read; for an instance with an older one the table is looked up again.
    /// ⛔ Where the renames do not decide which column it is, the number a person typed is held: it is rather kept than lost.
    /// The cell shows it as typed, and clearing it lets the source write again.
    /// </remarks>
    private async Task<HumanEntries> UnderCodesOfTodayAsync(
        Target target, IReadOnlyCollection<Target> batch, Func<string, Task<HumanEntries>> read, CancellationToken ct)
    {
        var key = (target.ProjectId, target.TableDefId);
        var known = _renamed.GetValueOrDefault(key);
        if (known is not null && known.LastMove != await LastMoveAsync().ConfigureAwait(false))
        {
            // Before the entries are read: the lines from before the move may leave out the only ones there are.
            known = null;
        }

        // Lines that don't hold for every entry may hide an older one: then the entries are read as they are first.
        var first = known is not null && known.Since == DateTime.MinValue ? known.Lines : EntriesUnderCodesOfToday.None;
        var entries = await read(first).ConfigureAwait(false);
        if (entries.Tables.Count == 0)
        {
            return entries;
        }

        if (known is null || entries.Oldest < known.Since)
        {
            if (known is null && entries.Tables.All(t => t == target.TableDefId)
                && !await _entries.MayReturnAsync(target.ProjectId, batch.Select(t => t.ProjectId), ct).ConfigureAwait(false))
            {
                return entries;
            }

            var last = await LastMoveAsync().ConfigureAwait(false);
            var (lines, since) = await _entries.OfTablesSinceAsync(
                target.ProjectId, target.DocumentId, [target.TableDefId],
                target.ColumnById.ToDictionary(c => c.Key, c => new ColumnOfToday(c.Value.Code, c.Value.IsMonthColumn ? c.Value.MonthNumber : null)),
                entries.Oldest, ct).ConfigureAwait(false);
            _renamed[key] = known = new RenamedColumns(lines, since, last);
        }

        return known.Lines == first ? entries : await read(known.Lines).ConfigureAwait(false);

        // One command for the projects of the batch, however often it is asked.
        Task<long?> LastMoveAsync() => _entries.LastMoveAsync(target.ProjectId, batch.Select(t => t.ProjectId), ct);
    }

    /// <summary>Executes the "human edits" query on its own connection: <c>rowKey:columnCode</c>.</summary>
    /// <remarks>⚠ One place for opening the connection for both queries (guard <c>OutboundConnectionPolicyTests</c>).</remarks>
    private async Task<HumanEntries> ReadManualAsync(
        string sql, Action<Microsoft.Data.SqlClient.SqlParameterCollection> bind, CancellationToken ct)
    {
        var manual = HumanEntries.None();

        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(
            db.Database.GetConnectionString());

        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind(command.Parameters);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var address = $"{reader.GetString(0)}:{reader.GetString(1)}";
            manual.Last[address] = reader.GetInt64(3);
            if (reader.GetBoolean(2))
            {
                manual.Held.Add(address);
            }

            manual.Tables.Add(reader.GetInt32(4));
            manual.Tables.Add(reader.GetInt32(5));
            manual.Oldest = DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc);
        }

        return manual;
    }
}

/// <summary>Collection coverage log on top of <c>itg.CollectionCoverage</c>.</summary>
public sealed class CoverageJournal(EcrDbContext db, IClock clock) : ICoverageJournal
{
    /// <inheritdoc />
    public async Task RecordAsync(
        int sourceEntityId, PeriodKey periodKey, string status, string details, CancellationToken ct)
    {
        db.CollectionCoverages.Add(
            CollectionCoverage.Skipped(sourceEntityId, periodKey.Value, status, details, clock.UtcNow));

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RecordManyAsync(IReadOnlyList<CoverageEvent> events, CancellationToken ct)
    {
        if (events.Count == 0)
        {
            return;
        }

        var now = clock.UtcNow;

        foreach (var e in events)
        {
            db.CollectionCoverages.Add(
                CollectionCoverage.Skipped(e.SourceEntityId, e.PeriodKey.Value, e.Status, e.Details, now));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
