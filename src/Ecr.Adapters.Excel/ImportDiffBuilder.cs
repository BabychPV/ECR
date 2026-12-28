using System.Globalization;
using ClosedXML.Excel;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Adapters.Excel;

/// <summary>
/// Builds a diff between the <c>.xlsx</c> workbook and the document's current data.
/// </summary>
/// <remarks>
/// ⚠ Extracted from <see cref="ExcelImporter"/> deliberately: comparison is what
/// must be verifiable without a workbook, without a database and without rights. Computing a diff and
/// applying it, mixed in one method, give code in which it is impossible to
/// verify what exactly will be rejected without applying it.
/// </remarks>
public sealed class ImportDiffBuilder
{
    /// <summary>
    /// How many changes it makes sense to show in one preview.
    /// </summary>
    /// <remarks>
    /// ⚠ Not an optimization. Ten thousand changes is not an import of edits but a replacement of the
    /// document: a person cannot review such a diff, and "confirming without
    /// looking" is exactly what the preview protects against (FR-4.3).
    ///
    /// ⛔ The ceiling is PER TABLE, and exceeding it is a refusal of the whole preview
    /// (<see cref="ImportMessageKeys.TooManyChanges"/>), not truncation to the
    /// first <see cref="MaxChanges"/> (L6-01).
    /// </remarks>
    public const int MaxChanges = 5_000;

