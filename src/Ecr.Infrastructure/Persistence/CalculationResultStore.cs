using System.Globalization;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="ICalculationResultStore"/> over <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// Writes **only** to <c>calc.CalculationResult</c>, <c>calc.CalculationStep</c> and (with HSE301
/// A3b) <c>calc.CalculationInput</c>.
/// Methodology results never get into <c>doc.CellValue</c> (D-69).
/// </remarks>
public sealed partial class CalculationResultStore(
    EcrDbContext db,
    IClock clock,
    StaleCountsEpoch? staleEpoch = null,
    int? readCeiling = null,
    IConfiguration? configuration = null,
    SupersededPurgeOptions? purgeOptions = null,
    ILogger<CalculationResultStore>? logger = null,
    CalculationYearResultsCache? yearCache = null,
    int? bulkThreshold = null,
    int? stepBulkThreshold = null)
    : ICalculationResultStore, ICurrentResultFilterReader
{
    /// <summary>Cleanup of rows of non-current runs: explicit settings (tests) or from configuration (off by default).</summary>
    private readonly SupersededPurgeOptions purge = purgeOptions ?? SupersededPurgeOptions.Read(configuration);

    /// <summary>
    /// Reserves a range of identifiers from <c>calc.CalculationResultSeq</c>
    /// with a single <c>sp_sequence_get_range</c> call.
    /// </summary>
    /// <remarks>
    /// ⚠ The range is taken in ONE call for the whole batch, not one
    /// value at a time: the <c>Id</c>s are needed BEFORE the insert, to load results and
    /// trace in one pass. A sequence call per row
    /// would cost millions of round trips on a yearly recalculation.
    /// <para>
    /// ⛔ Directive no. 11, T10 #50: it was a public member of <c>ICalculationResultStore</c>
    /// with no external caller through the port (only an internal
    /// call from <see cref="WriteResultsAsync"/>) - the same pattern as the
    /// private <see cref="ReserveStepIdRangeAsync"/> next to it. Removed from the port, not
    /// deleted: the logic is alive and needed, it is just that nobody except this class
    /// calls it.
    /// </para>
    /// </remarks>
    private async Task<long> ReserveResultIdRangeAsync(int count, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

        // sp_sequence_get_range is unavailable outside SQL Server, so the provider
        // decides the method. Both give a contiguous range, and that is what
        // matters.
        //
        // ⚠ "SQLite in tests" has been removed from here: there is no second provider
        // in the tree, tests with a database run on a real SQL Server. The branch below is
        // a reserve for a provider without sequences, not a description of the current
        // run.
        if (!db.Database.IsSqlServer())
        {
            var last = await db.CalculationResults
                .AsNoTracking()
                .Select(r => (long?)r.Id)
                .MaxAsync(ct)
                .ConfigureAwait(false);

            return (last ?? 0) + 1;
        }

        return await SequenceRangeAsync(count, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reserves <paramref name="size"/> consecutive values from
    /// <c>calc.CalculationResultSeq</c> and returns the first.
    /// </summary>
    /// <remarks>
    /// The reservation is atomic and outside the caller's transaction: two parallel
    /// writers never get a shared value, no matter when each of
    /// them commits afterwards.
    /// </remarks>
    private async Task<long> SequenceRangeAsync(long size, CancellationToken ct)
    {
        var range = await db.Database
            .SqlQuery<long>($"""
                DECLARE @first sql_variant;
                EXEC sys.sp_sequence_get_range
                    @sequence_name = N'calc.CalculationResultSeq',
                    @range_size = {size},
                    @range_first_value = @first OUTPUT;
                SELECT CONVERT(bigint, @first) AS Value;
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return range[0];
    }

    /// <summary>What a run gets at its creation and never changes: its month and its calculation subject.</summary>
    /// <param name="Id">Run.</param>
    /// <param name="PeriodKey">Month; <c>null</c> - a run without one.</param>
    /// <param name="CalcSubjectId">Calculation subject; <c>null</c> - a run of documents.</param>
    /// <param name="DocumentId">Document; <c>null</c> - a run of the project or of a subject.</param>
    private sealed record WrittenRun(long Id, int? PeriodKey, int? CalcSubjectId, long? DocumentId);

    private WrittenRun? _writtenRun;

    /// <summary>
    /// The run whose results are being written. Each methodology of a run writes them through a store of its own, so the row of the run is
    /// asked for once per job (<see cref="CalculationJobCache"/>) and not with each of them. ⛔ Nothing else of the row is kept here: its
    /// state can change while it calculates.
    /// </summary>
    /// <returns><c>null</c> - no such run.</returns>
    private async Task<WrittenRun?> WrittenRunAsync(long calculationRunId, CancellationToken ct)
        => _writtenRun?.Id == calculationRunId
            ? _writtenRun
            : _writtenRun = await CalculationJobCache
                .SharedReadAsync(
                    $"written-run:{calculationRunId}",
                    () => db.CalculationRuns
                        .AsNoTracking()
                        .Where(r => r.Id == calculationRunId)
                        .Select(r => new WrittenRun(r.Id, r.PeriodKey, r.CalcSubjectId, r.DocumentId))
                        .FirstOrDefaultAsync(ct),
                    ct)
                .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task WriteResultsAsync(
        long calculationRunId, IReadOnlyList<CalculationOutput> outputs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outputs);

        var values = outputs.SelectMany(o => o.Values.Select(v => (Output: o, Value: v))).ToList();
        if (values.Count == 0)
        {
            return;
        }

        var run = await WrittenRunAsync(calculationRunId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Run {calculationRunId} does not exist.");

        var nextId = await ReserveResultIdRangeAsync(values.Count, ct).ConfigureAwait(false);

        // ⚠ PeriodKey of the run, not of the row: a result lives in the partition of its
        // period, and a full year is spread over twelve partitions
        // by separate runs.
        var periodKey = run.PeriodKey ?? 0;
        var bulk = UseBulk(values.Count, bulkThreshold);
        var rows = bulk ? new List<CalculationResult>(values.Count) : null;
        bulkPending = null;

        foreach (var (output, value) in values)
        {
            // ✎ integ-calc-subject: a calculation subject run writes results without a document (CK_CRes_Owner).
            var result = run.CalcSubjectId is { } subjectId
                ? CalculationResult.ForSubject(
                    calculationRunId,
                    subjectId,
                    value.MethodologyVersionId,
                    periodKey,
                    output.SourceRowKey,
                    value.OutputCode,
                    value.Value,
                    value.UnitId,
                    value.Kind)
                : new CalculationResult(
                    calculationRunId,
                    value.MethodologyVersionId,
                    periodKey,
                    output.DocumentId,
                    output.SourceRowKey,
                    value.OutputCode,
                    value.Value,
                    value.UnitId,

                    // ⛔ HSE301 A3a (D-175): the kind comes from the module as is. Without it an intermediate
                    // value would land as an output and get into the `rpt.*` slice.
                    value.Kind);

            typeof(Domain.Abstractions.Entity<long>)
                .GetProperty(nameof(Domain.Abstractions.Entity<long>.Id))!
                .SetValue(result, nextId++);

            result.SetSubstance(value.SubstanceEntryId);
            result.SetTable(output.TableInstanceId);
            if (rows is not null)
            {
                rows.Add(result);
            }
            else
            {
                db.CalculationResults.Add(result);
            }
        }

        if (rows is not null)
        {
            await BulkInsertResultsAsync(calculationRunId, rows, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task WriteTraceAsync(
        long calculationRunId, IReadOnlyList<CalculationOutput> outputs,
        TraceLevel traceLevel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outputs);

        // ⛔ Off writes nothing. We control WHAT we write, not how much
        // we store: the policy is "nothing is overwritten" (ZBR-1, ZBR-3).
        if (traceLevel == TraceLevel.Off)
        {
            return;
        }

        var steps = outputs.SelectMany(o => o.Trace.Select(s => (Output: o, Step: s))).ToList();
        var inputs = outputs
            .SelectMany(o => (o.Inputs ?? [])
                .DistinctBy(a => a.ArgumentCode, StringComparer.OrdinalIgnoreCase)
                .Select(a => (Output: o, Argument: a)))
            .ToList();

        if (steps.Count == 0 && inputs.Count == 0)
        {
            return;
        }

        var run = await WrittenRunAsync(calculationRunId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Run {calculationRunId} does not exist.");

        var periodKey = run.PeriodKey ?? 0;

        if (steps.Count > 0)
        {
            await WriteStepsAsync(calculationRunId, periodKey, steps, ct).ConfigureAwait(false);
        }

        if (inputs.Count > 0)
        {
            await WriteInputsAsync(calculationRunId, periodKey, inputs, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Trace steps with an address and a result.</summary>
    private async Task WriteStepsAsync(
        long calculationRunId,
        int periodKey,
        List<(CalculationOutput Output, CalculationTraceStep Step)> steps,
        CancellationToken ct)
    {
        var nextId = await ReserveStepIdRangeAsync(periodKey, steps.Count, ct).ConfigureAwait(false);
        var results = PendingResults(calculationRunId);

        // ✎ D-565 (PERF-03): in the writer's transaction - ONE bulk write instead of EF MERGE batches (Land stand:
        // ~715 server round trips per run). The same rows, Ids, address and binding to the result; TraceJson is compressed.
        if (UseStepBulk(steps.Count))
        {
            await BulkInsertStepsAsync(calculationRunId, periodKey, steps, nextId, results, ct).ConfigureAwait(false);
            return;
        }

        foreach (var (output, step) in steps)
        {
            var entity = new CalculationStep(calculationRunId, periodKey, step.StepOrder, step.StepCode);
            typeof(Domain.Abstractions.Entity<long>)
                .GetProperty(nameof(Domain.Abstractions.Entity<long>.Id))!
                .SetValue(entity, nextId++);

            // ⛔ HSE301 A3b (D-5): the step address is document, row and substance, as in its
            // result. Without it a trace could be found only by run, i.e. not at all from a cell.
            entity.SetAddress(output.DocumentId, output.SourceRowKey, step.SubstanceEntryId);
            entity.SetTable(output.TableInstanceId);

            // Into the column goes `TraceJson` v1 (§7.2) when the module supplied it; otherwise the bare error
            // code, as before the step.
            entity.Describe(
                step.Expression, step.Value, step.Detail ?? step.TraceJson, ResultIdOf(results, output, step), step.Masked);
            db.CalculationSteps.Add(entity);
        }
    }

    /// <summary>
    /// Row inputs are <c>calc.CalculationInput</c>: "from which numbers this number came"
    /// (HSE301 A3b, FR-9.13, defect D-5).
    /// </summary>
    /// <remarks>
    /// ⛔ Before the step the table was only deleted (<c>DocumentDeletionStore</c>), and written nowhere:
    /// a recalculation a year later would give a different number with no way to find out why.
    /// The value is in the SOURCE unit, as the formula saw it (FR-16.10).
    /// <para>
    /// ⚠ The formula read the <c>Lookup</c> argument of a <c>Strict</c> version as the record id
    /// (<c>EntryId</c>, D-161) - so the input stores the id too: this is what the current
    /// cell will be compared against (§7.3, "changed after calculation").
    /// </para>
    /// </remarks>
    private async Task WriteInputsAsync(
        long calculationRunId,
        int periodKey,
        List<(CalculationOutput Output, CalculationArgument Argument)> inputs,
        CancellationToken ct)
    {
        var nextId = await ReserveInputIdRangeAsync(inputs.Count, ct).ConfigureAwait(false);

        foreach (var (output, argument) in inputs)
        {
            var row = new CalculationInputRow(
                calculationRunId, periodKey, output.DocumentId, output.SourceRowKey, argument.ArgumentCode);
            typeof(Domain.Abstractions.Entity<long>)
                .GetProperty(nameof(Domain.Abstractions.Entity<long>.Id))!
                .SetValue(row, nextId++);

            // ⚠ The column is nvarchar(400). A longer text is truncated here rather than crashing
            // SaveChanges: the same change set holds the run results, and an explanatory input
            // has no right to take them down with it.
            var text = argument.ValueString is { Length: > MaxInputText } full
                ? full[..MaxInputText]
                : argument.ValueString;

            row.SetValue(argument.Value ?? argument.EntryId, text, argument.UnitId);
            row.SetTable(output.TableInstanceId);
            db.CalculationInputs.Add(row);
        }
    }

    /// <summary>Length of <c>calc.CalculationInput.ValueString</c>.</summary>
    private const int MaxInputText = 400;

    /// <summary>
    /// Reserves a contiguous range of input identifiers and returns the first.
    /// </summary>
    /// <remarks>
    /// The same shared <c>calc.CalculationResultSeq</c> as for the steps, and for the same
    /// reason: batch branches write in parallel, each with its own context, and the table has no
    /// sequence of its own (a new one is a migration). The key is
    /// <c>(PeriodKey, Id)</c> in its own table, an intersection of values with other tables breaks
    /// nothing. There are no old Ids from <c>MAX+1</c> here: before step A3b nobody wrote the table.
    /// </remarks>
    private async Task<long> ReserveInputIdRangeAsync(int count, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

        // A reserve for a provider without sequences - as in ReserveResultIdRangeAsync.
        if (!db.Database.IsSqlServer())
        {
            var last = await db.CalculationInputs
                .AsNoTracking()
                .Select(i => (long?)i.Id)
                .MaxAsync(ct)
                .ConfigureAwait(false);

            return (last ?? 0) + 1;
        }

        return await SequenceRangeAsync(count, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Run results that <see cref="WriteResultsAsync"/> has already put into this context:
    /// result key → its Id.
    /// </summary>
    /// <remarks>
    /// ⛔ D-401: the key contains the table instance - RowKey is unique only within an instance, and without it a step
    /// would bind to a result of a FOREIGN table with the same key (TryAdd kept the first).
    /// <para/>
    /// ⚠ The result Id is known BEFORE <c>SaveChanges</c> - the sequence reserves it - so
    /// a step is bound in the same change set, without re-reading the database.
    /// <c>CalculationOutputWriter</c> calls the result write before the trace precisely for this.
    /// </remarks>
    private Dictionary<(long, long?, string?, int, string, long?), long> PendingResults(long calculationRunId)
    {
        var found = new Dictionary<(long, long?, string?, int, string, long?), long>();

        foreach (var entry in db.ChangeTracker.Entries<CalculationResult>())
        {
            var result = entry.Entity;
            if (result.CalculationRunId == calculationRunId)
            {
                found.TryAdd(
                    (result.DocumentId ?? 0, result.TableInstanceId, result.SourceRowKey, result.MethodologyVersionId,
                     result.OutputCode.ToUpperInvariant(), result.SubstanceEntryId),
                    result.Id);
            }
        }

        // B85: results that went through SqlBulkCopy do not live in the tracker - their Ids are held by the last bulk write.
        if (bulkPending is { RunId: var bulkRunId, Ids: var bulkIds } && bulkRunId == calculationRunId)
        {
            foreach (var (key, id) in bulkIds)
            {
                found.TryAdd(key, id);
            }
        }

        return found;
    }

    /// <summary>The result produced by the step: the same row, code and substance.</summary>
    /// <remarks>
    /// The step does not carry the methodology version - it comes from the row value with the same code and
    /// substance. A step without such a value (an invisible intermediate formula, an output that was not
    /// computed) has no result, and <c>ResultId</c> stays <c>null</c>.
    /// </remarks>
    private static long? ResultIdOf(
        Dictionary<(long, long?, string?, int, string, long?), long> results,
        CalculationOutput output,
        CalculationTraceStep step)
    {
        var value = output.Values.FirstOrDefault(v =>
            string.Equals(v.OutputCode, step.StepCode, StringComparison.OrdinalIgnoreCase)
            && v.SubstanceEntryId == step.SubstanceEntryId);

        return value is not null
               && results.TryGetValue(
                   (output.DocumentId, output.TableInstanceId, output.SourceRowKey, value.MethodologyVersionId,
                    value.OutputCode.ToUpperInvariant(), value.SubstanceEntryId),
                   out var id)
            ? id
            : null;
    }

    /// <summary>State of a run that is still calculating (a string, as in the DDL).</summary>
    private const string RunningStatus = "Running";

    /// <summary>What the switch reads of the run under the lock.</summary>
    /// <param name="Status">State of the run.</param>
    /// <param name="PeriodKey">Its month.</param>
    /// <param name="GoneTables">I24: tables its numbers belong to and which are no more: a copy of a sheet was deleted meanwhile.</param>
    private sealed record StoredRun(string Status, int? PeriodKey, int GoneTables);

    /// <summary>How many displaced run keys in one switch UPDATE (the SQL Server parameter ceiling is 2100).</summary>
    private const int SupersedeChunkSize = 1_000;

    /// <inheritdoc />
    public async Task<IReadOnlyList<SupersededRun>> SwitchCurrentRunAsync(
        long calculationRunId, string modulesProfileJson, CancellationToken ct)
    {
        var run = await db.CalculationRuns
            .FirstOrDefaultAsync(r => r.Id == calculationRunId, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Run {calculationRunId} does not exist.");

        // ⛔ D-560: the status comes FROM THE DATABASE and under UPDLOCK until the switch commit. A tracked task instance may remember
        // `Running`, while `AbandonedWorkSweeper` has already closed the run as `Failed` (a live long run), and the cleanup could
        // remove its rows. Such a run does not become current: a refusal, the previous one stays current. The row lock
        // also holds off the sweeper's counter `UPDATE … SET Status = 'Failed'` until our commit - the check is atomic.
        //
        // I24: the same command asks for the tables of a run of one document that are gone (project runs are not made any more). The row of a
        // copy is read with a shared lock until the commit: a deletion of the copy that is still open is waited for, one that comes later waits
        // (DocumentSheetCopyStore). The copies are gone through in the order of their ids (TOP keeps the order, the forced seek asks one after the
        // other), as the deletion does, or each side could hold a copy the other waits for. CopyOfId is asked for and not only the row:
        // the foreign key would let the server leave the join out.
        var (ofDocument, inMonth) = (run.DocumentId ?? 0L, run.PeriodKey ?? 0);
        var stored = await db.Database
            .SqlQuery<StoredRun>(
                $"""
                SELECT ru.Status, ru.PeriodKey,
                       (SELECT COUNT(*)
                          FROM (SELECT TOP (2147483647) ti.Id AS Found, ti.SheetCopyId
                                  FROM (SELECT DISTINCT cr.TableInstanceId AS Id FROM calc.CalculationResult AS cr
                                         WHERE cr.PeriodKey = {inMonth} AND cr.DocumentId = {ofDocument} AND cr.CalculationRunId = {calculationRunId}
                                           AND cr.TableInstanceId IS NOT NULL) AS t
                                  LEFT JOIN doc.TableInstance AS ti WITH (FORCESEEK (PK_TableInstance (PeriodKey, Id)))
                                         ON ti.PeriodKey = {inMonth} AND ti.Id = t.Id
                                 ORDER BY ti.SheetCopyId) AS own
                          LEFT JOIN doc.DocumentSheet AS ds WITH (REPEATABLEREAD, ROWLOCK, FORCESEEK (PK_DocumentSheet (Id))) ON ds.Id = own.SheetCopyId
                         WHERE own.Found IS NULL OR (own.SheetCopyId IS NOT NULL AND ds.CopyOfId IS NULL)) AS GoneTables
                  FROM calc.CalculationRun AS ru WITH (UPDLOCK, ROWLOCK) WHERE ru.Id = {calculationRunId}
                """)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var storedStatus = stored?.Status;
        // Re-switching an already current run is idempotent (nothing is brought back from non-existence); the rest is a refusal.
        if (!string.Equals(storedStatus, RunningStatus, StringComparison.Ordinal)
            && !string.Equals(storedStatus, CalculationRun.CurrentStatus, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Run {calculationRunId} is no longer running (state '{storedStatus ?? "none"}'): it was closed as abandoned "
                + "or removed. It will not become current; the previous result stays current.");
        }

        // The numbers of the run lie in the month it had when they were written (WrittenRunAsync); nothing in the product moves a run.
        var writtenPeriod = _writtenRun?.Id == calculationRunId ? _writtenRun.PeriodKey : run.PeriodKey;
        if (stored!.PeriodKey != writtenPeriod || stored.PeriodKey != run.PeriodKey)
        {
            throw new InvalidOperationException(
                $"Run {calculationRunId} was written for month {writtenPeriod?.ToString(CultureInfo.InvariantCulture) ?? "none"} and now belongs "
                + $"to {stored.PeriodKey?.ToString(CultureInfo.InvariantCulture) ?? "none"}. It will not become current; the previous result stays current.");
        }

        // A new current run changes the "staleness of results" (the counter cache is reset after the commit).
        //
        // ⛔ R2-04 / Z5-02 (AN-108): ONLY its own period. The staleness of period P is computed from runs of THE SAME period
        // (`StaleResultsQuery`: `r0.PeriodKey = P`), while `Invalidate(db)` without a period raised the GLOBAL epoch - the counter
        // cache of ALL periods and projects was reset after every finished recalculation. A run without a period
        // (a full one, `PeriodKey = null`) keeps the global bump: its effect on specific periods is not known.
        //
        // AN-155b: for a known period - `InvalidateRunSwitch`: the counter cache is reset as before, and the staleness map
        // (`StaleResultsMapCache`) sees the change in the set of current runs and heals only the documents of those runs.
        if (run.PeriodKey is { } periodKey)
        {
            staleEpoch?.InvalidateRunSwitch(db, periodKey);
        }
        else
        {
            staleEpoch?.Invalidate(db, null);
        }

        // ⚠ Both halves are in one transaction (FR-9.11; it is opened by
        // `RunCalculationHandler.CompleteAsync`). Between un-currenting the old run and
        // making the new one current there is a state in which the number of current runs is zero
        // or two; a report built at that moment has no correct answer.
        //
        // ⛔ This alone is NOT ENOUGH, and the previous version was wrong exactly here:
        // "one transaction" protects only against a half-applied switch
        // INSIDE a single call. The selection below sees the SNAPSHOT read at the
        // start of this transaction, so two simultaneous calls for the same
        // project and period do not see each other, neither un-currents anyone,
        // and both commit. The invariant is held by the DATABASE
        // (`UX_CalculationRun_Current`): the loser of the race fails on the
        // unique index instead of silently adding a second
        // current run, from which `ReadCurrentAsync` would assemble every number of the
        // document twice.
        var previousQuery = db.CalculationRuns
            .Where(r => r.ProjectId == run.ProjectId
                        && r.PeriodKey == run.PeriodKey
                        && r.Id != calculationRunId
                        && r.Status == CalculationRun.CurrentStatus);

        // ⛔ "CalculationRun hides the results of neighbouring documents" (the third
        // wave of UX-PASS R4). A run of ONE document (`run.DocumentId`
        // is set) un-currents ONLY runs of THE SAME document -
        // not a whole-project run and not runs of other documents: it
        // recalculated only its own document, so the currency of others
        // stays valid. A run of the WHOLE project (`run.DocumentId == null`)
        // still un-currents ALL runs of the scope, as before -
        // it recalculates every document of the project anew, so everything previous (both
        // project and document runs) became stale together.
        if (run.DocumentId is { } documentId)
        {
            previousQuery = previousQuery.Where(r => r.DocumentId == documentId);
        }

        // ⛔ An OLDER run does not override a NEWER one (debt P4). "Newer" is the larger
        // `Id`: the database issues it when the run is created, it is unique and monotonic,
        // while `StartedAt` of two runs may coincide. A run that started earlier
        // computed from older inputs; making it current after a newer one
        // would quietly bring the old numbers back. Hence a refusal with the state
        // `Superseded` and an envelope reason, not a database exception: before that
        // a `DbUpdateException` on `UX_CalculationRun_Current` was thrown here (EF sends UPDATE
        // in ascending key order: "own → Current" before "newer → Superseded"),
        // and the task marked all its runs `Failed`. The scope of the refusal is
        // runs of THE SAME axis (the same `DocumentId`, including both `null`):
        // a newer document run does not cancel an older project run, which
        // also computes other documents (`RunCalculationOutOfOrderCompletionTests`).
        var newer = await previousQuery
            .Where(r => r.Id > calculationRunId && r.DocumentId == run.DocumentId)
            .OrderByDescending(r => r.Id)
            .Select(r => (long?)r.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (newer is { } newerRunId)
        {
            run.Complete(
                CalculationRun.SupersededStatus,
                clock.UtcNow,
                modulesProfileJson,
                errorMessage: JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                    SupersededByNewerKey,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["runId"] = newerRunId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    })));

            // Q-17: the refused run itself became non-current - its rows are subject to cleanup too.
            return [new SupersededRun(run.Id, run.PeriodKey ?? 0, run.DocumentId)];
        }

        if (await ComparisonOfAsync(calculationRunId, ct).ConfigureAwait(false) is { PresentRunId: { } presentRunId } comparison)
        {
            if (comparison.PresentStays)
            {
                await ConfirmPresentAsync(run, presentRunId, modulesProfileJson, ct).ConfigureAwait(false);
                return [];
            }

            // Without this the numbers that were not written would go with the present run.
            if (comparison is { Settled: false, Rows: { KeepsAny: true } })
            {
                throw new InvalidOperationException(
                    $"Run {calculationRunId} left out rows that run {presentRunId} holds, and they were not copied. It will not become current; "
                    + "the previous result stays current.");
            }
        }

        // I24: the copy of a sheet was deleted after this run had read it. While the previous run is still current: what was taken over from it
        // for an approved sheet is there as well and stays, whereas the deletion took the numbers of the copy from every run.
        if (stored.GoneTables > 0)
        {
            await db.Database.ExecuteSqlAsync(
                    $"""
                     DELETE cr FROM calc.CalculationResult AS cr
                      WHERE cr.PeriodKey = {inMonth} AND cr.DocumentId = {ofDocument} AND cr.CalculationRunId = {calculationRunId}
                        AND cr.TableInstanceId IS NOT NULL
                        AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS ti WHERE ti.PeriodKey = {inMonth} AND ti.Id = cr.TableInstanceId)
                        AND NOT EXISTS (SELECT 1 FROM arc.TableInstance AS ta WHERE ta.PeriodKey = {inMonth} AND ta.Id = cr.TableInstanceId)
                        AND NOT EXISTS (SELECT 1 FROM calc.CalculationResult AS kept
                                          JOIN calc.CalculationRun AS present ON present.Id = kept.CalculationRunId AND present.Status = N'Current'
                                         WHERE kept.PeriodKey = {inMonth} AND kept.DocumentId = {ofDocument}
                                           AND kept.CalculationRunId <> {calculationRunId} AND kept.TableInstanceId = cr.TableInstanceId);
                     """,
                    ct)
                .ConfigureAwait(false);
        }

        // Q-17: which runs this call un-currents - for cleaning up their rows AFTER the commit.
        var superseded = await previousQuery
            .Where(r => r.Id < calculationRunId)
            .Select(r => new SupersededRun(r.Id, r.PeriodKey ?? 0, r.DocumentId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ⛔ The order is EXPLICIT: first un-current the older ones - with a separate
        // UPDATE executed immediately (in the caller's transaction,
        // `RunCalculationHandler.CompleteAsync`) - and only then make our own
        // run current with the next `SaveChanges`. Before that both halves went
        // in one `SaveChanges`, and correctness rested on the accidental order of
        // UPDATE by key. OLDER only (`Id <` its own): newer runs of another
        // axis (document ones - for a project run) stay current, because they
        // compute their document later.
        //
        // ⛔ Fan-out 21.11 (deadlock 1205 of two documents of one project and period): UPDATE - ONLY by the keys of the runs
        // just selected (`superseded`), not by the scope predicate. The UPDATE target under RCSI is read with LOCKS (U on each
        // viewed row, not a version), and the plan of the scope predicate (a PK scan or a project seek with a `DocumentId`
        // lookup by key) also walks the rows of OTHER documents: a run of document B that B holds with a U lock of the status
        // check above (D-560), or an old current run of B that B has just taken with the X lock of this same UPDATE. B does the
        // same with the rows of A - a cycle, a 1205 victim (system_health 21.11: both processes are this UPDATE, both wait for U on
        // `PK_CalculationRun` keys owned by the other; the task - "Database stalled … deferred"). Which plan is used is decided by the
        // optimizer from the table size - hence "fails only in the full run". A seek by `Id` touches only its own
        // older current rows; the rest of the predicate stays and is checked already under the lock (a row that another call
        // displaced meanwhile is not touched). Empty - no UPDATE is needed at all (the first run of a document and period).
        // Test: `CalculationRunSwitchLockScopeTests`.
        foreach (var chunk in superseded.Select(s => s.RunId).Chunk(SupersedeChunkSize))
        {
            await previousQuery
                .Where(r => chunk.Contains(r.Id))
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(r => r.Status, CalculationRun.SupersededStatus), ct)
                .ConfigureAwait(false);
        }

        // integ-data-integrity-invariants G2: a PROJECT run (DocumentId NULL) keeps calculating a document that was deleted
        // meanwhile - document deletion removes the rows it can see and only the document's own runs, so rows this run wrote
        // after it would become current numbers of a document that no longer exists. They go in the same transaction as the
        // switch. Seek on IX_CalculationResult_Run (PeriodKey, CalculationRunId); rows are written to `PeriodKey ?? 0`.
        //
        // Race (L review): under RCSI a plain NOT EXISTS sees the COMMITTED document while a deletion transaction is still
        // open, so a run switching between that deletion's result delete and its commit kept the rows it wrote meanwhile.
        // Hence the document rows are locked first (UPDLOCK, HOLDLOCK - the deletion holds UPDLOCK on its document from
        // its start, DocumentDeletionStore.DeleteAsync), and only then are result rows touched: a statement that U-locks a
        // result row and then waits for the document would deadlock with the deletion's own result DELETE. Documents are
        // locked in Id order (OPENJSON keeps array order, LOOP JOIN + FORCE ORDER) so two project switches never cross.
        if (run.DocumentId is null && run.ProjectId is not null)
        {
            var key = run.PeriodKey ?? 0;
            var documentIds = await db.CalculationResults.AsNoTracking()
                .Where(r => r.PeriodKey == key && r.CalculationRunId == calculationRunId && r.DocumentId != null)
                .Select(r => r.DocumentId!.Value)
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (documentIds.Count > 0)
            {
                documentIds.Sort();
                var ids = System.Text.Json.JsonSerializer.Serialize(documentIds);
                await db.Database.ExecuteSqlAsync(
                        $"""
                         DECLARE @locked int;
                         SELECT @locked = COUNT(d.Id)
                           FROM OPENJSON({ids}) WITH (Id bigint '$') AS j
                           INNER LOOP JOIN doc.Document AS d WITH (UPDLOCK, HOLDLOCK, ROWLOCK) ON d.Id = j.Id
                         OPTION (FORCE ORDER);
                         """,
                        ct)
                    .ConfigureAwait(false);
                await db.Database.ExecuteSqlAsync(
                        $"""
                         DELETE cr FROM calc.CalculationResult AS cr
                          WHERE cr.PeriodKey = {key} AND cr.CalculationRunId = {calculationRunId} AND cr.DocumentId IS NOT NULL
                            AND NOT EXISTS (SELECT 1 FROM doc.Document AS d WITH (UPDLOCK, HOLDLOCK) WHERE d.Id = cr.DocumentId)
                         """,
                        ct)
                    .ConfigureAwait(false);
            }
        }

        run.Complete(CalculationRun.CurrentStatus, clock.UtcNow, modulesProfileJson, errorMessage: null);
        run.MakeCurrent();
        return superseded;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Outside the caller's transaction and AFTER its commit (see the port). No error is thrown: the switch is already correct,
    /// the rest will be eaten by <c>SupersededResultsSweepJob</c>. Cancellation propagates up.
    /// </remarks>
    public async Task<int> PurgeSupersededRunsAsync(IReadOnlyList<SupersededRun> runs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (!purge.Enabled || runs.Count == 0)
        {
            return 0;
        }

        try
        {
            var purger = new SupersededResultsPurger(
                db, purge, clock, logger ?? NullLogger<CalculationResultStore>.Instance);
            return await purger.PurgeRunsAsync(runs, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPurgeFailed(logger ?? NullLogger<CalculationResultStore>.Instance, ex, runs.Count);
            return 0;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Прибирання результатів неактуальних прогонів ({Runs} прогонів) не вдалося; прогін актуальний, "
            + "решту доїсть нічна задача SupersededResultsSweepJob.")]
    private static partial void LogPurgeFailed(ILogger logger, Exception exception, int runs);

    /// <inheritdoc />
    public async Task<int> CarryOverResultsAsync(
        long calculationRunId, long documentId, IReadOnlyCollection<int> methodologyIds, CancellationToken ct,
        IReadOnlyCollection<long>? tableInstanceIds = null)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        if (methodologyIds.Count == 0)
        {
            return 0;
        }

        // ⚠ A TRACKED query: below, the run's `InputsAsOfUtc` is lowered (N2-03), and the caller saves it with one
        // `SaveChanges` together with the carry-over rows and the currency switch (`SwitchCurrentRunAsync` reads
        // the same tracked instance).
        var run = await db.CalculationRuns
            .FirstOrDefaultAsync(r => r.Id == calculationRunId, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Run {calculationRunId} does not exist.");

        var periodKey = run.PeriodKey ?? 0;
        var methodologies = methodologyIds.ToList();

        var versionIds = await db.MethodologyVersions
            .AsNoTracking()
            .Where(v => methodologies.Contains(v.MethodologyId))
            .Select(v => v.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (versionIds.Count == 0)
        {
            return 0;
        }

        // ⚠ The same "what is current now" selection as in ReadCurrentAsync (document run preferred
        // over project run); the new run itself is not current yet, so it is not in the selection.
        // ⛔ R5-Q1-02: identifiers of the current runs separately, then a seek for each
        // (`IX_CalculationResult_DocRun`), not a lookup per result of all past runs.
        var currentRunIds = await LockCurrentSourceRunsAsync(documentId, periodKey, calculationRunId, ct)
            .ConfigureAwait(false);
        if (currentRunIds.Count == 0)
        {
            return 0;
        }

        var sourceQuery = db.CalculationResults
            .AsNoTracking()
            .Where(r => r.PeriodKey == periodKey
                        && r.DocumentId == documentId
                        && currentRunIds.Contains(r.CalculationRunId)
                        && versionIds.Contains(r.MethodologyVersionId));

        // ✎ D-557: shared methodology - only results of approved instances are carried over; those without an instance by the key of the row.
        var instanceIds = tableInstanceIds?.Distinct().ToList() ?? [];
        SqlParameter[] WithoutInstance() => WithoutInstanceSource(periodKey, documentId, currentRunIds, versionIds, instanceIds);
        var ofRows = 0;
        int ofInstances;
        if (tableInstanceIds is null)
        {
            ofInstances = await sourceQuery.CountAsync(ct).ConfigureAwait(false);
        }
        else
        {
            var found = await sourceQuery
                .Where(r => r.TableInstanceId == null || instanceIds.Contains(r.TableInstanceId.Value))
                .GroupBy(r => r.TableInstanceId == null)
                .Select(g => new { WithoutInstance = g.Key, Rows = g.Count() })
                .ToDictionaryAsync(g => g.WithoutInstance, g => g.Rows, ct)
                .ConfigureAwait(false);
            ofInstances = found.GetValueOrDefault(false);
            ofRows = found.ContainsKey(true) ? await CountWithoutInstanceAsync(WithoutInstance, ct).ConfigureAwait(false) : 0;
            sourceQuery = ofRows > 0
                ? sourceQuery.Where(r => r.TableInstanceId == null || instanceIds.Contains(r.TableInstanceId.Value))
                : sourceQuery.Where(r => r.TableInstanceId != null && instanceIds.Contains(r.TableInstanceId.Value));
        }

        // ⛔ N2-04: above the ceiling - a refusal, not a silent truncation. Earlier `Take(MaxResults)` lost the tail:
        // the run became current, and part of the numbers of carried-over sheets vanished from reading without any sign.
        // The refusal fails the run (`Failed`, the text of its own exception goes into `ErrorMessage`), while the previous
        // run stays current: the switch (`SwitchCurrentRunAsync`) comes after the carry-over.
        var total = ofInstances + ofRows;
        if (total > CarryOverMaxResults)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"Перенос результатів документа {documentId} за період {periodKey} перевищує стелю: {total} рядків, дозволено {CarryOverMaxResults}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.carryOverTooLarge",
                    ["documentId"] = documentId,
                    ["periodKey"] = periodKey,
                    ["count"] = total,
                    ["max"] = CarryOverMaxResults,
                });
        }

        if (total == 0)
        {
            return 0;
        }

        // ⛔ N2-03 / stale-for-B (D-324): carried-over numbers stay on the data of the source run, so the input moment
        // of the new run cannot be later than the input moment of the source - otherwise a registry edit between them
        // would clear the staleness marker. `COALESCE(InputsAsOfUtc, StartedAt)` of the SOURCE is taken (not just
        // its StartedAt): a chain of carry-overs A → B → C does not lose the oldest moment.
        var sourceRunIds = await sourceQuery.Select(r => r.CalculationRunId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var sourceRuns = await db.CalculationRuns
            .AsNoTracking()
            .Where(r => sourceRunIds.Contains(r.Id))
            .Select(r => new { r.StartedAt, r.InputsAsOfUtc })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var sourceRun in sourceRuns)
        {
            run.LimitInputsAsOf(sourceRun.InputsAsOfUtc ?? sourceRun.StartedAt);
        }

        var nextId = await ReserveResultIdRangeAsync(total, ct).ConfigureAwait(false);

        // ✎ CALC-ENGINE-PERF 18.12 (step 2, audit #9): the copy is ONE INSERT … SELECT on the server in the completion transaction, not
        // per-row EF inserts (up to 50 thousand rows with reflection on each Id) under the run X lock. Ids are the same
        // reserved range in the order of the source Id; the selection is the same as the count above (runs are locked with UPDLOCK).
        // `LOOP JOIN`: FK checks (run, version, unit) are key seeks, without scanning foreign rows under locks.
        var runs = JsonSerializer.Serialize(currentRunIds);
        var versions = JsonSerializer.Serialize(versionIds);
        var allInstances = tableInstanceIds is null ? 1 : 0;
        var instances = JsonSerializer.Serialize(instanceIds);
        var copied = await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO calc.CalculationResult
                       (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, CalcSubjectId, SourceRowKey, OutputCode,
                        Value, UnitId, SubstanceEntryId, Kind, TableInstanceId)
                SELECT {periodKey}, {nextId} - 1 + ROW_NUMBER() OVER (ORDER BY r.Id), {calculationRunId}, r.MethodologyVersionId,
                       r.DocumentId, NULL, r.SourceRowKey, r.OutputCode, r.Value, r.UnitId, r.SubstanceEntryId, r.Kind, r.TableInstanceId
                FROM   calc.CalculationResult AS r
                WHERE  r.PeriodKey = {periodKey} AND r.DocumentId = {documentId}
                  AND  r.CalculationRunId IN (SELECT CAST(o.[value] AS bigint) FROM OPENJSON({runs}) AS o)
                  AND  r.MethodologyVersionId IN (SELECT CAST(v.[value] AS int) FROM OPENJSON({versions}) AS v)
                  AND  ({allInstances} = 1
                        OR r.TableInstanceId IN (SELECT CAST(t.[value] AS bigint) FROM OPENJSON({instances}) AS t))
                OPTION (LOOP JOIN);
                """,
                ct)
            .ConfigureAwait(false);

        // A failure here fails the switch with everything it has written.
        return ofRows == 0
            ? copied
            : copied + await CopyWithoutInstanceAsync(WithoutInstance, calculationRunId, nextId + ofInstances, ct).ConfigureAwait(false);
    }

    /// <summary>How many times to repeat the selection and locking of the source runs if currency changed between them.</summary>
    private const int SourceLockAttempts = 5;

    /// <summary>
    /// Q-17: the current source runs of the carry-over are LOCKED (<c>UPDLOCK</c>) until the caller's transaction commits.
    /// </summary>
    /// <remarks>
    /// ⛔ Without this, the switch of a parallel run could un-current the source and (after the commit) remove its
    /// rows between the count and the load: an incomplete set would be carried into the new run - a silent loss of numbers.
    /// The lock on the <c>calc.CalculationRun</c> row holds off a foreign <c>UPDATE Status</c> (the switch) until our commit; and
    /// the cleanup runs only after the commit of that switch. After locking, the selection is repeated: if currency
    /// managed to change BEFORE the lock (and the cleanup could already have run), we take the new set and lock it.
    /// Outside a transaction (a direct call in a test) the lock is released at once - there is no guarantee, only a check.
    /// </remarks>
    private async Task<List<long>> LockCurrentSourceRunsAsync(
        long documentId, int periodKey, long excludeRunId, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= SourceLockAttempts; attempt++)
        {
            var runIds = await CurrentRunIdsAsync(documentId, periodKey, excludeRunId, ct).ConfigureAwait(false);
            if (runIds.Count == 0)
            {
                return runIds;
            }

            // One by one and in ascending Id: the single lock acquisition order for all carry-overs (fewer deadlocks).
            foreach (var runId in runIds.Order())
            {
                await db.Database
                    .ExecuteSqlAsync(
                        $"SELECT Id FROM calc.CalculationRun WITH (UPDLOCK, ROWLOCK) WHERE Id = {runId}",
                        ct)
                    .ConfigureAwait(false);
            }

            var after = await CurrentRunIdsAsync(documentId, periodKey, excludeRunId, ct).ConfigureAwait(false);
            if (runIds.Order().SequenceEqual(after.Order()))
            {
                return runIds;
            }
        }

        throw new InvalidOperationException(
            $"Current runs of document {documentId} for period {periodKey} change faster than they can be "
            + "locked for transfer; the run will end with an error, the previous one stays current.");
    }

    /// <summary>Ceiling of results carried over (<c>CarryOver</c>) per document and period; above it - a refusal.</summary>
    /// <remarks>As many rows as outputs × substances × table rows; tens of thousands is a sign of a wrong binding.</remarks>
    public const int CarryOverMaxResults = 50_000;

    /// <summary>Reason catalog key: the run did not become current because a newer one is already current.</summary>
    public const string SupersededByNewerKey = "jobs.calculationRunSupersededByNewer";

    /// <summary>Ceiling of the results selection per document and period; above it - a refusal (D2-05).</summary>
    /// <remarks>
    /// As many rows as outputs × substances × table rows; tens
    /// of thousands is already a sign that the binding was put on the wrong table.
    /// </remarks>
    public const int MaxResults = 50_000;

    /// <summary>Ceiling of reading the current results of a document-period: <see cref="MaxResults"/>; a test lowers it via <c>readCeiling</c> so as not to pour 50 thousand rows into the shared test database.</summary>
    private int Ceiling => readCeiling ?? MaxResults;

    /// <summary>
    /// How many rows a narrowed read may take: the ceiling is of ONE table and month, and a file reads all its tables at once. A ceiling
    /// for them together would refuse a file whose every table opens in the grid.
    /// </summary>
    /// <param name="ceiling">Ceiling of one table.</param>
    /// <param name="filter">What is read; <c>null</c> - the whole document, one ceiling.</param>
    internal static int LimitOf(int ceiling, CurrentResultFilter? filter)
        => (int)Math.Min(int.MaxValue - 1L, (long)ceiling * Math.Max(1, filter?.TableInstanceIds.Distinct().Count() ?? 1));

    /// <summary>Whether some table has more results than the ceiling; a result without an instance counts for every table.</summary>
    /// <param name="ceiling">Ceiling of one table.</param>
    /// <param name="counts">Results by instance; one instance may repeat.</param>
    /// <remarks>
    /// No table above it - no more than <see cref="LimitOf"/> rows together, so a read cut at that limit always has a table above it.
    /// </remarks>
    internal static bool AnyTableOver(int ceiling, IEnumerable<(long? TableInstanceId, long Count)> counts)
    {
        var shared = 0L;
        var own = new Dictionary<long, long>();
        foreach (var (instance, count) in counts)
        {
            if (instance is { } id)
            {
                own[id] = own.GetValueOrDefault(id) + count;
            }
            else
            {
                shared += count;
            }
        }

        return shared + own.Values.DefaultIfEmpty(0L).Max() > ceiling;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ A run is picked by <c>Status = Current</c>, not by the maximum
    /// <c>Id</c>. A run that failed leaves part of its rows behind, and "the last
    /// by time" would show a mixture: half the numbers from the new methodology version,
    /// half from the old one, and no sign on the screen.
    ///
    /// ⚠ Current runs are taken by a SEPARATE query (<see cref="CurrentRunIdsAsync"/>),
    /// and results by their identifiers: there may be several runs per period
    /// (each document is recalculated separately), so "the current run
    /// of the period" is not a single number. Before that there was an <c>EXISTS</c> per row here, and
    /// it paid a key lookup for every result of every past run (R5-Q1-02).
    /// Between the two queries a run may change currency - then the
    /// FULL results of the previous run are read (results are not deleted), not a mixture.
    ///
    /// ⛔ A DOCUMENT run is preferred over a PROJECT run (the third wave of UX-PASS R4,
    /// "CalculationRun hides the results of neighbouring documents"): since
    /// <c>CalculationRun.DocumentId</c> distinguishes the run scope,
    /// <c>SwitchCurrentRunAsync</c> of a document run does NOT un-current
    /// the whole-project run (which also computes OTHER documents,
    /// whose currency must not be cleared) - so both may be
    /// <c>Current</c> AT THE SAME TIME for the same document. Without the preference below
    /// the document results would be read from TWO runs together - the same
    /// doubling that <c>UX_CalculationRun_Current</c> protects against. When the
    /// document has its OWN current run, we read ONLY from it; otherwise
    /// from the current whole-project run, as before (a document that
    /// never had its own run is the typical and today's case).
    ///
    /// ⛔ D2-05: above <see cref="MaxResults"/> - a REFUSAL (<c>ECR-CALC-0422</c>
    /// <c>resultsTooLarge</c>), not a silent truncation. Before that <c>Take(MaxResults)</c>
    /// returned the first 50 000 by <c>SourceRowKey</c>: the tail of rows vanished from the grid
    /// (<c>CalculatedCellOverlay</c>), the Excel export and the results page, and the sums
    /// by output code became understated - without any sign. Symmetric to
    /// the carry-over (N2-04, <see cref="CarryOverMaxResults"/>). <c>Take(MaxResults + 1)</c> is
    /// the cheapest way to know that there are MORE rows than the ceiling, not exactly that many.
    /// </remarks>
    /// <exception cref="BusinessRuleException">The document has more results for the period than <see cref="MaxResults"/>.</exception>
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentAsync(
        long documentId, int periodKey, CancellationToken ct)
        => ReadCurrentCoreAsync(documentId, periodKey, filter: null, ct);

    /// <inheritdoc />
    /// <remarks>
    /// Q-17: the same query as <see cref="ReadCurrentAsync"/>, with three extra predicates (instance, output
    /// code, methodology version) on the covering index <c>IX_CalculationResult_DocRun</c> - they only cut
    /// rows, the seek key (<c>PeriodKey</c>, <c>DocumentId</c>, <c>CalculationRunId</c>) is the same. The output code
    /// is compared by the database CI collation (<c>Latin1_General_100_CI_AS_SC</c>), like <c>ToUpperInvariant</c> in the overlay;
    /// the overlay still repeats the exact condition in memory.
    /// </remarks>
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentMatchingAsync(
        long documentId, int periodKey, CurrentResultFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return ReadCurrentCoreAsync(documentId, periodKey, filter, ct);
    }

    private async Task<IReadOnlyList<CalculationResultRow>> ReadCurrentCoreAsync(
        long documentId, int periodKey, CurrentResultFilter? filter, CancellationToken ct)
    {
        // ⛔ R5-Q1-02: first the identifiers of the current runs (a handful), then a seek
        // `IX_CalculationResult_DocRun (PeriodKey, DocumentId, CalculationRunId)` for each.
        // Before that `EXISTS` over the run did a key lookup for EVERY result of the document-period across ALL
        // past (Superseded) runs: `IX_CalculationResult_Lookup` does not contain `CalculationRunId`,
        // and there is no results retention (ZBR-1) - the cost of a slice GET grew with every recalculation.
        if (filter is not null && (filter.OutputCodes.Count == 0 || filter.MethodologyVersionIds.Count == 0))
        {
            return [];
        }

        // ⛔ Q-17 (cleanup of results of non-current runs): runs and rows are read by TWO queries, and between
        // them a switch + cleanup could leave the reader an empty or incomplete set (before, the rows of the old
        // run simply stayed). So the identifiers of the current runs are re-read AFTER the rows: they matched -
        // the rows are consistent with the same set; not - up to `ReadAttempts` more attempts with the new set. The last attempt
        // returns what was read as is (3 switches in a row within milliseconds is not a normal mode).
        List<long> runIds = [];
        List<ResultProjection> rows = [];
        for (var attempt = 1; attempt <= ReadAttempts; attempt++)
        {
            runIds = await CurrentRunIdsAsync(documentId, periodKey, excludeRunId: null, ct).ConfigureAwait(false);
            if (runIds.Count == 0)
            {
                return [];
            }

            rows = await ReadRowsAsync(documentId, periodKey, runIds, filter, ct).ConfigureAwait(false);

            var after = await CurrentRunIdsAsync(documentId, periodKey, excludeRunId: null, ct).ConfigureAwait(false);
            if (runIds.Order().SequenceEqual(after.Order()))
            {
                break;
            }
        }

        if (filter is null ? rows.Count > Ceiling : AnyTableOver(Ceiling, rows.Select(r => (r.TableInstanceId, 1L))))
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"Результатів документа {documentId} за період {periodKey} більше за {Ceiling}: показати їх частково означало б показати хибні суми.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.resultsTooLarge",
                    ["documentId"] = documentId,
                    ["periodKey"] = periodKey,
                    ["max"] = Ceiling,
                });
        }

        return rows.ConvertAll(r => new CalculationResultRow(
            r.MethodologyVersionId, r.SourceRowKey, r.OutputCode, r.Value, r.UnitId, r.SubstanceEntryId, r.TableInstanceId));
    }

    /// <summary>How many times to repeat reading the current results if the set of current runs changed during the read.</summary>
    private const int ReadAttempts = 3;

    private sealed record ResultProjection(
        long Id,
        int MethodologyVersionId,
        string? SourceRowKey,
        string OutputCode,
        decimal Value,
        int UnitId,
        long? SubstanceEntryId,
        long? TableInstanceId);

    private async Task<List<ResultProjection>> ReadRowsAsync(
        long documentId, int periodKey, List<long> runIds, CurrentResultFilter? filter, CancellationToken ct, int? take = null)
    {
        var query = db.CalculationResults
            .AsNoTracking()
            .Where(r => r.PeriodKey == periodKey
                        && r.DocumentId == documentId
                        && runIds.Contains(r.CalculationRunId));

        if (filter is not null)
        {
            var instanceIds = filter.TableInstanceIds.ToList();
            var outputs = filter.OutputCodes.ToList();
            var versions = filter.MethodologyVersionIds.ToList();
            query = query.Where(r => versions.Contains(r.MethodologyVersionId)
                                     && outputs.Contains(r.OutputCode)
                                     && (r.TableInstanceId == null || instanceIds.Contains(r.TableInstanceId.Value)));
        }

        return await query
            .OrderBy(r => r.SourceRowKey)
            .ThenBy(r => r.OutputCode)
            .ThenBy(r => r.TableInstanceId)
            .ThenBy(r => r.SubstanceEntryId)
            .Take(take ?? LimitOf(Ceiling, filter) + 1)
            .Select(r => new ResultProjection(
                r.Id,
                r.MethodologyVersionId,
                r.SourceRowKey,
                r.OutputCode,
                r.Value,
                r.UnitId,
                r.SubstanceEntryId,
                r.TableInstanceId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ One query per run without a "currency" check: the run has not become current yet (it is switched
    /// after all methodologies), and the reader is another methodology of this same run.
    /// </remarks>
    public async Task<IReadOnlyList<CalculationResultRow>> ReadRunAsync(
        long calculationRunId, long documentId, int periodKey, CurrentResultFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.OutputCodes.Count == 0 || filter.MethodologyVersionIds.Count == 0)
        {
            return [];
        }

        var rows = await ReadRowsAsync(documentId, periodKey, [calculationRunId], filter, ct).ConfigureAwait(false);

        // H20: what came out the same is not written; until the switch it lies in the present run only, among rows that are gone from this run.
        // A read cut at the ceiling would lose numbers without a word, so it goes up to the most a compared run can hold.
        var cut = false;
        if (await ComparisonOfAsync(calculationRunId, ct).ConfigureAwait(false) is { PresentRunId: { } presentRunId, Rows: { KeepsResults: true } kept })
        {
            var present = await ReadRowsAsync(documentId, periodKey, [presentRunId], filter, ct, MaxComparedRows + 1).ConfigureAwait(false);
            cut = present.Count > MaxComparedRows;
            rows.AddRange(present.Where(r => kept.KeepsResult(r.Id)));
        }

        if (cut || rows.Count > Ceiling)
        {
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"Результатів прогону {calculationRunId} документа {documentId} за період {periodKey} більше за {Ceiling}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CALC-0422.resultsTooLarge",
                    ["documentId"] = documentId,
                    ["periodKey"] = periodKey,
                    ["max"] = Ceiling,
                });
        }

        return rows.ConvertAll(r => new CalculationResultRow(
            r.MethodologyVersionId, r.SourceRowKey, r.OutputCode, r.Value, r.UnitId, r.SubstanceEntryId, r.TableInstanceId));
    }

    /// <inheritdoc />
    public async Task<CurrentRunProfile?> ReadCurrentRunProfileAsync(
        long documentId, int periodKey, CancellationToken ct)
    {
        var runIds = await CurrentRunIdsAsync(documentId, periodKey, excludeRunId: null, ct).ConfigureAwait(false);
        if (runIds.Count == 0)
        {
            return null;
        }

        var run = await db.CalculationRuns
            .AsNoTracking()
            .Where(r => runIds.Contains(r.Id) && (r.PeriodKey ?? 0) == periodKey)
            .OrderByDescending(r => r.DocumentId != null)
            .ThenByDescending(r => r.Id)
            .Select(r => new { r.Id, r.FinishedAt, r.ModulesProfileJson })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return run is null ? null : new CurrentRunProfile(run.Id, run.FinishedAt, run.ModulesProfileJson);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚡ b31 issues-sql: current runs of the document - ONE query for all periods (the selection rule is the same as in
    /// <see cref="ReadCurrentRunProfileAsync"/>, in memory per period), then ONE profile query. The period profile is the run
    /// first by the same order (document one, then the largest Id) among the runs that belong to this very period.
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, CurrentRunProfile>> ReadCurrentRunProfilesAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var result = new Dictionary<int, CurrentRunProfile>();
        var periods = periodKeys.Distinct().ToList();
        if (periods.Count == 0)
        {
            return result;
        }

        var current = await CurrentRunsOfDocumentAsync(documentId, ct).ConfigureAwait(false);
        var idsByPeriod = periods.ToDictionary(p => p, p => EffectiveRuns(current, documentId, p).Select(r => r.Id).ToList());
        var allIds = idsByPeriod.Values.SelectMany(x => x).Distinct().ToList();
        if (allIds.Count == 0)
        {
            return result;
        }

        var runs = await db.CalculationRuns
            .AsNoTracking()
            .Where(r => allIds.Contains(r.Id))
            .Select(r => new { r.Id, r.DocumentId, PeriodKey = r.PeriodKey ?? 0, r.FinishedAt, r.ModulesProfileJson })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var period in periods)
        {
            var ids = idsByPeriod[period];
            var run = runs
                .Where(r => ids.Contains(r.Id) && r.PeriodKey == period)
                .OrderByDescending(r => r.DocumentId != null)
                .ThenByDescending(r => r.Id)
                .FirstOrDefault();
            if (run is not null)
            {
                result[period] = new CurrentRunProfile(run.Id, run.FinishedAt, run.ModulesProfileJson);
            }
        }

        return result;
    }

    /// <summary>
    /// Current runs from which the results of a document are read for a period: its OWN document one,
    /// and when there is none for this period - also the whole-project run (UX-PASS R4).
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Results period.</param>
    /// <param name="excludeRunId">The run that is not considered current (the new run in the carry-over).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ R5-Q1-02: the same selection that used to live in <c>EXISTS</c> per results row, but
    /// as a separate cheap query: <c>UX_CalculationRun_Current</c> is filtered by <c>Status = 'Current'</c>
    /// and leads with <c>ProjectId</c>, so there are only a handful of runs here. A document run belongs to the document's project,
    /// and runs without <c>DocumentId</c> of other projects have no results of this document - narrowing
    /// to the project does not change the semantics.
    /// </remarks>
    private async Task<List<long>> CurrentRunIdsAsync(
        long documentId, int periodKey, long? excludeRunId, CancellationToken ct)
    {
        // Q-17: the document's project and the current runs - ONE query (the document does not exist - no runs, empty).
        var current = await CurrentRunsOfDocumentAsync(documentId, ct).ConfigureAwait(false);

        if (excludeRunId is { } excluded)
        {
            current.RemoveAll(r => r.Id == excluded);
        }

        return [.. EffectiveRuns(current, documentId, periodKey).Select(r => r.Id)];
    }

    /// <summary>Current runs of the document's project: own document ones and whole-project runs (all periods).</summary>
    private Task<List<CurrentRunRow>> CurrentRunsOfDocumentAsync(long documentId, CancellationToken ct)
        => CurrentRunSelection.RunsOfDocumentAsync(db, documentId, ct);

    /// <summary>The rule for selecting the current runs of a period - the single one in <see cref="CurrentRunSelection"/>.</summary>
    private static IEnumerable<CurrentRunRow> EffectiveRuns(
        IReadOnlyList<CurrentRunRow> current, long documentId, int periodKey)
        => CurrentRunSelection.Effective(current, documentId, periodKey);

    /// <summary>
    /// Reserves a contiguous range of trace step identifiers and
    /// returns the first.
    /// </summary>
    /// <remarks>
    /// ⛔ Here was <c>MAX(Id)+1</c> without a lock, while the insert happens only
    /// at <c>SaveChanges</c> in <c>CalculationOutputWriter</c>.
    /// <c>CalculationOrchestrator</c> runs the methodologies of a batch in parallel,
    /// each with its own <c>EcrDbContext</c>, and all write the trace of the same
    /// run into the same <c>PeriodKey</c>: the branches read the same MAX, and all
    /// but the first failed on <c>PK_CalculationStep</c> - together with the
    /// results of their methodology (<c>CalculationStepIdRaceTests</c>).
    /// <para>
    /// Steps have no sequence of their own, and a new one is a migration. So the Id
    /// is taken from the shared <c>calc.CalculationResultSeq</c>: the step key is
    /// <c>(PeriodKey, Id)</c> in its own table, and an intersection of values with
    /// <c>calc.CalculationResult</c> breaks nothing - only
    /// uniqueness among steps is needed.
    /// </para>
    /// <para>
    /// ⚠ Steps written before this change have Ids from 1 (the old MAX+1), and
    /// the sequence does not know about them. MAX is read BEFORE the reservation: everything that
    /// the sequence issued earlier is below our range, so
    /// "first &gt; MAX" means there are no old Ids ahead. Otherwise the values
    /// up to MAX are burned by one reservation - once per database, afterwards the
    /// sequence is always ahead.
    /// </para>
    /// <para>
    /// ⛔ D2-06: MAX only in the partition of the write's PERIOD (<c>WHERE PeriodKey = @p</c>). Before that
    /// <c>MAX(Id)</c> went over the whole <c>calc.CalculationStep</c>: <c>Id</c> is not the leading column of
    /// any index (<c>PK (PeriodKey, Id)</c>, the table is partitioned by <c>PeriodKey</c>), so
    /// every trace write (binding × document × period, from each orchestrator branch) scanned
    /// all partitions. The narrowing is correct, because uniqueness is needed only within the key
    /// <c>(PeriodKey, Id)</c>: an old Id of another period will not collide with ours. Now it is a single
    /// seek to the end of the PK range. No migration.
    /// </para>
    /// </remarks>
    /// <param name="periodKey">Period (partition) the steps are written to.</param>
    /// <param name="count">How many Ids are needed.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<long> ReserveStepIdRangeAsync(int periodKey, int count, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);

        var legacyMax = await db.CalculationSteps
            .AsNoTracking()
            .Where(s => s.PeriodKey == periodKey)
            .Select(s => (long?)s.Id)
            .MaxAsync(ct)
            .ConfigureAwait(false) ?? 0;

        // A reserve for a provider without sequences - as in ReserveResultIdRangeAsync.
        if (!db.Database.IsSqlServer())
        {
            return legacyMax + 1;
        }

        var first = await SequenceRangeAsync(count, ct).ConfigureAwait(false);
        if (first > legacyMax)
        {
            return first;
        }

        await SequenceRangeAsync(legacyMax - first + 1, ct).ConfigureAwait(false);
        return await SequenceRangeAsync(count, ct).ConfigureAwait(false);
    }
}
