// src/Ecr.Application/Ports/ICellPatcher.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Writing cells on behalf of an integration (<c>D-118</c>).
/// </summary>
/// <remarks>
/// ⛔ The port exists so that the integration writes by THE SAME path as a human, not by
/// its own. The directive explicitly forbids a second write path, and the reason is named:
/// it was the second path that produced `A7-27` — there the column map was built differently than on
/// the main one, and the addressing diverged.
///
/// ⚠ The port is in the application layer, and the implementation sits on top of <c>PatchCellsHandler</c>:
/// the job lives in infrastructure and must not reference handlers directly.
/// </remarks>
public interface ICellPatcher
{
    /// <summary>Writes the collapsed collection values into cells.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="cells">Values: row, column, number.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many were written and which cells were left to the human.</returns>
    /// <remarks>
    /// ⛔ A cell with a human edit is NOT overwritten by the implementation (`D-118`): the human
    /// corrected it on purpose, and the integration has no right to erase that. But it must not stay
    /// silent either — such cells are returned as a list, and the caller puts them into the
    /// coverage log.
    /// </remarks>
    public Task<IntegrationWriteResult> ApplyIntegrationAsync(
        long documentId,
        long tableInstanceId,
        PeriodKey periodKey,
        IReadOnlyList<IntegrationCellValue> cells,
        CancellationToken ct);

    /// <summary>
    /// Writes rows from an integration with typed values — creates
    /// missing ones and updates existing ones (HSE301 A5a, <c>FEATURE-HSE301-VIEW.md</c> §4.7.4 item 5).
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="rows">Rows: key and typed column values.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// The same outcome as in <see cref="ApplyIntegrationAsync"/>, plus
    /// <see cref="IntegrationWriteResult.Rejected"/> — values the column does not accept.
    /// </returns>
    /// <remarks>
    /// ⛔ The same guarantees as in <see cref="ApplyIntegrationAsync"/>, and the same
    /// write path: a human edit is not overwritten, unchanged data is not
    /// written, a version conflict — a bounded retry. The caller does NOT pass the row version:
    /// the implementation takes it (an existing row — its version, a missing one —
    /// <c>null</c>, R-B2), and a row that someone created between the read and the write
    /// becomes an update, not a duplicate.
    ///
    /// ⚠ The default body is a refusal: the method is additive, and port fakes in
    /// tests (<c>ICellPatcher</c> on top of the real one) write only cells.
    /// </remarks>
    public Task<IntegrationWriteResult> ApplyIntegrationRowsAsync(
        long documentId,
        long tableInstanceId,
        PeriodKey periodKey,
        IReadOnlyList<IntegrationRowUpsert> rows,
        CancellationToken ct)
        => throw new NotSupportedException($"{GetType().Name} не пише рядків від інтеграції.");

    /// <summary>
    /// ✎ D-118 / D-603 (owner decision 18.12): batch mode of the same write — many instances in one call.
    /// Each instance gets exactly the outcome of <see cref="ApplyIntegrationAsync"/> on it.
    /// </summary>
    /// <param name="writes">Instances (distinct) and their values.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Outcome of each instance — in the order of <paramref name="writes"/>.</returns>
    /// <remarks>
    /// ⚠ An instance refusal (the exception a one-by-one call would throw) goes into <see cref="IntegrationBatchOutcome.Refusal"/>,
    /// not into an exception of the batch. The default body — one-by-one calls (port fakes in tests).
    /// </remarks>
    public async Task<IReadOnlyList<IntegrationBatchOutcome>> ApplyIntegrationBatchAsync(
        IReadOnlyList<IntegrationInstanceWrite> writes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writes);

        var outcomes = new List<IntegrationBatchOutcome>(writes.Count);
        foreach (var write in writes)
        {
            try
            {
                outcomes.Add(new IntegrationBatchOutcome(
                    await ApplyIntegrationAsync(write.DocumentId, write.TableInstanceId, write.PeriodKey, write.Cells, ct)
                        .ConfigureAwait(false),
                    null));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcomes.Add(new IntegrationBatchOutcome(null, ex));
            }
        }

        return outcomes;
    }
}

/// <summary>Values of one instance in a batch write (<see cref="ICellPatcher.ApplyIntegrationBatchAsync"/>).</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="PeriodKey">Instance period.</param>
/// <param name="Cells">Values.</param>
public sealed record IntegrationInstanceWrite(
    long DocumentId, long TableInstanceId, PeriodKey PeriodKey, IReadOnlyList<IntegrationCellValue> Cells);