    /// <summary>Compares a workbook block with the current data.</summary>
    /// <param name="worksheet">Workbook worksheet.</param>
    /// <param name="block">Table block from the workbook map.</param>
    /// <param name="periodKey">Workbook period; also the partition key.</param>
    /// <param name="table">Table description from the snapshot.</param>
    /// <param name="decisions">Access decisions for the slice cells.</param>
    /// <param name="lookups">Reference book record codes: <c>RegistryDefId</c> → code → <c>Id</c>.</param>
    /// <param name="rowIds">Row identifiers of this table: <c>RowKey</c> → <c>TableRow.Id</c>.</param>
    /// <param name="versions">Row versions of this table: <c>RowKey</c> → <c>rowversion</c> in Base64.</param>
    /// <param name="current">Current cell slice of this table.</param>
    /// <param name="canReadColumn">
    /// Whether the importer sees the column (<c>DocumentReadScope.CanReadColumn</c>, S6);
    /// <c>null</c> - sees all.
    /// </param>
    /// <param name="culture">
    /// User culture for a number typed in the workbook as TEXT (decision
    /// 2026-09-29, <see cref="NumberCulture"/>); <c>null</c> - Invariant.
    /// Numeric Excel cells are read as numbers and do not depend on culture.
    /// </param>
    /// <param name="unusableLookups">
    /// ⛔ Y5-03. Reference book records that apply would reject by <c>C7</c>
    /// (deleted, disabled, not in force at period end): <c>Id</c> → key of the preview
    /// refusal text; <c>null</c> - there are none (or the caller does not compute them).
    /// </param>
    /// <param name="ambiguousLookups">
    /// Permits PRMG: a group target whose bare permit number matches in several types: target → number → candidates
    /// ("number - type; ..."). Such a code is REFUSED with the list of candidates, without type priority; `null` - none.
    /// </param>
    /// <param name="hiddenLookups">
    /// C-12: codes of records the profile CANNOT choose (target → code → <c>Id</c>). Recognised only as an
    /// UNCHANGED current cell value; `null` - none.
    /// </param>
    /// <param name="otherPeriod">Columns kept now in the rows of another period; <c>null</c> - none.</param>
    /// <param name="defaults">Defaults the export writes into cells nobody filled; <c>null</c> - none.</param>
    /// <remarks>
    /// ⛔ Q-168 (phase 2 audit, performance). The method NO LONGER goes to the database
    /// itself - the caller reads <paramref name="rowIds"/>, <paramref name="versions"/> and
    /// <paramref name="current"/> with ONE batch query for
    /// ALL tables of the workbook (<c>ExcelImporter.PreviewAsync</c>), not one
    /// per each of ~90. This aligns the class with its own purpose, named in
    /// the type comment: comparison is verifiable WITHOUT a database.
    /// </remarks>
    public TableDiff Build(
        IXLWorksheet worksheet,
        ExcelTableBlock block,
        int periodKey,
        TableDef table,
        IReadOnlyDictionary<CellAddress, EditDecision> decisions,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, long>> lookups,
        IReadOnlyDictionary<string, long> rowIds,
        IReadOnlyDictionary<string, string> versions,
        IReadOnlyList<CellRecord> current,
        Func<int, bool>? canReadColumn = null,
        CultureInfo? culture = null,
        IReadOnlyDictionary<long, string>? unusableLookups = null,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>>? ambiguousLookups = null,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, long>>? hiddenLookups = null,
        IReadOnlySet<int>? otherPeriod = null,
        Ecr.Application.Recalculation.ColumnDefaultSet? defaults = null)
    {
        ArgumentNullException.ThrowIfNull(worksheet);

        culture ??= CultureInfo.InvariantCulture;
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(decisions);

        var period = new PeriodKey(periodKey);

        // ⛔ C-4 (audit 2026-11): a CELL/ROW formula (WW-02) stands in an INPUT column, and export writes it into
        // the cell (`ExcelExporter.WriteFormulas`) just like a column one - the same rule `V-10` below. Before that
        // Excel recalculated its cached value after an input edit, and `Deny(CalculatedCell)` rejected the whole
        // workbook. Formulas with a manual value (D-461) are not included here - they are handled by the `replacesFormula` branch.
        var rowKeys = new Ecr.Application.Recalculation.FormulaRowKeys();
        var formulaCells = table.Formulas
            .Where(f => !f.IsDeleted && f.Scope != FormulaScope.Column && f.ColumnDefId is not null && !f.AllowManualOverride)
            .Select(f => (RowKey: rowKeys.Of(table, f), ColumnDefId: f.ColumnDefId!.Value))
            .Where(t => t.RowKey is not null)
            .ToHashSet();

        // ⛔ CNT-1: ALL cells where export writes a formula (`ExcelExporter.WriteFormulas`: every non-deleted formula with
        // a column - a column one for all rows, another - for its own row), including D-461 formulas. A formula without a stored
        // result right there is our own, not a person's value (see the branch in the loop below).
        var systemFormulas = table.Formulas.Where(f => !f.IsDeleted && f.ColumnDefId is not null).ToList();
        var systemFormulaColumns = systemFormulas
            .Where(f => f.Scope == FormulaScope.Column)
            .Select(f => f.ColumnDefId!.Value)
            .ToHashSet();
        // The month cells of a calculation row hold methodology numbers (`MonthRowResultOverlay`), although the column takes input:
        // the file repeats what the system calculated, a newer number there is not a person's edit.
        var resultColumns = Ecr.Application.Calculations.MonthRowResultOverlay.MonthColumns(table).Values.ToHashSet();
        var resultRows = MonthColumnCalculatedRows.KeysOf(table);
        bool HoldsResult(string rowKey, ColumnDef column)
            => IsCalculated(column) || (resultColumns.Contains(column.Id) && resultRows.Contains(rowKey));
        var systemFormulaCells = systemFormulas
            .Where(f => f.Scope != FormulaScope.Column)
            .Select(f => (RowKey: rowKeys.Of(table, f), ColumnDefId: f.ColumnDefId!.Value))
            .Where(t => t.RowKey is not null)
            .ToHashSet();

        // ⛔ Y5-01 (audit 7): the map holds POSITIONS of rows and columns. Sorting,
        // inserting or deleting a row or column in Excel shifts them, and values would land
        // in other people's rows - as a change that looks like an ordinary edit. A mismatch of the row label
        // or column header with the export fingerprint - refusal of the WHOLE table, without
        // any change. The limits of the check are in `LayoutFingerprint`.
        if (LayoutFingerprint.FirstMismatch(worksheet, block) is { } moved)
        {
            return new TableDiff(
                block.TableInstanceId,
                periodKey,
                [],
                [
                    new ImportRejection(
                        moved.RowKey ?? "—", moved.ColumnCode ?? "—", "ECR-IMP-0422",
                        "Rows or columns of the table were sorted, inserted, deleted or relabelled in Excel after export: the table is not imported.",
                        table.Code, table.NameL10n, ImportMessageKeys.LayoutChanged, moved.Address),
                ],
                versions,
                []);
        }

        var byRowId = rowIds.ToDictionary(p => p.Value, p => p.Key);

        // ⚠ Cells of rows outside the key list are discarded, not collapsed
        // to a common key with an empty RowKey: two such rows would give the
        // same key and `ToDictionary` would fail on the duplicate - in the middle
        // of an import preview, on data that looks ordinary.
        var values = current
            .Where(c => byRowId.ContainsKey(c.Address.TableRowId))
            .ToDictionary(c => (byRowId[c.Address.TableRowId], c.Address.ColumnDefId));

        var columnsById = table.Columns.ToDictionary(c => c.Id);

        // ✎ D-461: table formulas that allow a manual value (from the snapshot, no queries).
        var overridePolicy = Ecr.Application.Documents.FormulaOverride.FormulaOverridePolicy.For(table);

        var changes = new List<ImportChange>();
        var rejected = new List<ImportRejection>();
        var overwritable = new List<ImportChange>();
        var hiddenDenied = new List<DeniedCellRef>();
        List<PeriodDeniedRef>? periodDenied = null;

        foreach (var row in block.Rows)
        {
            // ⛔ D1-02: the row was changed in the database AFTER the workbook export (version in the map ≠
            // the current one). A workbook without a version (exported before D1-02) - `false`,
            // the former behaviour, and the preview warns (AN-118, R1-02).
            var changedSinceExport = row.Version is { } exported
                                      && versions.TryGetValue(row.RowKey, out var now)
                                      && !string.Equals(exported, now, StringComparison.Ordinal);

            var rowDefaults = defaults?.OfRow(table.Id, row.RowKey) ?? [];

            foreach (var column in block.Columns)
            {
                if (!columnsById.TryGetValue(column.ColumnDefId, out var definition))
                {
                    continue;
                }

                var cell = worksheet.Cell(row.Number, column.Number);

                // ⚠ P3: the workbook cell address - in EVERY refusal, not only outside
                // rows (`V-10`). A person will not find the row key `R17` in Excel, but
                // the address `F23` - in one jump.
                var excelCell = cell.Address.ToString();

                // ⛔ S6 (FR-6.6): a column the user does not see - FIRST and
                // without any look at its current value. What follows is the
                // comparison with it (`Same`), and "unchanged - skip, changed -
                // refusal" answered the question "is the hidden number equal to
                // what I typed into the workbook". Now the answer depends only on the
                // workbook: empty - nothing, something typed - a rights refusal
                // (writing into a hidden column is not allowed anyway).
                if (canReadColumn is not null && !canReadColumn(definition.Id))
                {
                    // ⛔ CNT-1: without evaluating the formula - a formula without a stored result counts as typed (it
                    // is what is typed into the workbook; before that `GetString()` evaluated it to find out whether the result is empty).
                    if (!cell.IsEmpty()
                        && (ImportCellReader.IsFormulaWithoutResult(cell)
                            || ImportCellReader.Value(cell).ToString(CultureInfo.InvariantCulture).Trim().Length > 0))
                    {
                        rejected.Add(new ImportRejection(
                            row.RowKey, column.Code, "ECR-ACCS-0403",
                            $"Editing the cell is not allowed: {EditDenyReason.NoGrant}.",
                            table.Code, table.NameL10n, ImportMessageKeys.Denied(EditDenyReason.NoGrant), excelCell));
                        hiddenDenied.Add(new DeniedCellRef(row.RowKey, column.Code));
                    }

                    continue;
                }

                // ⛔ `V-10`. A formula in a calculated cell is what export ITSELF put there
                // (`ExcelExporter.WriteFormulas`), not a user value: the system will
                // calculate the cell itself anyway. Comparing its cached result (and Excel
                // recalculates it as soon as the user changes a neighbouring input cell) would mean
                // rejecting every workbook in which even one input number was changed -
                // and with "all or nothing" Apply would never
                // become available.
                if (cell.HasFormula
                    && (IsCalculated(definition) || formulaCells.Contains((row.RowKey, column.ColumnDefId))))
                {
                    continue;
                }

                // ⛔ CNT-1 (audit 2026-12): a formula without a stored result is NOT evaluated (`ImportCellReader`).
                // It stands where the system puts a formula (D-461: a formula with a manual value in an input column; export
                // writes it without a result) - this is not a person's value, like `V-10` above: skip, the system will recalculate itself.
                // Elsewhere - a cell refusal: Excel always stores the result, so such a workbook was written by a program, and
                // reading emptiness as "erase" would mean silently writing something other than what the person saw in the file.
                if (ImportCellReader.IsFormulaWithoutResult(cell))
                {
                    if (systemFormulaColumns.Contains(column.ColumnDefId)
                        || systemFormulaCells.Contains((row.RowKey, column.ColumnDefId)))
                    {
                        continue;
                    }

                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, "ECR-CELL-0422",
                        "The cell holds a formula without a saved result: open the file in Excel, save it and import again.",
                        table.Code, table.NameL10n, ImportMessageKeys.FormulaWithoutResult, excelCell));

                    continue;
                }

                var incoming = Read(cell, definition, lookups, culture);
                var existing = values.GetValueOrDefault((row.RowKey, column.ColumnDefId))?.Value;

                // ⛔ C-12 (audit 2026-11): the code of a record the profile CANNOT choose (Deny D-312, without `Registry.View`),
                // that matches the CURRENT cell value, is not a new choice but what export itself put there.
                // Before that it became an "unrecognised code" and rejected the whole workbook. Any other such code goes on
                // the usual path (`ExpectsIdentifier`, as a non-existent one): there is no record existence oracle (S18).
                if (incoming is string hiddenCode
                    && definition.DataType == CellDataType.Lookup
                    && hiddenLookups is not null
                    && definition.LookupRegistryDefId is { } hiddenTarget
                    && hiddenLookups.TryGetValue(hiddenTarget, out var hiddenCodes)
                    && hiddenCodes.TryGetValue(hiddenCode, out var hiddenId)
                    && existing?.ValueRegistryEntryId == hiddenId)
                {
                    continue;
                }

                // ⛔ `V-10`. Calculated and read-only cells are compared with
                // the current value THE SAME way as input ones, and are rejected
                // (below) only when the user CHANGED them. An unchanged
                // calculated cell of an exported workbook is skipped silently:
                // it is not an edit but a copy of what the system already holds.
                if (Same(incoming, existing, definition, culture))
                {
                    continue;
                }

                // A cell nobody filled: the file holds the default the grid shows (now, or at the time of the export), not a person's
                // value. Written, it would stay when the template changes its default.
                if (existing is null
                    && (rowDefaults.Any(d => d.ColumnDefId == column.ColumnDefId && Same(incoming, d.Value, definition, culture))
                        || (!HoldsResult(row.RowKey, definition)
                            && EnteredCellFingerprint.Unchanged(row, block.Columns, column, cell))))
                {
                    continue;
                }

                // ⚠ P1: the overlay value is a decimal up to 16 digits, while Excel stores
                // a double (~15 significant digits): an unchanged workbook would give a "change" in
                // the last digits. For a calculated column equality is with a
                // relative tolerance of 1e-12; a real edit (even 1 unit of the
                // last visible digit) is much larger.
                if (HoldsResult(row.RowKey, definition)
                    && incoming is decimal inNumber
                    && Current(existing, definition) is decimal calcNumber
                    && Math.Abs(inNumber - calcNumber) <= 1e-12m * Math.Max(1m, Math.Abs(calcNumber)))
                {
                    continue;
                }

                // ⛔ A calculated cell is rejected ALWAYS and first - even
                // if rights allow. A value written over a formula
                // disappears at the nearest recalculation, and the user will decide
                // that the system "lost" their edit (ECR-CELL-4221).
                // ⛔ Calculated status is taken from the LIVE `ColumnDef`, not from the workbook
                // map (audit 2026-09-16, §8.1). `column.IsCalculated`
                // is fixed at EXPORT time; between export and re-import
                // an admin could republish the template and make a previously
                // editable column calculated - and the preview would show the change
                // as applicable, while `ApplyAsync` would fail later.
                //
                // ✎ P3: there are two reasons for a mismatch, and they tell the person opposite things.
                // The workbook cell matches the export fingerprint - it was not touched,
                // the number was changed by the system (recalculation after export): the workbook is
                // stale, nothing to edit in it. Otherwise - the user made the edit.
                // ✎ D-461: a formula cell that CURRENTLY allows a manual value, and the access decision allowed the write precisely as
                // a manual value (right `Document.OverrideFormula`, other rules) - the workbook value becomes a manual
                // value instead of the formula ("the formula will be replaced" in the preview), not a refusal.
                // ✎ D-603: a cell bound to PI - likewise (`ViaSourceOverride`): the workbook value becomes a manual value
                // instead of PI with the reason "Excel import"; the binding permission is checked once more by the write under its row's lock.
                var replacesFormula = rowIds.TryGetValue(row.RowKey, out var overrideRowId)
                    && decisions.TryGetValue(new CellAddress(period, overrideRowId, column.ColumnDefId), out var overrideDecision)
                    && overrideDecision.IsAllowed
                    && overrideDecision.ViaFormulaOverride
                    && (incoming is null || overrideDecision.ViaSourceOverride || overridePolicy.TakesTyped(row.RowKey, definition));

                // ✎ P1 12.11 (coordinator decision): the entry in the list stays (the person sees that the workbook value will not
                // land), but it is a WARNING - `ExcelImporter.EnsureAllOrNothing` and the client (`ImportPanel.isCalculatedSkip`)
                // do not count it as a refusal, so the rest of the workbook is applied. There are no changes in the plan for this cell.
                if (HoldsResult(row.RowKey, definition) && !replacesFormula)
                {
                    var stale = CalculatedCellFingerprint.Unchanged(row, block.Columns, column, cell)
                                || EnteredCellFingerprint.Unchanged(row, block.Columns, column, cell);

                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, "ECR-CELL-4221",
                        stale
                            ? "The cell is calculated by the system and was recalculated after export: the workbook is out of date."
                            : "The cell is calculated by the system: the value from the file is not applied.",
                        table.Code, table.NameL10n,
                        stale ? ImportMessageKeys.CalculatedStale : ImportMessageKeys.Calculated,
                        excelCell));

