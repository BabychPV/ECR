namespace Ecr.Adapters.Excel;

/// <summary>
/// Workbook map: what lies where in the exported <c>.xlsx</c>.
/// </summary>
/// <remarks>
/// ⚠ Written to a **hidden worksheet** of the workbook at export and read at
/// import. The map names tables, columns and rows by CODES, but the place of each
/// of them in the workbook is a POSITION at export time: Excel does not know about the map and
/// updates nothing in it. ⛔ Y5-01 (audit 7): therefore sorting, inserting or
/// deleting a row or column is caught by fingerprints of row labels and
/// column headers (<see cref="LayoutFingerprint"/>) - a mismatch becomes a
/// table rejection, not a plausible diff with shifted values.
/// <para>
/// ⚠ The map carries <see cref="PeriodKey"/>, because the import port does not accept it:
/// <c>PreviewAsync(documentId, file, ct)</c>. A period taken as "current"
/// would put last month's data into the current one exactly when the report is submitted -
/// in the first days of the next period.
/// </para>
/// </remarks>
/// <param name="DocumentId">Document exported from.</param>
/// <param name="PeriodKey">Export period.</param>
/// <param name="TemplateVersionId">Template version the workbook was built from.</param>
/// <param name="Tables">Table blocks in the workbook.</param>
public sealed record ExcelWorkbookMap(
    long DocumentId,
    int PeriodKey,
    int TemplateVersionId,
    IReadOnlyList<ExcelTableBlock> Tables)
{
    /// <summary>Name of the hidden worksheet holding the map.</summary>
    /// <remarks>
    /// Starts with an underscore so as not to coincide with any template sheet
    /// code: a map sheet overwritten by a data sheet would make the workbook
    /// non-importable without any message.
    /// </remarks>
    public const string SheetName = "_ecr";

    /// <summary>
    /// How many map characters fit into one cell.
    /// </summary>
    /// <remarks>
    /// ⛔ Excel does not accept more than 32 767 characters in a cell, and the map
    /// of a real document exceeds this limit: ninety tables of forty
    /// columns give hundreds of kilobytes of JSON. Before `A7-29` the map was written as ONE
    /// value, so export of any non-synthetic document failed -
    /// after the workbook had already been built.
    ///
    /// ⚠ The limit is taken with a margin: UTF-16 goes into the cell, and exactly 32 767 is
    /// a ceiling, not a working value.
    /// </remarks>
    public const int ChunkSize = 30_000;
}

/// <summary>Block of one table in the workbook.</summary>
/// <param name="TableInstanceId">Table instance - import returns exactly to it.</param>
/// <param name="TableDefId">Table definition.</param>
/// <param name="TableCode">Table code; formulas address by it.</param>
/// <param name="SheetName">Workbook sheet the block lies on.</param>
/// <param name="HeaderRow">Header row number.</param>
/// <param name="Columns">Block columns.</param>
/// <param name="Rows">Block rows.</param>
/// <param name="GroupRows">
/// Column header groups: how many group rows lie ABOVE the header row
/// (<paramref name="HeaderRow"/> is always the LAST row of the header, the column label row; data follows right after it).
/// <c>null</c> - no groups (the block is as before groups appeared; the field is not written to the map).
/// </param>
/// <param name="Groups">
/// Fingerprint of the group-row cells (<see cref="LayoutFingerprint"/>): row by row top to bottom, one column per cell;
/// checked against the workbook like column headers. <c>null</c> - no groups.
/// </param>
/// <param name="SheetCopyId">
/// RS: the sheet copy the block belongs to (<c>null</c> - the original). Only for building export formulas (references of a copy point
/// to tables of its own copy); NOT written to the map: import routes by <paramref name="TableInstanceId"/>.
/// </param>
public sealed record ExcelTableBlock(
    long TableInstanceId,
    int TableDefId,
    string TableCode,
    string SheetName,
    int HeaderRow,
    IReadOnlyList<ExcelColumnRef> Columns,
    IReadOnlyList<ExcelRowRef> Rows,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? GroupRows = null,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Groups = null,
    [property: System.Text.Json.Serialization.JsonIgnore]
    long? SheetCopyId = null)
{
    /// <summary>Row with the table name: above the groups (if any) and the header row.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int TitleRow => HeaderRow - 1 - (GroupRows ?? 0);
}

