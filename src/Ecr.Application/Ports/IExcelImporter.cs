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
    /// <param name="ct">Скасування.</param>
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
/// Рядок книги, для якого людина свідомо перезаписує чужу правку, зроблену
/// після експорту (AN-114, D-338).
/// </summary>
/// <param name="TableCode">Table (as the preview conflict refusal's <c>tableCode</c>).</param>
/// <param name="RowKey">Row (as the preview conflict refusal's <c>rowKey</c>).</param>
/// <param name="TableInstanceId">
/// ✎ B27: екземпляр таблиці (як <c>tableInstanceId</c> відмови-конфлікту перегляду) — ЯКИЙ аркуш-копія
/// перезаписується. Та сама таблиця з тим самим ключем рядка стоїть на «Vessel 1» і «Vessel 2», і без екземпляра
/// позначка одного рядка перезаписувала всі копії. <c>null</c> — клієнт до B27: колишня поведінка (усі екземпляри
/// з цими таблицею й рядком), щоб застосування не ламалося посеред оновлення.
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
/// ✎ AN-114 (D-338). Комірки рядків, змінених кимось після експорту книги
/// (у <paramref name="Rejected"/> вони ж — відмовою
/// <c>err.ECR-CELL-0409.importRowChangedSinceExport</c>): <c>OldValue</c> — чинне
/// (чуже) значення, <c>NewValue</c> — значення з книги. Застосовуються лише для
/// рядків, названих у <c>ImportApplyRequest.OverwriteRows</c>. ⛔ AN-118: лише
/// комірки, які людина в книзі змінила відносно експорту; ті, що лишились як
/// були при вивантаженні, сюди не потрапляють — чуже новіше значення в них
/// лишається.
/// </param>
/// <param name="Warnings">
/// ✎ AN-118 (R1-02). Ключі попереджень про книгу загалом (каталог D-95), які
/// не забороняють застосування, але людина має їх бачити до нього:
/// <c>import.outdatedWorkbook</c> — книгу вивантажено до того, як карта почала
/// нести версії рядків і відбитки комірок, тож значення, яких у ній не
/// чіпали, можуть повернути новіші чужі. <c>null</c> — попереджень немає.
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
/// Таблиця зміни. ⛔ `V-10`: у 91 таблиці шаблону ключі рядків і коди колонок
/// ОДНАКОВІ (<c>R1</c>/<c>C1</c>), тож без таблиці рядок переліку не каже,
/// ДЕ саме зміниться число. <c>null</c> лише в плані, збереженому до цієї
/// правки.
/// </param>
/// <param name="TableNameL10n">Назва таблиці мовами каталогу — для показу.</param>
/// <param name="RoundedFrom">
/// Число з файлу ДО округлення до `Scale` колонки (ФВ-9.16b); <c>null</c> — не
/// округлювалось. <c>NewValue</c> — вже округлене: саме воно буде записано.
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
    /// ✎ D-461: «буде замінено формулу» — значення ляже як РУЧНЕ ЗНАЧЕННЯ ЗАМІСТЬ ФОРМУЛИ (формула дозволяє, у
    /// користувача є право <c>Document.OverrideFormula</c>); причина журналу — «Excel import». <c>NewValue = null</c> у
    /// такій комірці — повернення формули.
    /// </summary>
    public bool ReplacesFormula { get; init; }

    /// <summary>
    /// ✎ B20 (F13 #829, C-3): показувана назва аркуша-копії мовами каталогу («Vessel 1», «Vessel 2» —
    /// <c>SheetCopyNaming</c>), коли в групі аркуша є копії: та сама таблиця лежить на кожній копії, і назва таблиці
    /// сама не каже, ЯКИЙ аркуш зміниться. <c>null</c> — аркуш без копій (досить назви таблиці).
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
/// Адреса комірки книги (<c>B3</c>), у якій стоїть відхилене значення (P3);
/// для значення поза рядками таблиці (`V-10`) — єдиний її орієнтир.
/// <c>null</c> — відмова цілої таблиці.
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
