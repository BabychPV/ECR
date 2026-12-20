using Ecr.Application.Documents.Dto;

namespace Ecr.Application.Ports;

/// <summary>Import from <c>.xlsx</c> — always via a diff preview (FR-4.3).</summary>
public interface IExcelImporter
{
    /// <summary>
    /// Parses the file and builds a diff **without applying it**. Shows what will change,
    /// what conflicts and what will be rejected by rights or the period state.
    /// </summary>
    public Task<ImportPreview> PreviewAsync(long documentId, Stream file, CancellationToken ct);

    /// <summary>Applies a previously built diff after user confirmation.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="previewToken">Preview token.</param>
    /// <param name="overwriteRows">
    /// ✎ AN-114 (D-338). Rows for which the person knowingly overwrites others' edits
    /// made after the workbook was exported; <c>null</c>/empty — AN-103 behaviour
    /// (conflicting rows are not applied, the rest are). A row that was not
    /// a "changed after export" conflict in this preview is a refusal
    /// <c>ECR-IMP-0422</c> (<c>overwriteNotConflict</c>).
    /// </param>
    /// <param name="ct">Cancellation.</param>
    public Task<PatchCellsResponse> ApplyAsync(
        long documentId, string previewToken, IReadOnlyList<ImportOverwriteRow>? overwriteRows, CancellationToken ct);

    /// <summary>
    /// How many cells a previously built diff will change — WITHOUT applying it
    /// (directive No. 11, T10 #45).
    /// </summary>
    /// <remarks>
    /// ⚠ Needed BEFORE the "synchronously or via the queue" decision: so as not to start
    /// the application just to measure its own size, the handler asks THIS
    /// beforehand, taking the already computed <c>ImportPlan</c> (the same one
    /// saved at <see cref="PreviewAsync"/>), rather than recounting from the file.
    /// </remarks>
    /// <para>
    /// ⛔ L1-20: <paramref name="documentId"/> — the document of the REQUEST; a preview of another document is rejected with
    /// <c>ECR-IMP-0422</c> (<c>previewOtherDocument</c>) BEFORE queuing, not only inside the job.
    /// </para>
    /// <para>
    /// ✎ AN-114: also counts the overwritable rows (<paramref name="overwriteRows"/>) — their
    /// application writes too.
    /// </para>
    public Task<int> CountPendingChangesAsync(
        long documentId, string previewToken, IReadOnlyList<ImportOverwriteRow>? overwriteRows, CancellationToken ct);
}

/// <summary>
/// Workbook row for which the person knowingly overwrites someone else's edit made
/// after the export (AN-114, D-338).
/// </summary>
/// <param name="TableCode">Table (as the preview conflict refusal's <c>tableCode</c>).</param>
/// <param name="RowKey">Row (as the preview conflict refusal's <c>rowKey</c>).</param>
/// <param name="TableInstanceId">
/// ✎ B27: table instance (as the preview conflict refusal's <c>tableInstanceId</c>) — WHICH sheet copy
/// is overwritten. The same table with the same row key sits on "Vessel 1" and "Vessel 2", and without an instance
/// the mark of one row overwrote all copies. <c>null</c> — a pre-B27 client: the old behaviour (all instances
/// with this table and row), so the application does not break in the middle of an update.
/// </param>
/// <remarks>
/// ⚠ A list of rows, not a flag for the whole import: consent is given for WHAT the
/// person saw and marked, not "for everything that will be there". A row, not a cell:
/// the conflict is determined by the row version, so all its changed cells are one conflict.
/// </remarks>
public sealed record ImportOverwriteRow(string TableCode, string RowKey, long? TableInstanceId = null);

/// <summary>Result of the import preview.</summary>
/// <param name="PreviewToken">Token for applying; valid for a limited time.</param>
/// <param name="Changes">Cells that will change.</param>
/// <param name="Rejected">Cells that will be rejected, with a reason.</param>
/// <param name="Conflicts">Cells changed by another user after opening.</param>
/// <param name="Overwritable">
/// ✎ AN-114 (D-338). Cells of rows changed by someone after the workbook export
/// (in <paramref name="Rejected"/> they are the same, as a refusal
/// <c>err.ECR-CELL-0409.importRowChangedSinceExport</c>): <c>OldValue</c> — the current
/// (someone else's) value, <c>NewValue</c> — the value from the workbook. Applied only for
/// rows named in <c>ImportApplyRequest.OverwriteRows</c>. ⛔ AN-118: only
/// cells that the person changed in the workbook relative to the export; those that stayed as
/// they were at export do not get here — someone else's newer value in them
/// stays.
/// </param>
/// <param name="Warnings">
/// ✎ AN-118 (R1-02). Keys of warnings about the workbook as a whole (catalog D-95) that
/// do not forbid applying, but that the person must see before it:
/// <c>import.outdatedWorkbook</c> — the workbook was exported before the map started
/// to carry row versions and cell fingerprints, so values that were not touched in it
/// may bring back newer values of others. <c>null</c> — no warnings.
/// </param>
public sealed record ImportPreview(
    string PreviewToken,
    IReadOnlyList<ImportChange> Changes,
    IReadOnlyList<ImportRejection> Rejected,
    IReadOnlyList<CellConflictDto> Conflicts,
    IReadOnlyList<ImportChange> Overwritable,
    IReadOnlyList<string>? Warnings = null);

