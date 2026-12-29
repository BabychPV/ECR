// src/Ecr.Application/Ports/ICellPatcher.cs
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Writing cells on behalf of an integration (<c>D-118</c>).
/// </summary>
/// <remarks>
/// ⛔ Порт існує, щоб інтеграція писала ТИМ САМИМ шляхом, що й людина, а не
/// власним. Директива забороняє другий шлях запису прямо, і причина названа:
/// саме другий шлях дав `A7-27` — там мапа колонок будувалася інакше, ніж на
/// основному, і адресація розійшлася.
///
/// ⚠ The port is in the application layer, and the implementation sits on top of <c>PatchCellsHandler</c>:
/// the job lives in infrastructure and must not reference handlers directly.
/// </remarks>
public interface ICellPatcher
{
    /// <summary>
    /// The caller has queued the recalculation of everything it has written since the last call. Every write stores an intent for it in
    /// its own transaction (<c>IRecalcOutbox.AddForCallerAsync</c>): submit and approval wait from the commit on, and when this call does
    /// not come, the dispatcher queues the recalculation.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public Task RecalculationQueuedAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// The caller could not queue the recalculation of what it has written since the last call: the stored intents stay, whatever is
    /// queued later. Submit and approval of these documents wait until the dispatcher has queued it.
    /// </summary>
    public void LeaveRecalculationToDispatcher()
    {
    }

    /// <summary>Записує згорнуті значення збору в комірки.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="cells">Значення: рядок, колонка, число.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки записано і які комірки лишено за людиною.</returns>
    /// <remarks>
    /// ⛔ Комірку з правкою людини реалізація НЕ перезаписує (`D-118`): людина
    /// виправила навмисно, і інтеграція не має права це стерти. Але й мовчати
    /// не можна — такі комірки повертаються переліком, і викликач кладе їх у
    /// журнал покриття.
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
    /// <param name="documentId">Документ.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="rows">Рядки: ключ і типізовані значення колонок.</param>
    /// <param name="ct">Токен скасування.</param>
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
    /// Records which values of the rows wait for the return of an approved month (<c>ext.WaitingCellValue</c>) and writes no cell, also
    /// when the month has been returned meanwhile: the return has queued the job that writes them.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableInstanceId">Table instance.</param>
    /// <param name="periodKey">Its period, whose sheet is approved.</param>
    /// <param name="rows">Rows as they would be written.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task HoldRowsAsync(
        long documentId, long tableInstanceId, PeriodKey periodKey, IReadOnlyList<IntegrationRowUpsert> rows, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>
    /// ✎ D-118 / D-603 (рішення власника 18.12): пакетний режим того самого запису — багато екземплярів одним викликом.
    /// Кожен екземпляр дає рівно той наслідок, що й <see cref="ApplyIntegrationAsync"/> на ньому.
    /// </summary>
    /// <param name="writes">Екземпляри (різні) та їхні значення.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Наслідок кожного екземпляра — у порядку <paramref name="writes"/>.</returns>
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

/// <summary>Значення одного екземпляра в пакетному записі (<see cref="ICellPatcher.ApplyIntegrationBatchAsync"/>).</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="PeriodKey">Період екземпляра.</param>
/// <param name="Cells">Значення.</param>
public sealed record IntegrationInstanceWrite(
    long DocumentId, long TableInstanceId, PeriodKey PeriodKey, IReadOnlyList<IntegrationCellValue> Cells);

/// <summary>Наслідок одного екземпляра пакетного запису.</summary>
/// <param name="Written">Наслідок запису; <c>null</c> — відмова.</param>
/// <param name="Refusal">Виняток, який кинув би поштучний виклик; <c>null</c> — записано.</param>
public sealed record IntegrationBatchOutcome(IntegrationWriteResult? Written, Exception? Refusal);

/// <summary>One collapsed value to write.</summary>
/// <param name="RowKey">Target row from the mapping.</param>
/// <param name="ColumnDefId">Target column.</param>
/// <param name="Value">
/// Згорнуте значення; <c>null</c> — ОЧИСТИТИ комірку (D-462: усі точки періоду видалено в джерелі; порожньо, не 0).
/// </param>
/// <param name="Governed">
/// ✎ D-603: комірка під прив'язкою PI (<c>ext.CellSourceBinding</c>) — «ручне» вирішує ЛИШЕ позначка
/// <c>doc.CellFormulaOverride</c>, а не походження останнього запису <c>aud.CellChange</c>. Людина, що стерла ручне значення
/// (зняла позначку), повертає комірку PI; за журналом остання зміна людська, і PI не повернувся б ніколи.
/// </param>
public sealed record IntegrationCellValue(string RowKey, int ColumnDefId, decimal? Value, bool Governed = false)
{
    /// <summary>
    /// The cell was bound a moment ago: a number typed by somebody who did not know the binding may still arrive without a mark, so the journal is
    /// asked as well as the mark (<see cref="Governed"/>).
    /// </summary>
    public bool JustBound { get; init; }

    /// <summary>What brings the value; with it a value held back by an approved month is recorded (<c>ext.WaitingCellValue</c>).</summary>
    public WaitingValueSource? Waiting { get; init; }

    /// <summary>Code of the source the value comes from, for the journal of changes; <c>null</c> — not known.</summary>
    public string? Source { get; init; }

    /// <summary>
    /// The cell belongs to the month it is written from, though the table keeps it in the first month of the year: a row with a month. The
    /// state of the first month says nothing about it.
    /// </summary>
    public bool OwnMonth { get; init; }