                    continue;
                }

                // ⛔ Audit 31.10 (F1, D-461). A formula cell that can be replaced by a manual value, but in the workbook it is
                // the same as what EXPORT put there (fingerprint matched) - NOT a person's edit: the difference "workbook ≠ current" here
                // only means that the system recalculated the cell after export. Before that such a stale formula
                // result became a manual value ("Excel import"), and recalculation then bypassed it forever. Now -
                // skip, like an unchanged entered cell (AN-118, "only changed cells"): the formula keeps calculating, and
                // a `CalculatedStale` refusal here would stop the whole batch ("all or nothing") over a cell the person
                // did not touch and nobody asks to write. The fingerprint is by the column classification in the EXPORT map:
                // calculated then - `Calc`, entered (became a formula later) - `Cells`. ⚠ A workbook without fingerprints
                // (before P3/AN-118): both `Unchanged` give `false` - the mismatch, as before, counts as a person's edit
                // and becomes a manual value; the preview shows it as `replacesFormula`, so the person sees what will be replaced.
                if (replacesFormula
                    && (CalculatedCellFingerprint.Unchanged(row, block.Columns, column, cell)
                        || EnteredCellFingerprint.Unchanged(row, block.Columns, column, cell)))
                {
                    continue;
                }

                // ⛔ AN-118 (R1-01, HU-14 Q2 - "only changed cells"). In a row
                // changed after export, a cell that matches the EXPORT fingerprint
                // is not a person's edit: it is the value that stayed in the workbook
                // from the export. The difference "workbook ≠ current" in it is someone else's later
                // edit (another person, integration), and it can be neither brought back by
                // a row overwrite (AN-114), nor pinned as human
                // (`ImportOverwrite` in `HumanOriginsSql` → `KeepManual`). So -
                // no change, no conflict, no refusal: the other value stays.
                // ⚠ Without a fingerprint (workbook before AN-118) `Unchanged` gives `false`, and the
                // cell goes on the former path - a row conflict.
                //
                // The version misses a cell kept in the row of another period. There the difference itself is the sign:
                // the workbook holds what the export put, the database holds something else.
                if ((changedSinceExport || (row.Version is not null && otherPeriod?.Contains(column.ColumnDefId) == true))
                    && EnteredCellFingerprint.Unchanged(row, block.Columns, column, cell))
                {
                    continue;
                }

                // ✎ FR-9.16b (D-109): `.xlsx` import ROUNDS to `ColumnDef.Scale`
                // (`AwayFromZero`) instead of refusing, as manual entry and `PATCH` do.
                // Rounding is done in the PREVIEW: apply takes `NewValue` from the plan, so
                // "shown" and "written" are the same number, and `PATCH` accepts it
                // (`ColumnDef.ValidateValue`, item 7, already sees the rounded one). Comparison
                // with the existing one - twice: before rounding (an unchanged workbook with a historical
                // value beyond Scale does not become a "change") and after (`1.234` → `1.23`
                // with an existing `1.23` - not a change). Calculated ones are filtered out above.
                var fromFile = incoming;
                incoming = RoundToColumnScale(incoming, definition);

                // ✎ FR-9.16b: rounding is visible in the preview - the person must know that
                // a number other than the one in their workbook is written. `1.230` → `1.23`
                // does not change as a number, so it gives no mark.
                var roundedFrom = fromFile is decimal before && incoming is decimal after && before != after
                    ? fromFile
                    : null;

                if (Same(incoming, existing, definition, culture))
                {
                    continue;
                }

                if (!rowIds.TryGetValue(row.RowKey, out var rowId))
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, "ECR-ROW-0404",
                        "The document has no row with this key: import does not create rows.",
                        table.Code, table.NameL10n, ImportMessageKeys.NoRow, excelCell));

                    continue;
                }

                var address = new CellAddress(period, rowId, column.ColumnDefId);

                // ⚠ Forbidden cells are NOT applied and are shown as
                // a list (FR-4.4). Silent skipping would look like a
                // successful import after which some numbers did not change.
                //
                // ⛔ F-30: the diagnostic is in English and with a reason code, without
                // `decision.Detail`. That can be a ready Ukrainian sentence
                // ("Simulated user session ...") and it was this that travelled in the response
                // `message` next to the key. The text for the person comes from the key
                // (`deny.<reason>` - the same as in the grid tooltip).
                if (decisions.TryGetValue(address, out var decision) && !decision.IsAllowed)
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, "ECR-ACCS-0403",
                        $"Editing the cell is not allowed: {decision.Reason}.",
                        table.Code, table.NameL10n, ImportMessageKeys.Denied(decision.Reason), excelCell));

                    // ✎ P53 (human word 12.10 "all or nothing" + P2-A): a CHANGE of a value in a monthly column of ANOTHER month
                    // that is closed/submitted/approved rejects the WHOLE batch on apply (`ExcelImporter.EnsureAllOrNothing`).
                    // ⚠ Only a changed cell gets here: an unchanged one is filtered out by `Same` above and gives no noise.
                    if (decision.ColumnPeriod is { } columnPeriod
                        && columnPeriod != periodKey
                        && decision.Reason is EditDenyReason.PeriodClosed
                            or EditDenyReason.DocumentSubmitted
                            or EditDenyReason.DocumentApproved)
                    {
                        (periodDenied ??= []).Add(new PeriodDeniedRef(row.RowKey, column.Code, decision.Reason.ToString()));
                    }

                    continue;
                }

                // The page does not empty a required cell that has a value (`EnsureRequiredValuesKeptAsync`), so the file does not either; every
                // such cell is named at once.
                if (IsNothing(incoming) && definition.IsRequired && !definition.IsComputed
                    && existing is { IsEmpty: false } && !(existing.ValueString is { } kept && string.IsNullOrWhiteSpace(kept)))
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, "ECR-CELL-0422",
                        "The column needs a value: the file leaves the cell empty, the stored value stays.",
                        table.Code, table.NameL10n, ImportMessageKeys.RequiredEmptied, excelCell));

                    continue;
                }

                // ⛔ An integer part beyond the storage limit (`decimal(34,16)`, 18
                // digits) - a refusal in the PREVIEW, not a change. Otherwise it
                // would reach apply, where `CellValueReader` rejected
                // the whole batch - the user would learn about one cell at the cost of
                // refusing the whole workbook, after already agreeing to the preview.
                // Unlike the fractional tail (normalised above), there is nothing to
                // round here: the number simply does not fit.
                if (incoming is decimal number && !CellValueReader.IntegerPartFits(number))
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, CellValueReader.TypeMismatch,
                        $"The number has more than {CellValueReader.StorageIntegerDigits} digits before the decimal point: storage cannot hold it.",
                        table.Code, table.NameL10n, ImportMessageKeys.IntegerDigits, excelCell));

                    continue;
                }

                // ⛔ FR-9.16b: precision - AFTER rounding to `Scale`, by the same
                // rule as item 7 of `ColumnDef.ValidateValue` on apply.
                // Rounding may add a digit (`99.999` → `100.00` at `(4,2)`),
                // and such a number would reach `PATCH`, which rejected the whole workbook after
                // an already agreed preview. The refusal is here, for a single cell.
                if (incoming is decimal fitted
                    && definition.DataType == CellDataType.Decimal
                    && !definition.FitsPrecision(fitted))
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, CellValueReader.TypeMismatch,
                        $"The number does not fit the column precision ({definition.Precision}, scale {definition.Scale}) after rounding to the column scale.",
                        table.Code, table.NameL10n, ImportMessageKeys.Precision, excelCell));

                    continue;
                }

                // ⛔ RC5: text longer than the storage column (`ColumnDef.MaxStringLength`)
                // - a refusal in the PREVIEW for a single cell. Otherwise it became an ordinary
                // change, and apply rejected the whole batch (422), after an already
                // agreed preview.
                if (incoming is string { Length: > ColumnDef.MaxStringLength }
                    && definition.DataType == CellDataType.String)
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, CellValueReader.TypeMismatch,
                        $"The text is longer than {ColumnDef.MaxStringLength} characters: storage cannot hold it.",
                        table.Code, table.NameL10n, ImportMessageKeys.ValueTooLong, excelCell));

                    continue;
                }

                // ⛔ F-06: the type is checked by THE SAME reader as the write
                // (`CellValueReader.Read` in `PatchCellsHandler`). Before that `abc` in a
                // numeric column became an ordinary change, Apply was active, and
                // apply answered 422 "expects a number" - for the whole
                // workbook, after the person had already agreed to the preview.
                //
                // ⛔ `C1`: a string in a numeric column is what `ReadNumber`
                // deliberately did NOT read as a number (e.g. "1,234" in en-US or
                // "1,23,4"). A refusal with a diagnostic is placed here, with the same
                // key; an accepted number (e.g. "1,234.5" in en-US, "1 234,5" in
                // ru) goes on as a `decimal`, so apply (including in a background
                // job) needs no culture.
                // ⛔ Y5-03 (audit 7): a code that is not among the column's reference book records -
                // a refusal in the PREVIEW. Before that it stayed a string, and `CellValueReader.Identifier`
                // accepted a digit string as an Id: a person who saw an Id in the change list ("205 →
                // 11") and typed a number into the workbook quietly got a reference to record 11 - and
                // a typo in an Id was caught by nothing. Record codes (`EcrCode`) start with
                // a letter, so digits are never a code. An unchanged Id of an orphaned reference
                // (export writes it as a number) was filtered out by `Same` above.
                if (definition.DataType == CellDataType.Lookup && incoming is string)
                {
                    if (ambiguousLookups is not null
                        && definition.LookupRegistryDefId is { } ambiguousTarget
                        && ambiguousLookups.TryGetValue(ambiguousTarget, out var ambiguousCodes)
                        && ambiguousCodes.TryGetValue(incoming.ToString()!, out var candidates))
                    {
                        rejected.Add(new ImportRejection(
                            row.RowKey, column.Code, CellValueReader.TypeMismatch,
                            "The permit number matches several permit types of the group; write it as 'number \u2014 type'. Candidates: " + candidates + ".",
                            table.Code, table.NameL10n, ImportMessageKeys.AmbiguousPermitNumber, excelCell));

                        continue;
                    }
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, CellValueReader.TypeMismatch,
                        "No entry with this code in the column's registry.",
                        table.Code, table.NameL10n, ImportMessageKeys.ExpectsIdentifier, excelCell));

                    continue;
                }

                // ⛔ Y5-03 (C7 in the preview): a record that apply would reject
                // (`PatchCellsHandler.CheckLookupStandings` - 4223 for the WHOLE workbook, after
                // an already agreed preview) - a refusal of one cell here.
                if (definition.DataType == CellDataType.Lookup
                    && incoming is long entryId
                    && unusableLookups is not null
                    && unusableLookups.TryGetValue(entryId, out var unusable))
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, "ECR-CELL-4223",
                        "The registry entry cannot be chosen: it is deleted, switched off or not valid on the last day of the period.",
                        table.Code, table.NameL10n, unusable, excelCell));

                    continue;
                }

                if (incoming is string raw && IsNumeric(definition))
                {
                    var ambiguous = CultureNumberReader.Read(raw, culture).Kind == NumberTextKind.Ambiguous;

                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, CellValueReader.TypeMismatch,
                        ambiguous
                            ? "The value does not match the column type: ambiguous separator, the comma may be thousands or decimal."
                            : "The value does not match the column type.",
                        table.Code, table.NameL10n, ImportMessageKeys.ExpectsNumber, excelCell));

                    continue;
                }

                // F-06, the same rule for a number the reader accepts and the write does not (`ColumnDef.ValidateValue`, item 6): a
                // fraction or a number outside int32 in an integer column was an ordinary change, and Apply refused the whole workbook.
                if (definition.DataType == CellDataType.Int && IsNumberOutsideInteger(incoming, culture))
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, CellValueReader.TypeMismatch,
                        "The column takes whole numbers within the 32-bit range only.",
                        table.Code, table.NameL10n, ImportMessageKeys.ExpectsInteger, excelCell));

                    continue;
                }

                if (TypeMismatch(incoming, definition, culture) is { } mismatch)
                {
                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, CellValueReader.TypeMismatch, mismatch.Message,
                        table.Code, table.NameL10n, mismatch.MessageKey, excelCell));

                    continue;
                }

                // ⛔ D1-02 (HU-13 Q1, option A). A row changed in the database AFTER
                // the workbook export (version in the map ≠ current) is a conflict, not a
                // change. Before that the difference was counted "workbook against current", and a
                // number the person did not touch in the workbook silently brought back someone else's
                // later edit (the journal also recorded it as that person's `Import`). Preview versions
                // (`versions`) guard only the "preview → apply" window, so without the
                // EXPORT version this was not caught.
                //
                // ⚠ Here, as the last check before a change: only what would otherwise
                // be written becomes a conflict. A cell that already matches the
                // current one, a refusal, rights or type - is shown as it was.
                //
                // ⚠ A workbook without a version (exported before this change) - the former
                // behaviour. A forged version gives exactly the same, so it is not a
                // rights bypass: this check guards an honest person from someone else's edit,
                // not the system from a person.
                //
                // ✎ AN-114 (D-338, "+ overwrite flag"). A change that the
                // conflict did not let through also goes into `overwritable` - a separate
                // plan list, NOT into `changes`. Apply takes it only for a
                // row the person explicitly named (`ImportApplyRequest.OverwriteRows`).
                // ⛔ Precisely here, AFTER rights, type and bounds: only what has passed all
                // other checks gets into the list, so the overwrite flag
                // bypasses no other refusal - they are simply not in the list.
                // ⛔ AN-118: and only cells that the person CHANGED in the workbook relative to
                // export - unchanged ones were filtered out above (`EnteredCellFingerprint`),
                // so a row overwrite writes only their edits.
                //
                // The same for one cell: the row is as it was, but the cell is kept in another period's row and holds
                // another value now.
                if (changedSinceExport || StoredValueFingerprint.Changed(row, block.Columns, column, existing))
                {
                    // ⛔ R1-05: a conflicting cell also counts toward the ceiling - it goes into both `Rejected` and `Overwritable`, and
                    // the `continue` below bypassed the `MaxChanges` check: a 3000 x 15 table after integration (which raises row
                    // versions) gave 45 000 entries in each of the two lists, i.e. a response of tens of MB.
                    if (changes.Count + overwritable.Count >= MaxChanges)
                    {
                        throw TooManyChanges(table);
                    }

                    rejected.Add(new ImportRejection(
                        row.RowKey, column.Code, "ECR-CELL-0409",
                        "The row was changed after the workbook was exported: the value from the file is not applied.",
                        table.Code, table.NameL10n, ImportMessageKeys.RowChangedSinceExport, excelCell));

                    overwritable.Add(new ImportChange(
                        row.RowKey, column.Code, Display(existing, definition), incoming, table.Code, table.NameL10n,
                        roundedFrom)
                    {
                        ReplacesFormula = replacesFormula,
                    });

                    continue;
                }

                // ⛔ L6-01 (audit 2026-10-03, DAT-05 "all or nothing"). Before that there
                // was a `break` of ONLY the inner loop at the 5000th change: the rest of the
                // workbook was silently dropped, the plan for Apply held the first 5000, and
                // Apply answered with success. Now a change over the ceiling is a refusal of
                // the whole preview: the plan is not saved, nothing to apply.
                if (changes.Count + overwritable.Count >= MaxChanges)
                {
                    throw TooManyChanges(table);
                }

                changes.Add(new ImportChange(
                    row.RowKey, column.Code, Display(existing, definition), incoming, table.Code, table.NameL10n,
                    roundedFrom)
                {
                    ReplacesFormula = replacesFormula,
                });
            }
        }

        return new TableDiff(block.TableInstanceId, periodKey, changes, rejected, versions, overwritable, hiddenDenied, periodDenied);
    }

    /// <summary>An empty cell or a blank text.</summary>
    private static bool IsNothing(object? incoming) => incoming is null || (incoming is string text && string.IsNullOrWhiteSpace(text));

    /// <summary>
    /// Refusal of the record reader for a workbook value; <c>null</c> - the value
    /// will go into the cell.
    /// </summary>
    /// <remarks>
    /// ⚠ The refusal key is the IMPORT one (<see cref="ImportMessageKeys.TypeMismatch"/>):
    /// the reader's key carries 'Column "{columnCode}"' in its text, while a preview list row
    /// already has the column as a separate column and passes no substitutions.
    /// </remarks>
    private static (string Message, string? MessageKey)? TypeMismatch(
        object? incoming, ColumnDef definition, CultureInfo culture)
    {
        try
        {
            _ = CellValueReader.Read(incoming, definition, culture);

            return null;
        }
        catch (Ecr.Application.Errors.BusinessRuleException error)
            when (string.Equals(error.ErrorCode, CellValueReader.TypeMismatch, StringComparison.Ordinal))
        {
            var readerKey = error.Details?.GetValueOrDefault("messageKey") as string;

            // T2-13: a catalog key is not used in human text - it is carried by a separate messageKey field.
            return ("The value does not match the column type.",
                    ImportMessageKeys.TypeMismatch(readerKey));
        }
    }

    /// <summary>Reads a workbook value in a form suitable for <c>PatchCell</c>.</summary>
    /// <remarks>
    /// ⚠ The type is dictated by <c>ColumnDef</c>, not by what Excel considers the cell content.
    /// Excel readily gives a number as text and vice versa, and trusting it
    /// turns a numeric column into a text one silently.
    /// </remarks>
    private static object? Read(
        IXLCell cell,
        ColumnDef definition,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, long>> lookups,
        CultureInfo culture)
    {
        if (cell.IsEmpty())
        {
            return null;
        }

        // ⛔ CNT-1: below - only the value from the file (`ImportCellReader`), no `GetString()`, `TryGetValue` or `DataType`
        // of the cell itself: each of them evaluates a formula without a stored result.
        // The text never depends on the culture of the server: a time with a fraction of a second in a text column was stored as
        // `0:00:01,5` or `0:00:01.5` by the API machine (`ExcelServerCultureTests`).
        var value = ImportCellReader.Value(cell);
        var raw = value.ToString(CultureInfo.InvariantCulture);
        var text = raw.Trim();

        switch (definition.DataType)
        {
            // ✎ 2026-09-29: an integer typed as text with digit grouping ("1 234",
            // "1,234" in en-US) - by the user's culture, and then already an `int`:
            // apply (possibly in a background job) needs no culture.
            //
            // ⛔ Y5-08: an integer OUTSIDE int32 (5 000 000 000: litres, tenge) - a legitimate Int column value: storage is
            // `ValueNumeric decimal(34,16)`, and `ColumnDef.ValidateValue` checks only integrality. Before that it
            // stayed a STRING, and `Same` for Int compares only number with number, so an unchanged workbook gave a phantom
            // "change" `5000000000 → "5000000000"` on every import (preview, D1-02 conflicts, change ceiling).
            // Now such a number is read as a `decimal` (as a digit string before - within int32 it stays an `int`).
            case CellDataType.Int:
                if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
                {
                    return integer;
                }

                return ReadNumber(value, text, culture) is { } whole && decimal.Truncate(whole) == whole
                    ? (whole is >= int.MinValue and <= int.MaxValue ? (object)(int)whole : whole)
                    : text;

            // ⛔ `V-10`: calculated columns (`Formula`, `Calculated`) hold a
            // NUMBER (`ValueNumeric`) and are exported as a number - and are read the same
            // way. Before that they fell into `default` and were read as text, so
            // `Same()` compared "10" with `ValueString`, which they do not have, and
            // EVERY non-empty calculated cell of an unchanged workbook became
            // a refusal.
            case CellDataType.Decimal or CellDataType.Formula or CellDataType.Calculated:
                // ⛔ `U-23`: Excel's binary tail is normalised HERE, explicitly and
                // before the preview, not silently in storage. `0.1 + 0.2` in a sheet is
                // `0.30000000000000004` (17 digits), while storage holds 16
                // (`CellValueReader.StorageScale`). The server rejects manual entry with
                // such a tail, so without this step one such
                // cell would bring down apply of the whole workbook. Here rounding is only
                // to the STORAGE scale - exactly what storage would discard anyway;
                // rounding to the column's `ColumnDef.Scale` is done by `Build`
                // (`RoundToColumnScale`, FR-9.16b). The rounded value
                // is visible in the preview as "new", and it is what will be written and
                // get into the journal.
                return ReadNumber(value, text, culture) is { } number
                    ? decimal.Round(number, CellValueReader.StorageScale, MidpointRounding.AwayFromZero)
                    : text;

            case CellDataType.Bool:
                return bool.TryParse(text, out var flag) ? flag : text;

            case CellDataType.Date:
                // ⛔ Text is parsed through `CellDateParser`, not a bare
                // `DateTime.TryParse(…, InvariantCulture, …)` (audit
                // 2026-09-16, §8.2): InvariantCulture reads `M.d.yyyy`, so
                // `"1.4.2024"` became 4 JANUARY, not 1 April. A Ukrainian user
                // entering a date in the natural order `d.MM.yyyy` (usual when
                // copying or typing by hand into a non-Excel-native Date cell)
                // silently got a wrong date without a warning - and this is the
                // measurement date that determines the reporting period. The same is fixed in
                // `CellValueReader`: one parse for both input paths.
                return value.TryConvert(out DateTime date)
                    ? date
                    : Ecr.Domain.Services.CellDateParser.TryParse(text, out var parsed)
                        ? parsed
                        : text;

            case CellDataType.Lookup:
                // The code is turned back into an identifier here: further along the write path
                // a code means nothing, and an unrecognised code must stay
                // visible, not turn into zero.
                //
                // ⛔ The reference book is taken from the LIVE `ColumnDef`, not from the workbook
                // map (audit §8.1). A stale `column.LookupRegistryDefId` from
                // export time that by chance matched ANOTHER reference book in the
                // snapshot quietly resolved a user-typed code into an entity of a
                // FOREIGN reference book - without an error, with wrong data in the database.
                //
                // ⛔ `C1`: a code that lies in the workbook as a NUMBER (1.5) is taken
                // by invariant formatting, not `GetString()`: that formats a
                // `double` with the SERVER's current culture, and on uk-UA "1.5" became
                // "1,5" - a code that is not in the reference book.
                var code = LookupCode(value, text);

                return definition.LookupRegistryDefId is { } registryId
                       && lookups.TryGetValue(registryId, out var entries)
                       && entries.TryGetValue(code, out var entryId)
                    ? entryId
                    : code;

            case CellDataType.Unit:
                // ⛔ Explicit Unit branch (audit 2026-09-16, §8.3). A Unit value
                // lives in `ValueUnitId` - a number - and without this branch it fell into
                // `default` and was read as TEXT. Together with the same gap in
                // `Same()` this gave "changed" on EVERY non-empty Unit cell of
                // every import, even when re-importing an unchanged
                // export: the preview got cluttered, and trusting it
                // became impossible.
                return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unitId)
                    ? unitId
                    : text;

            default:
                // ⛔ Y5-05 (audit 7): text AS IN THE WORKBOOK, without `Trim()`. Neither the grid nor PATCH
                // trims text, so the database can hold values with a space at the edge
                // ("LLP Alpha "), and export writes them exactly. Trimming on read gave, on an
                // unchanged workbook, a "change" `"LLP Alpha " → "LLP Alpha"` (invisible
                // on screen), and Apply quietly rewrote the text. A string of only spaces is
                // emptiness, as in the fingerprints (`CalculatedCellFingerprint.Canonical`);
                // `Same` treats it as equal to the same (or an empty) current one.
                //
                // ⛔ Y5-06 (C1 tail): a NUMBER in a text column (Excel turned the typed
                // "12.50" into one) - by invariant shortest formatting, like the code in `LookupCode`, not
                // `GetString()`: that formats a double with the SERVER's culture, and on a ru/uk/kk server
                // "12,5" went into the database, and on en - "12.5". The value does not depend on the API machine.
                if (value.Type == XLDataType.Number)
                {
                    return LookupCode(value, text);
                }

                // ⛔ Z3-05 (Y5-06 tail): `1.04.2024` or `2024-04-01` typed into a text column Excel turns into a
                // DATE, and `GetString()` formats it with the SERVER process culture (`01.04.2024 00:00:00` on ru/kk,
                // `4/1/2024 12:00:00 AM` on en): a long string with a time went into the database, dependent on the API machine. A date -
                // by invariant formatting, like the number above: a day without time - `yyyy-MM-dd`, with time - `yyyy-MM-dd HH:mm:ss`.
                if (value.Type == XLDataType.DateTime && value.TryConvert(out DateTime typed))
                {
                    return typed.TimeOfDay == TimeSpan.Zero
                        ? typed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                        : typed.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                }

                return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
    }

    /// <summary>Number from a fractional column cell; <c>null</c> - not a number.</summary>
    /// <remarks>
    /// ⛔ Audit `C1`. A numeric cell is taken AS A NUMBER, not via
    /// <c>cell.GetString()</c>: that formats <c>double</c> with the CURRENT culture, and
    /// on a uk-UA server 12.5 became "12,5", and parsing under Invariant with
    /// <c>AllowThousands</c> read the comma as a thousands separator - 125 went into the database.
    ///
    /// ⚠ Not <c>(decimal)double</c>: that rounds to 15 significant digits, while Excel
    /// stores 17. A round-trip <c>"R"</c> under Invariant gives the shortest string that
    /// returns exactly the same <c>double</c> - i.e. the same as the text path
    /// on a server with a dot gave before, only without culture dependence.
    /// It needs <c>AllowExponent</c>: 0.00001 is "1E-05".
    ///
    /// ⚠ A text cell stays on text parsing, and
    /// <c>NumberStyles.Number</c> got <c>AllowExponent</c> added: "1E-05" typed
    /// as text is an unambiguous number, and a refusal on it is false.
    /// </remarks>
    private static decimal? ReadNumber(XLCellValue value, string text, CultureInfo culture)
    {
        if (value.Type == XLDataType.Number)
        {
            var raw = value.GetNumber();

            return double.IsFinite(raw)
                   && decimal.TryParse(
                       raw.ToString("R", CultureInfo.InvariantCulture),
                       NumberStyles.Float, CultureInfo.InvariantCulture, out var exact)
                ? exact
                : null;
        }

        // ✎ 2026-09-29 (human decision): a text cell is read by the
        // USER's culture, not by the rule "the workbook has no locale" -
        // "1,234" in ru is 1.234, in en-US it is ambiguous (refusal);
        // "1.234,5" in en-US is a refusal. The rules are in `CultureNumberReader`.
        return CultureNumberReader.Read(text, culture) is { Kind: NumberTextKind.Number, Value: var parsed }
            ? parsed
            : null;
    }

    /// <summary>
    /// Cell text for a reference book record code and a text column (Y5-06): a number -
    /// by invariant formatting, text - as is.
    /// </summary>
    private static string LookupCode(XLCellValue value, string text)
    {
        if (value.Type != XLDataType.Number)
        {
            return text;
        }

        var raw = value.GetNumber();

        return double.IsFinite(raw) ? raw.ToString("R", CultureInfo.InvariantCulture) : text;
    }

    /// <summary>A number that <see cref="Read"/> could not return as an <c>int</c>: a fraction (kept as text) or outside int32.</summary>
    private static bool IsNumberOutsideInteger(object? incoming, CultureInfo culture)
        => incoming is decimal
           || (incoming is string text && CultureNumberReader.Read(text, culture).Kind == NumberTextKind.Number);

    /// <summary>The column holds a number (<c>ValueNumeric</c>).</summary>
    private static bool IsNumeric(ColumnDef definition)
        => definition.DataType is CellDataType.Decimal or CellDataType.Formula or CellDataType.Calculated;

    /// <summary>
    /// Rounds a workbook number to the column's <see cref="ColumnDef.Scale"/>
    /// (FR-9.16b); returns everything else as is.
    /// </summary>
    /// <remarks>
    /// ⚠ Only <see cref="CellDataType.Decimal"/> - the same as item 7 of
    /// <c>ColumnDef.ValidateValue</c>, which rejects manual entry. The rule
    /// is the same (<c>AwayFromZero</c>), so the result is guaranteed to pass this
    /// check. <c>Scale</c> ≥ the storage scale rounds nothing (the number is already
    /// normalised in <c>Read</c>) and is not passed to <c>decimal.Round</c> -
    /// that does not accept more than 28. Rounding an already normalised to 16 digits
    /// number gives something different only in a tail of 17+ digits, which a workbook never has.
    /// </remarks>
    private static object? RoundToColumnScale(object? value, ColumnDef definition)
        => value is decimal number
           && definition.DataType == CellDataType.Decimal
           && definition.Scale is { } scale
           && scale < CellValueReader.StorageScale
            ? decimal.Round(number, scale, MidpointRounding.AwayFromZero)
            : value;

    /// <summary>Whether the system calculates the cells of this column - by the LIVE definition.</summary>
    /// <remarks>
    /// ⚠ The same rule as in <c>ExcelExporter.IsCalculated</c>, and deliberately the
    /// same: the diff preview and export must answer the question
    /// "can this cell be edited" identically. A difference between them is either a rejected
    /// edit the user considered applicable, or the reverse.
    /// </remarks>
    private static bool IsCalculated(ColumnDef column)
        => column.DataType is CellDataType.Formula or CellDataType.Calculated || column.IsReadOnly;

    /// <summary>Rounding to 15 significant digits - the precision of Excel's double.</summary>
    internal static decimal RoundSignificant(decimal value)
    {
        if (value == 0m)
        {
            return 0m;
        }

        var magnitude = (int)Math.Floor(Math.Log10((double)Math.Abs(value))) + 1;
        var scale = Math.Clamp(15 - magnitude, 0, 28);

        return decimal.Round(value, scale, MidpointRounding.AwayFromZero);
    }

    /// <summary>Whether the value from the file matches what is already recorded.</summary>
    /// <remarks>
    /// ⛔ `V-10`. Compared with <see cref="Current"/> - the same value that
    /// export puts into the workbook (<c>ExcelExporter.WriteValue</c> takes the field BY the column
    /// type), not with the whole <see cref="CellValueData"/>. Otherwise a cell that
    /// is non-empty in the database and empty in the workbook (an empty string <c>''</c>, or a number in
    /// a date column) gave a "change" on an unchanged workbook - the phantom
    /// <c>R4 C1 '' → —</c> on DOC-000001.
    /// </remarks>
    private static bool Same(object? incoming, CellValueData? existing, ColumnDef definition, CultureInfo culture)
    {
        var current = Current(existing, definition);

        if (incoming is string { Length: 0 })
        {
            incoming = null;
        }

        // ⛔ Y5-05: current text of only spaces (as a string it occurs only in a text
        // column - `Current`) and an empty or "blank" workbook cell are both "nothing"
        // for a person. Otherwise importing an unchanged workbook would erase such a string.
        if (incoming is null && current is string spaces && string.IsNullOrWhiteSpace(spaces))
        {
            return true;
        }

        if (current is null || incoming is null)
        {
            return current is null && incoming is null;
        }

        return definition.DataType switch
        {
            // ⚠ Int - exact. Decimal/Formula/Calculated - equality is also to 15
            // significant digits: Excel holds a double, so a 16-digit database tail
            // (`8.1234567890123440`) in the workbook becomes `8.12345678901234` (P2).
            // An edit in the 15th significant digit and above stays a change.
            CellDataType.Int =>
                current is decimal intNumber
                && (incoming is decimal di ? intNumber == di : incoming is int ii && intNumber == ii),
            // ⛔ P1 (Audit-2, doc 96, 12.11): a text formula result that LOOKS like a number ("6975" from REGFIELD,
            // "720" from the monthly String column `OperatingTimeReleaseOnColdVentYesNo_Mnn`) is written by export as text, and
            // `Read` for a numeric column parses the text into `decimal` - and a string against a number gave "not the same" on an
            // unchanged workbook (`importCalculatedStale` for the whole workbook). The same parse of the stored text by the same
            // reader (`CultureNumberReader`, user culture, storage scale) - equality of an unchanged workbook.
            CellDataType.Decimal or CellDataType.Formula or CellDataType.Calculated =>
                current is string calculatedText
                    ? string.Equals(calculatedText, incoming as string, StringComparison.Ordinal) // AN-144
                      || (incoming is decimal fromText && TextAsNumber(calculatedText, culture) == fromText)
                    : current is decimal number
                      && (incoming is decimal d ? number == d || RoundSignificant(number) == RoundSignificant(d)
                          : incoming is int i && number == i),
            CellDataType.Bool => incoming is bool b && current is bool flag && flag == b,
            CellDataType.Date => incoming is DateTime t && current is DateTime date && date == t,
            // ⛔ Y5-03: an orphaned reference (the record is not among the column's reference book codes)
            // export writes as an Id number; unchanged it comes back as the same digit string -
            // this is not a change, and not an "unrecognised code".
            CellDataType.Lookup => incoming is long id
                ? current is long entry && entry == id
                : incoming is string orphan && current is long stored
                  && string.Equals(orphan, stored.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal),

            // ⛔ Unit is compared by `ValueUnitId` (audit §8.3). Without this branch
            // the comparison went through `ValueString`, which for a Unit cell is
            // ALWAYS `null` - so `Same()` returned `false` for any
            // non-empty Unit cell, and each of them was marked changed.
            CellDataType.Unit => incoming is int unitId && current is int unit && unit == unitId,

            _ => string.Equals(current as string, incoming as string, StringComparison.Ordinal),
        };
    }

    /// <summary>
    /// Stored text formula result read as a number by THE SAME rule as a text workbook cell in
    /// <see cref="Read"/> (trimming, <see cref="CultureNumberReader"/>, storage scale); <c>null</c> - not a number.
    /// </summary>
    private static decimal? TextAsNumber(string text, CultureInfo culture)
        => CultureNumberReader.Read(text.Trim(), culture) is { Kind: NumberTextKind.Number, Value: var parsed }
            ? decimal.Round(parsed, CellValueReader.StorageScale, MidpointRounding.AwayFromZero)
            : null;

    /// <summary>
    /// Current cell value in the form in which the workbook sees it: the field by the
    /// column TYPE; an empty string and a missing field - <c>null</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ An empty string and an absent value are the same for a person, and
    /// Excel cannot tell them apart at all: an empty workbook cell comes back
    /// as "nothing", not as <c>''</c>.
    /// </remarks>
    private static object? Current(CellValueData? value, ColumnDef definition)
    {
        if (value is null || value.IsEmpty)
        {
            return null;
        }

        return definition.DataType switch
        {
            CellDataType.Int or CellDataType.Decimal => value.ValueNumeric,

            // ✎ AN-144: the text result of a calculated column (`ValueString`, "No - Нет", Land_NAE) is written by export
            // as a string (`ExcelExporter.WriteValue`); without this branch the current value was `null`, and an unchanged export
            // gave `ECR-CELL-4221 importCalculatedStale` on every such cell.
            CellDataType.Formula or CellDataType.Calculated
                => value.ValueNumeric ?? (object?)(string.IsNullOrEmpty(value.ValueString) ? null : value.ValueString),
            CellDataType.Bool => value.ValueBool,
            CellDataType.Date => value.ValueDate,
            CellDataType.Lookup => value.ValueRegistryEntryId,
            CellDataType.Unit => value.ValueUnitId,
            _ => string.IsNullOrEmpty(value.ValueString) ? null : value.ValueString,
        };
    }

    /// <summary>Preview refusal: the workbook table has more changes than <see cref="MaxChanges"/>.</summary>
    private static BusinessRuleException TooManyChanges(TableDef table)
        => new(
            "ECR-IMP-0422",
            $"More than {MaxChanges} changes in table {table.Code}: the import is refused as a whole.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = ImportMessageKeys.TooManyChanges,
                ["tableCode"] = table.Code,
                ["tableName"] = table.NameL10n,
                ["maxChanges"] = MaxChanges,
            });

    /// <summary>Current value in a form suitable for display in the change list.</summary>
    private static object? Display(CellValueData? value, ColumnDef definition) => Current(value, definition);
}