/// <summary>Outcome of one instance of a batch write.</summary>
/// <param name="Written">Write outcome; <c>null</c> — a refusal.</param>
/// <param name="Refusal">Exception a one-by-one call would throw; <c>null</c> — written.</param>
public sealed record IntegrationBatchOutcome(IntegrationWriteResult? Written, Exception? Refusal);

/// <summary>One collapsed value to write.</summary>
/// <param name="RowKey">Target row from the mapping.</param>
/// <param name="ColumnDefId">Target column.</param>
/// <param name="Value">
/// Collapsed value; <c>null</c> — CLEAR the cell (D-462: all points of the period were deleted at the source; empty, not 0).
/// </param>
/// <param name="Governed">
/// ✎ D-603: for a cell under a PI binding (<c>ext.CellSourceBinding</c>), "manual" is decided ONLY by the
/// <c>doc.CellFormulaOverride</c> mark, not by the origin of the last <c>aud.CellChange</c> record. A human who erased a manual value
/// (removed the mark) returns the cell to PI; by the log the last change is a human one, and PI would never come back.
/// </param>
public sealed record IntegrationCellValue(string RowKey, int ColumnDefId, decimal? Value, bool Governed = false);

/// <summary>Row from an integration: key and typed column values (HSE301 A5a).</summary>
/// <param name="RowKey">Row key; for an event — <see cref="EventRowKey"/>.</param>
/// <param name="Cells">Column values; columns not listed here are not touched.</param>
public sealed record IntegrationRowUpsert(string RowKey, IReadOnlyList<IntegrationRowCell> Cells)
{
    /// <summary>Prefix of a row key created from a source event.</summary>
    public const string EventPrefix = "EF-";

    /// <summary>
    /// Event row key: <c>EF-</c> + event ID, if together they pass
    /// <see cref="Ecr.Domain.ValueObjects.RowKey.Pattern"/>, otherwise <c>EF-</c> + 32 hex SHA-256 of the ID (§4.7.4 item 2).
    /// </summary>
    /// <param name="eventId">Event ID in the source.</param>
    /// <remarks>
    /// ⛔ The key is deterministic: the same ID gives the same row, so a repeated
    /// sync updates rather than duplicates. Manual rows have a GUID key without
    /// hyphens and without a prefix (<c>RowKey.NewDynamic</c>) — they do not intersect with this.
    /// </remarks>
    public static string EventRowKey(string eventId)
    {
        ArgumentException.ThrowIfNullOrEmpty(eventId);

        var direct = EventPrefix + eventId;
        if (Ecr.Domain.ValueObjects.RowKey.TryCreate(direct, out _))
        {
            return direct;
        }

        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(eventId));
        return EventPrefix + Convert.ToHexStringLower(hash)[..32];
    }
}

/// <summary>Typed value of one row column from an integration.</summary>
/// <param name="ColumnDefId">Target column.</param>
/// <param name="Value">Value.</param>
public sealed record IntegrationRowCell(int ColumnDefId, IntegrationValue Value);

/// <summary>
/// Value from an integration with an explicit kind: number, text, date or registry entry.
/// </summary>
/// <remarks>
/// ⚠ The kind is part of the value, not a guess from the column: a registry entry Id and a
/// number both arrive as integers, and only the kind distinguishes "entry 12" from "12".
/// A <c>Lookup</c> column accepts only <see cref="IntegrationValueKind.Lookup"/>, and vice versa.
/// </remarks>
public sealed record IntegrationValue
{
    private IntegrationValue(IntegrationValueKind kind, object raw)
    {
        Kind = kind;
        Raw = raw;
    }

    /// <summary>Value kind.</summary>
    public IntegrationValueKind Kind { get; }

    /// <summary>
    /// Value to write: <see cref="decimal"/>, <see cref="string"/>,
    /// <see cref="DateTime"/> or <see cref="long"/> (entry Id).
    /// </summary>
    /// <remarks>
    /// ⛔ Never <c>null</c>: <c>PatchCell</c> with <c>null</c> means "ERASE
    /// the cell" (R-B4), not "empty value".
    /// </remarks>
    public object Raw { get; }

    /// <summary>Number.</summary>
    /// <param name="value">Value.</param>
    public static IntegrationValue Number(decimal value) => new(IntegrationValueKind.Number, value);