    /// <summary>
    /// The binding of a number of the whole year and the start of the window it was folded for; <c>null</c> — not such a number. The number of a
    /// later month that is stored meanwhile is not written over.
    /// </summary>
    public (int BindingId, DateTime WindowStartUtc)? YearWindow { get; init; }
}

/// <summary>Row from an integration: key and typed column values (HSE301 A5a).</summary>
/// <param name="RowKey">Row key; for an event — <see cref="EventRowKey"/>.</param>
/// <param name="Cells">Column values; columns not listed here are not touched.</param>
public sealed record IntegrationRowUpsert(string RowKey, IReadOnlyList<IntegrationRowCell> Cells)
{
    /// <summary>What brings the values (<see cref="IntegrationCellValue.Waiting"/>).</summary>
    public WaitingValueSource? Waiting { get; init; }

    /// <summary>Code of the source the row comes from, for the journal of changes; <c>null</c> — not known.</summary>
    public string? Source { get; init; }

    /// <summary>Prefix of a row key created from a source event.</summary>
    public const string EventPrefix = "EF-";

    /// <summary>
    /// Event row key: <c>EF-</c> + event ID, if together they pass
    /// <see cref="Ecr.Domain.ValueObjects.RowKey.Pattern"/>, otherwise <c>EF-</c> + 32 hex SHA-256 of the ID (§4.7.4 item 2).
    /// </summary>
    /// <param name="eventId">ID події в джерелі.</param>
    /// <remarks>
    /// ⛔ Ключ детермінований: той самий ID дає той самий рядок, тож повтор
    /// синхронізації оновлює, а не дублює. Ручні рядки мають ключ-GUID без
    /// дефісів і префікса (<c>RowKey.NewDynamic</c>) — з цим не перетинаються.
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

/// <summary>Типізоване значення однієї колонки рядка від інтеграції.</summary>
/// <param name="ColumnDefId">Колонка-адресат.</param>
/// <param name="Value">Значення.</param>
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

    /// <summary>Число.</summary>
    /// <param name="value">Значення.</param>
    public static IntegrationValue Number(decimal value) => new(IntegrationValueKind.Number, value);

    /// <summary>Текст.</summary>
    /// <param name="value">Значення; не <c>null</c>.</param>
    public static IntegrationValue Text(string value)
        => new(IntegrationValueKind.Text, value ?? throw new ArgumentNullException(nameof(value)));

    /// <summary>Дата й час — у часовому поясі проєкту (<c>D-179</c>), як їх бачить людина.</summary>
    /// <param name="value">Значення.</param>
    public static IntegrationValue Date(DateTime value) => new(IntegrationValueKind.Date, value);

    /// <summary>Column registry entry.</summary>
    /// <param name="entryId">Entry Id.</param>
    public static IntegrationValue Lookup(long entryId) => new(IntegrationValueKind.Lookup, entryId);
}

/// <summary>Kind of integration value.</summary>
public enum IntegrationValueKind
{
    /// <summary>Число.</summary>
    Number,

    /// <summary>Текст.</summary>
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
/// Лише для <see cref="ICellPatcher.ApplyIntegrationRowsAsync"/>: значення, яких
/// колонка не приймає, — не той вид чи тип, або запис не з довідника колонки
/// (чужий, відсутній, видалений, вимкнений, нечинний на кінець періоду):
/// <c>rowKey:columnCode</c>. Не записані, решта рядка — записана. <c>null</c> — таких немає.
/// </param>
/// <param name="SkippedClosedPeriod">
/// D-462 (Q-17, option A): cells of columns whose owner is a CLOSED period (the year anchor) were not written:
/// <c>rowKey:columnCode@periodKey</c>; the rest of the batch was written. <c>null</c> — there are none.
/// </param>
/// <param name="SkippedApprovedMonth">
/// Cells that were not written because of the state of another month: shared columns of a year sheet with an approved month,
/// and the column of a month for which the sheet is approved. The rest of the batch was written.
/// <c>null</c> — there are none.
/// </param>
public sealed record IntegrationWriteResult(
    int Applied,
    IReadOnlyList<string> KeptManual,
    IReadOnlyList<string>? AwaitingConfirmation = null,
    IReadOnlyList<string>? WriteConflicts = null,
    IReadOnlyList<string>? Rejected = null,
    IReadOnlyList<string>? SkippedClosedPeriod = null,
    IReadOnlyList<ApprovedMonthSkip>? SkippedApprovedMonth = null);

/// <summary>A value of a source that waits because of an approved month.</summary>
/// <param name="Cell"><c>rowKey:columnCode</c>.</param>
/// <param name="Value">The value that was not written; <c>null</c> — the source clears the cell.</param>
/// <param name="Months">The months to return to work, for a person: <c>202601</c>, or <c>SHEET 202601</c> where the refusal names sheets.</param>
public sealed record ApprovedMonthSkip(string Cell, object? Value, string Months);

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
    /// <summary>Записує подію покриття.</summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="status">Статус із <c>CollectionCoverage.KnownStatuses</c>.</param>
    /// <param name="details">Пояснення для людини; без стеків (ФВ-6.11).</param>
    /// <param name="ct">Токен скасування.</param>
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

/// <summary>Одна подія покриття для пакетного запису.</summary>
/// <param name="SourceEntityId">Сутність джерела.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="Status">Статус із <c>CollectionCoverage.KnownStatuses</c>.</param>
/// <param name="Details">Пояснення для людини; без стеків (ФВ-6.11).</param>
public sealed record CoverageEvent(int SourceEntityId, PeriodKey PeriodKey, string Status, string Details);