/// <summary>Diff of one table.</summary>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="Changes">What will change.</param>
/// <param name="Rejected">What is rejected and why.</param>
/// <param name="RowVersions">
/// Row versions at preview time - they are used to check whether
/// someone changed the data between preview and apply.
/// </param>
/// <param name="Overwritable">
/// ✎ AN-114 (D-338). Changes that did not get into <paramref name="Changes"/> only
/// because of the "row changed after export" conflict (<see cref="ImportMessageKeys.RowChangedSinceExport"/>):
/// they passed all other checks. Applied only for rows the
/// person explicitly marked "overwrite"; without the mark - as in AN-103, not at all.
/// <c>null</c> - a plan saved before this change.
/// </param>
/// <param name="HiddenDenied">
/// ✎ RC21 (EA-6, "all or nothing"). Cells of <paramref name="Rejected"/> with a rights refusal that stand in
/// columns the user does NOT see (S6): they stay in the preview refusal list, but the apply
/// refusal does not name them - it only counts. <c>null</c> - a plan from before this change.
/// </param>
/// <param name="PeriodDenied">
/// ✎ P53. Changed cells of monthly columns of ANOTHER month (<c>MonthsInColumns</c>), rejected by the state of THIS month
/// (closed / submitted / approved): they reject the whole batch on apply. Unchanged ones do not get here.
/// <c>null</c> - there are none (or a plan from before this change).
/// </param>
/// <param name="Splits">
/// fx-import-split-month: changes of cells whose value is divided between permits, taken out of <paramref name="Changes"/> and
/// <paramref name="Overwritable"/>. Written only for a cell the person marked. <c>null</c> - there are none.
/// </param>
public sealed record TableDiff(
    long TableInstanceId,
    int PeriodKey,
    IReadOnlyList<ImportChange> Changes,
    IReadOnlyList<ImportRejection> Rejected,
    IReadOnlyDictionary<string, string> RowVersions,
    IReadOnlyList<ImportChange>? Overwritable = null,
    IReadOnlyList<DeniedCellRef>? HiddenDenied = null,
    IReadOnlyList<PeriodDeniedRef>? PeriodDenied = null,
    IReadOnlyList<SplitChange>? Splits = null);