/// <summary>A change that the import will bring.</summary>
/// <param name="RowKey">Row.</param>
/// <param name="ColumnCode">Column.</param>
/// <param name="OldValue">Current value; <c>null</c> — empty.</param>
/// <param name="NewValue">Value from the file; <c>null</c> — empty.</param>
/// <param name="TableCode">
/// Table of the change. ⛔ `V-10`: in the 91 template tables the row keys and column codes
/// are THE SAME (<c>R1</c>/<c>C1</c>), so without a table a list row does not say
/// WHERE exactly the number will change. <c>null</c> only in a plan saved before this
/// fix.
/// </param>
/// <param name="TableNameL10n">Table name in the catalog languages — for display.</param>
/// <param name="RoundedFrom">
/// Number from the file BEFORE rounding to the column's `Scale` (FR-9.16b); <c>null</c> — it was not
/// rounded. <c>NewValue</c> is already rounded: it is what will be written.
/// </param>
public sealed record ImportChange(
    string RowKey,
    string ColumnCode,
    object? OldValue,
    object? NewValue,
    string? TableCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? TableNameL10n = null,
    object? RoundedFrom = null)
{
    /// <summary>
    /// ✎ D-461: "the formula will be replaced" — the value will land as a MANUAL VALUE INSTEAD OF A FORMULA (the formula allows it, the
    /// user has the <c>Document.OverrideFormula</c> right); the log reason — "Excel import". <c>NewValue = null</c> in
    /// such a cell — the formula is restored.
    /// </summary>
    public bool ReplacesFormula { get; init; }

    /// <summary>
    /// ✎ B20 (F13 #829, C-3): displayed name of the sheet copy in the catalog languages ("Vessel 1", "Vessel 2" —
    /// <c>SheetCopyNaming</c>) when the sheet's group has copies: the same table lies on each copy, and the table name
    /// alone does not say WHICH sheet will change. <c>null</c> — a sheet without copies (the table name is enough).
    /// </summary>
    public Ecr.Domain.ValueObjects.LocalizedText? SheetNameL10n { get; init; }

    /// <summary>
    /// ✎ B27: table instance of the row — the client returns it in <see cref="ImportOverwriteRow.TableInstanceId"/> so that
    /// the overwrite touches only the marked sheet copy. <c>null</c> — a plan from before this fix.
    /// </summary>
    public long? TableInstanceId { get; init; }
}

/// <summary>A rejected cell with a reason — the user must see exactly which ones (FR-4.4).</summary>
/// <param name="RowKey">Row; <c>—</c> — the reason is not about a row.</param>
/// <param name="ColumnCode">Column; for a whole-table refusal — its code.</param>
/// <param name="ReasonCode">Reason code (<c>ECR-…</c>).</param>
/// <param name="Message">Diagnostic text for the log — NOT for showing to a person.</param>
/// <param name="TableCode">Table of the refusal (`V-10`, as in <see cref="ImportChange"/>).</param>
/// <param name="TableNameL10n">Table name in the catalog languages — for display.</param>
/// <param name="MessageKey">
/// Key of the reason text in the catalog (D-95). ⛔ `V-10`: the interface shows the text
/// by this key in the user's language, not <see cref="Message"/> — until then refusals
/// came as ready Ukrainian sentences ("Access rule: read only.").
/// For a rights refusal — <c>deny.&lt;EditDenyReason&gt;</c>, the same texts as
/// in the grid's grey-cell hint.
/// </param>
/// <param name="ExcelCell">
/// Address of the workbook cell (<c>B3</c>) holding the rejected value (P3);
/// for a value outside the table rows (`V-10`) — its only landmark.
/// <c>null</c> — a whole-table refusal.
/// </param>
public sealed record ImportRejection(
    string RowKey,
    string ColumnCode,
    string ReasonCode,
    string Message,
    string? TableCode = null,
    Ecr.Domain.ValueObjects.LocalizedText? TableNameL10n = null,
    string? MessageKey = null,
    string? ExcelCell = null)
{
    /// <summary>
    /// ✎ B20 (F13 #829, C-3): displayed name of the sheet copy, as in <see cref="ImportChange.SheetNameL10n"/> — the person
    /// sees WHICH sheet was rejected ("Vessel 2" submitted, "Vessel 1" — not). <c>null</c> — a sheet without copies.
    /// </summary>
    public Ecr.Domain.ValueObjects.LocalizedText? SheetNameL10n { get; init; }

    /// <summary>
    /// ✎ B27: table instance of the refusal; for a "changed after export" conflict the client returns it in
    /// <see cref="ImportOverwriteRow.TableInstanceId"/>. <c>null</c> — a refusal outside a workbook table (no instance).
    /// </summary>
    public long? TableInstanceId { get; init; }
}