    /// <summary>Text.</summary>
    /// <param name="value">Value; not <c>null</c>.</param>
    public static IntegrationValue Text(string value)
        => new(IntegrationValueKind.Text, value ?? throw new ArgumentNullException(nameof(value)));

    /// <summary>Date and time — in the project's time zone (<c>D-179</c>), as a human sees them.</summary>
    /// <param name="value">Value.</param>
    public static IntegrationValue Date(DateTime value) => new(IntegrationValueKind.Date, value);

    /// <summary>Column registry entry.</summary>
    /// <param name="entryId">Entry Id.</param>
    public static IntegrationValue Lookup(long entryId) => new(IntegrationValueKind.Lookup, entryId);
}

/// <summary>Kind of integration value.</summary>
public enum IntegrationValueKind
{
    /// <summary>Number.</summary>
    Number,

    /// <summary>Text.</summary>
    Text,

    /// <summary>Date and time.</summary>
    Date,

    /// <summary>Registry entry Id.</summary>
    Lookup,
}

/// <summary>Outcome of a write from an integration.</summary>
/// <param name="Applied">How many cells were written.</param>
/// <param name="KeptManual">
/// Cells left to the human: <c>rowKey:columnCode</c>. ⛔ Only genuine
/// human edits (and deleted columns) — not repeats or confirmations: every
/// item here becomes "has a human edit" in the log.
/// </param>
/// <param name="AwaitingConfirmation">
/// Cells for which the period rule requires human confirmation
/// (<c>FR-2.16</c>, <c>AllowWithConfirmation</c>): the integration cannot
/// confirm, so they were not written. <c>null</c> — there are none.
/// </param>
/// <param name="WriteConflicts">
/// Cells not written because the row was being changed during the write and
/// the bounded retries were exhausted: <c>rowKey:columnCode</c>. <c>null</c> — there are
/// none. The human did not edit them — separate from <paramref name="KeptManual"/>.
/// </param>
/// <param name="Rejected">
/// Only for <see cref="ICellPatcher.ApplyIntegrationRowsAsync"/>: values that the
/// column does not accept — the wrong kind or type, or an entry not from the column's registry
/// (foreign, missing, deleted, disabled, not valid at the end of the period):
/// <c>rowKey:columnCode</c>. Not written, the rest of the row is written. <c>null</c> — there are none.
/// </param>
/// <param name="SkippedClosedPeriod">
/// D-462 (Q-17, option A): cells of columns whose owner is a CLOSED period (the year anchor) were not written:
/// <c>rowKey:columnCode@periodKey</c>; the rest of the batch was written. <c>null</c> — there are none.
/// </param>
public sealed record IntegrationWriteResult(
    int Applied,
    IReadOnlyList<string> KeptManual,
    IReadOnlyList<string>? AwaitingConfirmation = null,
    IReadOnlyList<string>? WriteConflicts = null,
    IReadOnlyList<string>? Rejected = null,
    IReadOnlyList<string>? SkippedClosedPeriod = null);

/// <summary>
/// Collection coverage log (<c>itg.CollectionCoverage</c>).
/// </summary>
/// <remarks>
/// ⚠ **The health signal is the log itself, not silence.** A gap in coverage
/// means there is no data for the interval — and this is visible only if coverage
/// is recorded (INT-3.3).
/// </remarks>
public interface ICoverageJournal
{
    /// <summary>Records a coverage event.</summary>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="status">Status from <c>CollectionCoverage.KnownStatuses</c>.</param>
    /// <param name="details">Explanation for a human; no stack traces (FR-6.11).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task RecordAsync(
        int sourceEntityId, PeriodKey periodKey, string status, string details, CancellationToken ct);

    /// <summary>Records several coverage events with ONE <c>SaveChangesAsync</c>.</summary>
    /// <remarks>
    /// ⛔ Q-170 (phase 2 audit, performance). Calling <see cref="RecordAsync"/>
    /// in a loop for each "left to the human" conflict costs a separate
    /// <c>SaveChangesAsync</c> per record; here — one trip for the whole set.
    /// </remarks>
    public Task RecordManyAsync(IReadOnlyList<CoverageEvent> events, CancellationToken ct);
}

/// <summary>One coverage event for a batch write.</summary>
/// <param name="SourceEntityId">Source entity.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="Status">Status from <c>CollectionCoverage.KnownStatuses</c>.</param>
/// <param name="Details">Explanation for a human; no stack traces (FR-6.11).</param>
public sealed record CoverageEvent(int SourceEntityId, PeriodKey PeriodKey, string Status, string Details);