/// <summary>A change over a value divided between permits.</summary>
/// <param name="Change">The change as it would be without the split.</param>
/// <param name="Parts">The parts the preview showed: the apply refuses (409) when they are different by then.</param>
/// <param name="ChangedSinceExport">The row was changed after the export: a marked cell goes to the journal as an overwrite.</param>
/// <param name="TableDefId">Table.</param>
/// <param name="SheetCopyId">Sheet copy; <c>null</c> - a sheet without copies.</param>
/// <param name="PartsHidden">The person may not see the permits of the table: only the cell is named, nothing can be marked.</param>
/// <param name="ExcelCell">Address of the cell in the workbook.</param>
public sealed record SplitChange(
    ImportChange Change, IReadOnlyList<ImportSplitPart> Parts, bool ChangedSinceExport, int TableDefId, long? SheetCopyId,
    bool PartsHidden = false, string? ExcelCell = null)
{
    /// <summary>Only an empty workbook cell can replace a split: one number does not say which permit it belongs to.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanReplace => Change.IsEmptied && !PartsHidden;

    /// <summary>The part values by their numbers, as the write path compares them.</summary>
    public IReadOnlyList<decimal?> PartValues()
    {
        var values = new decimal?[Parts.Count == 0 ? 0 : Parts.Max(p => p.PartNo)];
        foreach (var part in Parts)
        {
            values[part.PartNo - 1] = part.Value;
        }

        return values;
    }
}