/// <summary>Block column.</summary>
/// <param name="ColumnDefId">Column definition.</param>
/// <param name="Code">Column code.</param>
/// <param name="Number">Column number in the workbook, from one.</param>
/// <param name="IsCalculated">The system calculates the column's cells - edits are rejected (<c>ECR-CELL-4221</c>).</param>
/// <param name="LookupRegistryDefId">Lookup reference book; <c>null</c> - not a lookup.</param>
/// <param name="Header">
/// ⛔ Y5-01. Fingerprint of the column header at export time (<see cref="LayoutFingerprint"/>):
/// a column inserted or deleted in Excel shifts the headers, and import rejects the table
/// instead of reading the neighbouring column's values. <c>null</c> - the workbook was exported before the field appeared.
/// </param>
/// <param name="OtherPeriod">
/// The cells of the column were kept in the rows of another period at export time (a month column of another month, a
/// column shared by the year). <c>null</c> - in the rows of the workbook's own period, or an older workbook.
/// </param>
public sealed record ExcelColumnRef(
    int ColumnDefId,
    string Code,
    int Number,
    bool IsCalculated,
    int? LookupRegistryDefId,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Header = null,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? OtherPeriod = null);

/// <summary>Block row.</summary>
/// <param name="RowKey">Row identity in the system.</param>
/// <param name="Number">Row number in the workbook, from one.</param>
/// <param name="Calc">
/// Fingerprints of the row's calculated cells at export time
/// (<see cref="CalculatedCellFingerprint"/>); <c>null</c> - the block has no
/// calculated columns or the workbook was exported before the field appeared.
/// </param>
/// <param name="Version">
/// ⛔ D1-02 (HU-13 Q1, option A). Row version (<c>rowversion</c> in Base64,
/// as in <c>IRowStore.GetRowVersionsBatchAsync</c>) at EXPORT time.
/// The import preview compares it with the current one: a row changed after export
/// by someone else is not silently overwritten with a value from the old workbook, but
/// becomes a conflict rejection (<see cref="ImportMessageKeys.RowChangedSinceExport"/>).
/// <c>null</c> - the workbook was exported before the field appeared (or the row has no version):
/// then the behaviour is the former one, "workbook against current".
/// </param>
/// <param name="Cells">
/// ⛔ AN-118 (R1-01, HU-14 Q2). Fingerprints of the row's ENTERED cells at
/// export time (<see cref="EnteredCellFingerprint"/>). In a row with a version
/// conflict only a cell the person changed in the workbook may be overwritten; one that
/// matches the fingerprint is not their edit, and someone else's newer value in it
/// stays. <c>null</c> - the block has no entered columns or the workbook was
/// exported before the field appeared: then every cell "workbook ≠
/// current" becomes a conflict, and the preview warns (<see cref="ImportMessageKeys.OutdatedWorkbook"/>).
/// </param>
/// <param name="Label">
/// ⛔ Y5-01. Fingerprint of the row label (the column right of the data columns) at
/// export time (<see cref="LayoutFingerprint"/>): a row sorted, inserted or deleted in
/// Excel shifts the labels, and import rejects the table instead of putting values into someone else's
/// row. <c>null</c> - the workbook was exported before the field appeared.
/// </param>
/// <param name="Stored">
/// Fingerprints of the values the row's cells held in the database at export time
/// (<see cref="StoredValueFingerprint"/>), only of the columns with <see cref="ExcelColumnRef.OtherPeriod"/>: such a cell
/// changes without a change of <paramref name="Version"/>. <c>null</c> - there are none, or an older workbook.
/// </param>
public sealed record ExcelRowRef(
    string RowKey,
    int Number,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Calc = null,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Version = null,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Cells = null,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Label = null,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Stored = null);