/// <summary>A changed cell rejected by the period state of its monthly column (P53): row, column, reason (<c>EditDenyReason</c>).</summary>
/// <param name="RowKey">Row.</param>
/// <param name="ColumnCode">Column.</param>
/// <param name="Reason">Refusal reason (<c>PeriodClosed</c> / <c>DocumentSubmitted</c> / <c>DocumentApproved</c>).</param>
public sealed record PeriodDeniedRef(string RowKey, string ColumnCode, string Reason);

/// <summary>Cell address in the import plan: table row and column.</summary>
/// <param name="RowKey">Row.</param>
/// <param name="ColumnCode">Column.</param>
public sealed record DeniedCellRef(string RowKey, string ColumnCode);

/// <summary>
/// Catalog keys of import preview refusal texts (D-95, `V-10`).
/// </summary>
/// <remarks>
/// ⚠ One place for both adapter classes (<see cref="ImportDiffBuilder"/> and
/// <see cref="ExcelImporter"/>): the string for each key lives in <c>09-seed.sql</c>,
/// and the client lists them as literals (<c>ImportPanel.rejectionText</c>).
/// </remarks>
public static class ImportMessageKeys
{
    /// <summary>
    /// ⛔ AN-118 (R1-02). Preview warning (<c>ImportPreview.Warnings</c>):
    /// the workbook was exported before the map began to carry row versions and fingerprints of
    /// entered cells. Values the person did not touch in the workbook the preview does not
    /// tell from their edits, so they may bring back newer values of others.
    /// </summary>
    public const string OutdatedWorkbook = "import.outdatedWorkbook";

    /// <summary>
    /// Preview warning: the workbook was exported before the map began to note the values kept in the rows of other periods,
    /// and changes such cells. Whether somebody else has changed them since the export cannot be told.
    /// </summary>
    public const string OtherPeriodsNotCompared = "import.otherPeriodsNotCompared";

    /// <summary>The system calculates the cell, and the user changed its value.</summary>
    public const string Calculated = "err.ECR-CELL-4221.importCalculated";

    /// <summary>
    /// The system calculates the cell, the workbook was not changed, but the system was recalculated after
    /// export - the workbook is stale (P3).
    /// </summary>
    public const string CalculatedStale = "err.ECR-CELL-4221.importCalculatedStale";

    /// <summary>
    /// ✎ P1 12.11: a calculated cell (<see cref="Calculated"/>, <see cref="CalculatedStale"/>) - a preview
    /// warning: the workbook value is not applied, but this does not stop applying the rest of the workbook.
    /// </summary>
    /// <param name="messageKey">Preview refusal key.</param>
    /// <returns><c>true</c> - a calculated cell warning.</returns>
    public static bool IsCalculatedSkip(string? messageKey)
        => string.Equals(messageKey, Calculated, StringComparison.Ordinal)
           || string.Equals(messageKey, CalculatedStale, StringComparison.Ordinal);

    /// <summary>
    /// The row was changed in the database after the workbook export, and the person set a different value
    /// in it in the workbook - a conflict, not an overwrite of someone else's edit (D1-02).
    /// </summary>
    public const string RowChangedSinceExport = "err.ECR-CELL-0409.importRowChangedSinceExport";

    /// <summary>No row with the key from the file in the document.</summary>
    public const string NoRow = "err.ECR-ROW-0404.importNoRow";

    /// <summary>The value stands outside the table rows (under it or in a table without rows).</summary>
    public const string OutsideRows = "err.ECR-ROW-0404.importOutsideRows";

    /// <summary>The integer part of the number does not fit in storage.</summary>
    public const string IntegerDigits = "err.ECR-CELL-0422.importIntegerDigits";

    /// <summary>The number after rounding to <c>Scale</c> does not fit the column's <c>Precision</c> (FR-9.16b).</summary>
    public const string Precision = "err.ECR-CELL-0422.importPrecision";

    /// <summary>Text from the workbook is longer than the storage column (<c>ColumnDef.MaxStringLength</c>).</summary>
    public const string ValueTooLong = "err.ECR-CELL-0422.importValueTooLong";

    /// <summary>No table instance from the file in the document for this period.</summary>
    public const string InstanceMissing = "err.ECR-IMP-0422.importInstanceMissing";

    /// <summary>The table from the file is not in the current template version.</summary>
    public const string TableMissing = "err.ECR-IMP-0422.importTableMissing";

    /// <summary>
    /// The table sheet is not in the workbook: it was renamed or deleted after export (Y5-04).
    /// </summary>
    public const string SheetMissing = "err.ECR-IMP-0422.importSheetMissing";

    /// <summary>
    /// Row labels or column headers of the table do not match the export: rows or
    /// columns in Excel were sorted, inserted, deleted or renamed (Y5-01).
    /// </summary>
    public const string LayoutChanged = "err.ECR-IMP-0422.importLayoutChanged";

    /// <summary>The reference book record from the workbook is deleted (Y5-03, reason C7 in the preview).</summary>
    public const string LookupDeleted = "err.ECR-CELL-4223.importDeletedEntry";

    /// <summary>The reference book record from the workbook is disabled (Y5-03, reason C7 in the preview).</summary>
    public const string LookupInactive = "err.ECR-CELL-4223.importInactiveEntry";

    /// <summary>
    /// The reference book record from the workbook is not in force on the last day of the period (Y5-03, reason C7 in the preview).
    /// </summary>
    public const string LookupNotValidOnDate = "err.ECR-CELL-4223.importEntryNotValidOnDate";

    /// <summary>
    /// The workbook table has more changes than <see cref="ImportDiffBuilder.MaxChanges"/> -
    /// refusal of the whole preview (L6-01), not silent truncation.
    /// </summary>
    public const string TooManyChanges = "err.ECR-IMP-0422.importTooManyChanges";

    /// <summary>The edit is forbidden by rights or state - the same text as in the grid tooltip.</summary>
    public static string Denied(EditDenyReason reason) => $"deny.{reason}";

    /// <summary>The workbook value cannot be read as a number (F-06).</summary>
    public const string ExpectsNumber = "err.ECR-CELL-0422.importExpectsNumber";

    /// <summary>
    /// The cell holds a formula without a stored result: import does not evaluate formulas (CNT-1), and Excel always stores the result
    /// - the file must be opened and saved in Excel.
    /// </summary>
    public const string FormulaWithoutResult = "err.ECR-CELL-0422.importFormulaWithoutResult";

    /// <summary>The file leaves a cell of a required column empty that has a value.</summary>
    public const string RequiredEmptied = "err.ECR-CELL-0422.importRequiredEmptied";

    /// <summary>A fraction or a number outside int32 in an integer column.</summary>
    public const string ExpectsInteger = "err.ECR-CELL-0422.importExpectsInteger";

    /// <summary>The workbook value cannot be read as true/false.</summary>
    public const string ExpectsBoolean = "err.ECR-CELL-0422.importExpectsBoolean";

    /// <summary>The workbook value cannot be read as a date.</summary>
    public const string ExpectsDate = "err.ECR-CELL-0422.importExpectsDate";

    /// <summary>A workbook date with day or month first, whose order cannot be determined (Z3-02).</summary>
    public const string AmbiguousDate = "err.ECR-CELL-0422.importAmbiguousDate";

    /// <summary>The workbook code was not found among the column's reference book records (or units).</summary>
    public const string ExpectsIdentifier = "err.ECR-CELL-0422.importExpectsIdentifier";

    /// <summary>The permit number from the workbook matches in several group types: a "number - type" label is needed (PRMG).</summary>
    public const string AmbiguousPermitNumber = "err.ECR-CELL-0422.importAmbiguousPermitNumber";

    /// <summary>The workbook code was not found among measurement units (Unit column).</summary>
    public const string ExpectsUnit = "err.ECR-CELL-0422.importExpectsUnit";

    /// <summary>Import key for a record reader refusal by the reader's own key.</summary>
    /// <param name="readerKey"><c>messageKey</c> of the <c>CellValueReader</c> refusal.</param>
    /// <remarks>
    /// ⚠ An unknown reader key (a new check there) stays as is - the client
    /// will show a generic "cell rejected": better a less precise text than
    /// a silent change on which Apply fails for the whole workbook.
    /// </remarks>
    public static string? TypeMismatch(string? readerKey) => readerKey switch
    {
        "err.ECR-CELL-0422.expectsNumber" => ExpectsNumber,
        "err.ECR-CELL-0422.expectsBoolean" => ExpectsBoolean,
        "err.ECR-CELL-0422.expectsDate" => ExpectsDate,
        CellValueReader.AmbiguousDateMessageKey => AmbiguousDate,
        "err.ECR-CELL-0422.expectsIdentifier" => ExpectsIdentifier,
        "err.ECR-CELL-0422.expectsUnitIdentifier" => ExpectsUnit,
        "err.ECR-CELL-0422.tooManyIntegerDigits" => IntegerDigits,
        _ => readerKey,
    };
}
