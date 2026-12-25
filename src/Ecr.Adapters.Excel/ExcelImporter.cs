using System.Text.Json;
using ClosedXML.Excel;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Permits.History;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Adapters.Excel;

/// <summary>
/// Import from <c>.xlsx</c> - **always** through a diff preview (FR-4.3).
/// </summary>
/// <remarks>
/// Import without a preview is a way to quietly overwrite someone else's work.
/// So applying is split into two steps, and between them the user sees
/// exactly what will change, what conflicts and what will be rejected.
/// </remarks>
public sealed class ExcelImporter(
    IMetadataCache metadata,
    IRegistryStore registries,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IImportPreviewStore previews,
    PatchCellsHandler patch,
    ImportDiffBuilder diffBuilder,
    ICellStore cellStore,
    IRowStore rowStore,
    IUnitOfWork uow,
    IBackgroundJobScheduler jobs,

    // ⛔ Shared locks on the workbook sheets are taken IN ADVANCE and in a stable
    // order (`ExcelImportSheetLockOrderTests`) - see `ApplyAsync`.
    ISheetEditGate sheetGate,

    // The overlay ports are optional only for the sake of tests that construct the importer
    // by hand; always resolved in the container.
    IMethodologyStore? methodologies = null,
    ICalculationResultStore? results = null,

    // ⛔ Y5-03: period bounds - the effective date of a reference book record in the preview (C7, D-158).
    // Optional only for the sake of tests that construct the importer by hand; without it
    // the preview has no date check (the other reasons apply), as in a PATCH without a period.
    IPeriodStore? periods = null,

    // ⛔ Permits PM-10: tables with a "rows from permit" binding accept no new rows or mapped columns from the workbook
    // (`PermitBoundImportGuard`). Optional only for the sake of tests that construct the importer by hand; `null` - no guard.
    IPermitBindingStore? permitBindings = null,

    // Permits PRMG: a group target is read as a union of member registry records (`LookupTargetEntries`). `null` - no groups.
    Ecr.Application.Permits.Groups.ILookupTargetResolver? groups = null,

    // ✎ Q-17: under the `Collection:MonthColumnRouting` flag, sheets with "months in columns" tables are locked for ALL months of the year
    // as one ordered set (see `ApplyAsync`). `null` - behaviour before Q-17.
    IMonthColumnRouter? monthRouter = null,

    // ✎ B20: group and sheet copy names - for the name of a copy sheet in preview rows ("Vessel 2"). `null` - no names
    // (manual constructions in tests); always resolved in the container.
    IDocumentSheetCopyStore? sheetCopies = null,

    // fx-import-split-month: cells divided between permits. `null` - none (manual constructions in tests); always resolved in the
    // container.
    ImportSplitCells? splitCells = null,

    // Results and bindings of an archived month: the file holds those numbers. `null` - none (manual constructions in tests); always
    // resolved in the container.
    IArchivedCalculationSnapshot? archivedCalculations = null,

    // What the import makes old is stored with it when the queue is in memory (`ChangeRecalculation`). `null` - manual constructions in tests.
    IRecalcOutbox? outbox = null) : IExcelImporter
{
    /// <summary>Empty slice - a table without any row or non-empty cell.</summary>
    private static readonly IReadOnlyDictionary<string, long> EmptyRowIds =
        new Dictionary<string, long>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, string> EmptyVersions =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static readonly IReadOnlyList<CellRecord> EmptySlice = [];

    /// <summary>
    /// How long a built diff lives.
    /// </summary>
    /// <remarks>
    /// ⚠ Half an hour is time for a review, not for a working day. A diff is a snapshot
    /// of someone else's data at build time; applied the next day, it would overwrite
    /// everything done after it, and it would look like "import corrupted the
    /// document".
    /// </remarks>
    public static TimeSpan PreviewLifetime => TimeSpan.FromMinutes(30);

    /// <summary>Diff storage settings; shared across all calls.</summary>
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task<ImportPreview> PreviewAsync(long documentId, Stream file, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);

        // ⛔ S10: inspecting the zip directory needs positioning. A stream without it
        // is buffered with the same ceiling as the request body - otherwise the buffer itself
        // would become a way around the safeguard.
        var seekable = await XlsxSafetyGate.SeekableAsync(file, ct).ConfigureAwait(false)
                       ?? throw XlsxSafetyGate.Rejection("файл більший за стелю пакета");
        await using var buffered = ReferenceEquals(seekable, file) ? null : seekable;

        using var workbook = Open(seekable);
        var map = ReadMap(workbook);

        // ⛔ A workbook from another document is not imported into this one. An identical
        // template structure makes such a workbook plausible down to the last
        // cell - and that is why the check is here, not in the user's eyes.
        if (map.DocumentId != documentId)
        {
            throw new BusinessRuleException(
                "ECR-IMP-0422",
                $"Книгу вивантажено з документа {map.DocumentId}, а імпорт іде в {documentId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-IMP-0422.workbookOtherDocument",
                    ["expectedDocumentId"] = documentId,
                    ["actualDocumentId"] = map.DocumentId,
                });
        }

        var period = new PeriodKey(map.PeriodKey);

        // ⛔ Q-236 (phase 3 audit, Excel exchange). The TEMPLATE VERSION IS RESOLVED FROM
        // THE DB by documentId/period, NOT taken from `map.TemplateVersionId`.
        // The same principle as in `IRowStore.ResolveTableInstanceAsync`
        // ("the client must not dictate which version to interpret data by") -
        // an .xlsx workbook is exactly such a "client" here, like an HTTP request body:
        // before `A7-29`/this fix the code trusted a field written into the file at
        // EXPORT time, and a template republish between export and import
        // (an ordinary event over a reporting year) made the WHOLE diff a comparison against a
        // structure that no longer exists - with a silent risk not only of a wrong
        // cell type (`Read` below takes the type from this snapshot), but also that
        // `ApplyAsync` would fail on `PatchCellsHandler` (it always resolves the
        // CURRENT version) for only HALF of the workbook, leaving the rest unapplied without
        // any hint in the preview.
        //
        // ⚠ The same call also yields the list of `TableInstanceId`s that REALLY
        // belong to this document for this period - a workbook block with a foreign
        // (or invented) `TableInstanceId` would otherwise go straight into the batch
        // row/cell reads below without any ownership check.
        // ⛔ Table instances are created on the FIRST opening of a document
        // (`GetDocumentTablesHandler`, `A7-30`). A document that was created and not yet
        // opened has none, and the import preview refused with "the document does not exist or is
        // empty" - although the document exists and the template gives it tables (UX pass
        // 2026-09-24, live stand). The call is idempotent.
        // ⛔ CNT-4 (audit 2026-12): `map.PeriodKey` is data from the FILE, and instance creation does not check the period
        // (`doc.fn_VersionOf` gives a version for any key: 209912 too). The period is not in the document's project - the same
        // "no such period" refusal as below, and BEFORE any write.
        if (!await DocumentPeriodGuard.ExistsAsync(periods, documentId, map.PeriodKey, ct).ConfigureAwait(false))
        {
            throw PeriodMissing(documentId, map.PeriodKey);
        }

        await rowStore.EnsureTableInstancesAsync(documentId, period, ct).ConfigureAwait(false);

        var instances = await rowStore.GetTableInstancesAsync(documentId, period, ct).ConfigureAwait(false);

        if (instances.Count == 0)
        {
            throw PeriodMissing(documentId, map.PeriodKey);
        }

        var validInstances = instances.ToDictionary(i => i.TableInstanceId, i => i.TableDefId);
        var snapshot = await metadata.GetAsync(instances[0].TemplateVersionId, ct).ConfigureAwait(false);
        var tables = snapshot.Sheets.SelectMany(s => s.Tables).ToDictionary(t => t.Id);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "An anonymous request cannot import data.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var (lookups, unusableLookups, ambiguousLookups, hiddenLookups) = await LookupsAsync(snapshot, documentId, map.PeriodKey, profile, ct).ConfigureAwait(false);

        // ⛔ S6 (FR-6.6): read limits of the importer. The preview compares the
        // workbook with CURRENT values, and any answer that depends on
        // the value of a hidden cell ("nothing will change" versus "refusal")
        // is an oracle: by substituting numbers into the workbook one could read hidden data
        // without any read right. Hidden data is not given to the comparison
        // at all (see below and `ImportDiffBuilder.Build`).
        // Q-17: a column of another month is judged by its own month, as in the slice of the table and in the export.
        var readable = await MonthOwnerReadScope
            .InPeriodAsync(
                monthRouter, metadata, documentId, period, await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);

        var diffs = new List<TableDiff>(map.Tables.Count);
        var changes = new List<ImportChange>();
        var rejected = new List<ImportRejection>();
        var overwritable = new List<ImportChange>();

        // ⛔ Q-168 (phase 2 audit, performance). Tables from the file that are absent
        // from the current template version are rejected HERE, BEFORE the batch read -
        // otherwise we would have to either read rows/cells for an instance that
        // diagnostics would reject anyway, or branch the batch query on
        // a list that narrows in the loop.
        var validBlocks = new List<(ExcelTableBlock Block, TableDef Table)>(map.Tables.Count);

        foreach (var block in map.Tables)
        {
            // ⛔ Q-236: an instance from the file must belong to THIS document for
            // THIS period, and its `TableDefId` must match what is
            // actually in the DB now for this `TableInstanceId`. Without this
            // check a workbook from another document (same template, different
            // project) could substitute `TableInstanceId` and make the code below
            // read rows and cells of a FOREIGN instance even BEFORE any
            // access decision.
            //
            // ⛔ S6: a table forbidden for reading gets the same refusal as a
            // non-existent instance, and BEFORE its rows and cells are read. Otherwise
            // the refusal would carry the code and name of the hidden table from the snapshot, and
            // "change versus refusal" - whether its value matches the workbook one.
            if (!validInstances.TryGetValue(block.TableInstanceId, out var actualTableDefId)
                || actualTableDefId != block.TableDefId
                || !readable.CanReadTable(actualTableDefId))
            {
                rejected.Add(new ImportRejection(
                    "—", block.TableCode, "ECR-IMP-0422",
                    "Екземпляра таблиці з файлу немає в цьому документі за цей період: "
                    + "структуру, ймовірно, змінено після експорту.",
                    block.TableCode,
                    MessageKey: ImportMessageKeys.InstanceMissing));

                continue;
            }

            if (!tables.TryGetValue(block.TableDefId, out var table))
            {
                rejected.Add(new ImportRejection(
                    "—", block.TableCode, "ECR-IMP-0422",
                    "Таблиці з файлу немає в чинній версії шаблону.",
                    block.TableCode,
                    MessageKey: ImportMessageKeys.TableMissing));

                continue;
            }

            // ⛔ Y5-04 (audit 7): the table's sheet was renamed or deleted in Excel after
            // export. `workbook.Worksheet(name)` below threw ArgumentException, which went into
            // 500 ECR-SYS-0500 - and no table of the workbook could be previewed. Now -
            // refusal of this table with an explanation; the rest of the workbook is previewed as usual.
            // ⚠ We do not insert the sheet name into the text: the person sees the table in the refusal list,
            // and the file is a Deny context (`DenyLeakGuardTests`).
            if (!workbook.Worksheets.TryGetWorksheet(block.SheetName, out _))
            {
                rejected.Add(new ImportRejection(
                    "—", block.TableCode, "ECR-IMP-0422",
                    "The sheet of this table is missing in the file: it was renamed or deleted after export.",
                    block.TableCode,
                    table.NameL10n,
                    MessageKey: ImportMessageKeys.SheetMissing));

                continue;
            }

            validBlocks.Add((block, table));
        }

        var tableInstanceIds = validBlocks.ConvertAll(v => v.Block.TableInstanceId);

        // ⛔ Three batch queries for the WHOLE workbook instead of three for EACH table
        // (~90 in a typical template): GetRowIdsBatchAsync and GetRowVersionsBatchAsync
        // side by side, ReadSlicesAsync - the same technique that Q-165 already closed for
        // ValidateDocumentHandler.
        var rowIdsBatch = await rowStore.GetRowIdsBatchAsync(tableInstanceIds, period, ct).ConfigureAwait(false);
        var versionsBatch = await rowStore.GetRowVersionsBatchAsync(tableInstanceIds, period, ct).ConfigureAwait(false);
        var slicesBatch = await cellStore.ReadSlicesAsync(tableInstanceIds, period, ct).ConfigureAwait(false);

        // R4: the same rows as in the workbook.
        (rowIdsBatch, slicesBatch) = await Ecr.Application.Security.LateRows
            .LeaveOutAsync(rowStore, Ecr.Application.Security.LateRowsOf.Page, period, rowIdsBatch, slicesBatch, ct, snapshot)
            .ConfigureAwait(false);

        // ⛔ P1 (live pass 2026-10-01): export writes into the `Calculated` column the
        // methodology NUMBER (`ShownResults`, F-02), not a formula, so
        // the "calculated with a formula" skip does not fire, and `doc.CellValue` has no
        // value for such a column - an unchanged workbook gave ECR-CELL-4221.
        // We compare with the same overlay that export writes: equal - silently
        // skipped, changed - rejected as before.
        if (methodologies is not null && results is not null)
        {
            var included = tableInstanceIds.ToHashSet();
            slicesBatch = await new Ecr.Application.Calculations.ShownResults(methodologies, results, monthRouter, archivedCalculations)
                .ApplyAsync(
                    documentId,
                    map.PeriodKey,
                    snapshot,
                    [.. instances.Where(i => included.Contains(i.TableInstanceId))],
                    rowIdsBatch,
                    slicesBatch,
                    ct)
                .ConfigureAwait(false);
        }

        // The defaults the export wrote into cells nobody filled. Beside the slices, not in them: those are what is stored.
        var defaults = await new Ecr.Application.Recalculation.ColumnDefaultValues(metadata, registries)
            .ForSnapshotAsync(snapshot, ct).ConfigureAwait(false);

        // ⚠ The access decision is BATCHED per slice. A per-item check of
        // thousands of import cells fits no budget and that is exactly why
        // it tempts one to skip it.
        // ⛔ P8 (perf audit): and not slice by slice, but with one call for the WHOLE
        // workbook. Before that `CanEditSliceAsync` per table cost ~5-7
        // calls, i.e. ~91 × 6 for a typical template; now a constant number,
        // independent of the number of tables (`ImportPreviewAccessQueryCountTests`).
        // ✎ P-1201-SUBMIT-LOCK: a submitted sheet - `DocumentSubmitted` for everyone, both here and under the apply lock
        // (`PatchCellsHandler.EnsureWorkbookSheetsEditableAsync`).
        var decisionsBatch = await access
            .CanEditSlicesAsync(profile, tableInstanceIds, ct)
            .ConfigureAwait(false);

        // ⛔ PM-10: one cheap query; bindings are read only when there are any. Without bindings (all Land tables and the rest)
        // the import path does not change.
        var permitLocked = await PermitLockedColumnsAsync(validBlocks.ConvertAll(v => v.Table.Id), ct).ConfigureAwait(false);

        // ✎ B20 (F13 #829, C-3): in a group with copies the same table stands on every sheet, and a preview row with only
        // the table name did not say whose row it is - "Vessel 1" or "Vessel 2".
        var sheetCopyNames = await SheetCopyNamesAsync(documentId, snapshot.Sheets, tables, instances, ct).ConfigureAwait(false);

        // After the slices: they have already made the router read the document and the calendar of the year.
        var otherPeriod = await OtherPeriodColumns
            .ByTableAsync(monthRouter, documentId, period, validBlocks.Select(v => v.Table), ct)
            .ConfigureAwait(false);
        var copyOf = instances.ToDictionary(i => i.TableInstanceId, i => i.SheetCopyId);
        var notCompared = false;

        foreach (var (block, table) in validBlocks)
        {
            var worksheet = workbook.Worksheet(block.SheetName);
            var elsewhere = OtherPeriodColumns.Of(otherPeriod, table.Id, copyOf[block.TableInstanceId]);

            // ⛔ No decisions for an instance - refusal, not an empty dictionary:
            // `ImportDiffBuilder` reads a missing decision as "no prohibition".
            if (!decisionsBatch.TryGetValue(block.TableInstanceId, out var decisions))
            {
                throw new InvalidOperationException(
                    $"Служба доступу не повернула рішень для екземпляра таблиці {block.TableInstanceId}.");
            }

            var rowIds = rowIdsBatch.GetValueOrDefault(
                block.TableInstanceId, (IReadOnlyDictionary<string, long>)EmptyRowIds);
            var versions = versionsBatch.GetValueOrDefault(
                block.TableInstanceId, (IReadOnlyDictionary<string, string>)EmptyVersions);
            var current = slicesBatch.GetValueOrDefault(
                block.TableInstanceId, (IReadOnlyList<CellRecord>)EmptySlice);

            var diff = diffBuilder.Build(
                worksheet, block, map.PeriodKey, table, decisions, lookups, rowIds, versions, current,
                readable.CanReadColumn,
                Ecr.Application.Localization.NumberCulture.ForLanguage(currentUser.Language),
                unusableLookups,
                ambiguousLookups,
                hiddenLookups,
                elsewhere,
                defaults);
            notCompared |= ChangesNotCompared(block, table, diff, elsewhere);

            if (permitLocked.TryGetValue(table.Id, out var lockedCodes))
            {
                diff = PermitBoundImportGuard.Apply(diff, lockedCodes);
            }

            // ✎ B20/B27: every preview row comes with its instance (an overwrite marks exactly it) and, in a group with
            // copies, with the name of the copy sheet.
            diffs.Add(WithSource(
                diff, block.TableInstanceId, sheetCopyNames.GetValueOrDefault(block.TableInstanceId),
                ImportColumnNames.Of(table, readable.CanReadColumn)));
        }

        diffs = await SetSplitsAsideAsync(
                documentId, period, snapshot, diffs, validBlocks.ConvertAll(v => (v.Block, v.Table)), copyOf, rowIdsBatch, slicesBatch,
                readable.CanReadColumn, ct)
            .ConfigureAwait(false);
        foreach (var diff in diffs)
        {
            changes.AddRange(diff.Changes);
            rejected.AddRange(diff.Rejected);
            overwritable.AddRange(diff.Overwritable ?? []);
        }

        var splitsShown = diffs.SelectMany(d => d.Splits ?? []).Select(Shown).ToList();

        // ⛔ `V-10`: values outside table rows (an empty document, a row under
        // a table) - a refusal with an explanation, not a silent skip, after which
        // the dialog says "the file matches the sheet".
        foreach (var sheet in validBlocks.GroupBy(v => v.Block.SheetName, StringComparer.OrdinalIgnoreCase))
        {
            rejected.AddRange(StrayValueDetector.Find(workbook.Worksheet(sheet.Key), [.. sheet], readable.CanReadColumn));
        }

        var token = Guid.NewGuid().ToString("N");

        await previews
            .SaveAsync(
                token,
                // ⛔ L6-02 / N1-04: the template version the preview was built on goes into the plan - under
                // the structure lock `ApplyAsync` checks it against the project version.
                // ✎ RC21 (EA-6): an assignee with a delegation - "all or nothing" on apply.
                JsonSerializer.Serialize(
                    new ImportPlan(
                        documentId, map.PeriodKey, diffs, userId, instances[0].TemplateVersionId,
                        AllOrNothing: IsUnderAssignment(decisionsBatch),
                        RejectedOutsideTables: rejected.Count - diffs.Sum(d => d.Rejected.Count)),
                    Options),
                PreviewLifetime,
                ct)
            .ConfigureAwait(false);

        // There are no conflicts at the preview stage yet: they appear if between
        // preview and apply someone edited the same rows. Showing them
        // in advance would mean inventing them.
        return new ImportPreview(
            token, changes, rejected, [], overwritable,

            // One warning is enough: the older one says the same and more.
            OutdatedWorkbook(map) ? [ImportMessageKeys.OutdatedWorkbook]
            : notCompared ? [ImportMessageKeys.OtherPeriodsNotCompared]
            : null,
            splitsShown.Count == 0 ? null : splitsShown);
    }

    /// <summary>
    /// fx-import-split-month: takes the changes of cells divided between permits out of the plan - without the person's mark the
    /// import does not write them, and the rest of the workbook goes in.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Period of the workbook.</param>
    /// <param name="snapshot">Template version of the period.</param>
    /// <param name="diffs">Table diffs, in the order of <paramref name="blocks"/>.</param>
    /// <param name="blocks">Block of the workbook and table of each diff.</param>
    /// <param name="copyOf">Sheet copy of each table instance.</param>
    /// <param name="rowIds">Rows of each instance, already read.</param>
    /// <param name="slices">Cells of each instance, already read.</param>
    /// <param name="canReadColumn">Whether the person sees a column.</param>
    /// <param name="ct">Cancellation.</param>
    private async Task<List<TableDiff>> SetSplitsAsideAsync(
        long documentId, PeriodKey period, TemplateVersionSnapshot snapshot, List<TableDiff> diffs,
        List<(ExcelTableBlock Block, TableDef Table)> blocks,
        Dictionary<long, long?> copyOf,
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rowIds,
        IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> slices,
        Func<int, bool> canReadColumn,
        CancellationToken ct)
    {
        if (splitCells is null)
        {
            return diffs;
        }

        var tables = blocks.ConvertAll(b => b.Table);

        var columnIds = tables.DistinctBy(t => t.Id).ToDictionary(
            t => t.Id, t => t.Columns.Where(c => !c.IsDeleted).ToDictionary(c => c.Code, c => c.Id, StringComparer.Ordinal));
        ImportCellAddress AddressOf(int index, ImportChange change)
            => new(tables[index].Id, copyOf[diffs[index].TableInstanceId], change.RowKey, columnIds[tables[index].Id][change.ColumnCode]);

        var writes = diffs
            .SelectMany((d, i) => d.Changes.Concat(d.Overwritable ?? []).Select(c => (Address: AddressOf(i, c), Number: !c.IsEmptied)))
            .ToDictionary(w => w.Address, w => w.Number);
        if (writes.Count == 0)
        {
            return diffs;
        }

        var instanceOf = diffs
            .Select((d, i) => (Key: (tables[i].Id, copyOf[d.TableInstanceId]), d.TableInstanceId))
            .ToDictionary(x => x.Key, x => x.TableInstanceId);
        var permitCells = new Lazy<Dictionary<(long Instance, long RowId, int ColumnId), long?>>(() => slices
            .SelectMany(s => s.Value.Where(c => c.Value.ValueRegistryEntryId is not null), (s, c) => (Instance: s.Key, Cell: c))
            .ToDictionary(
                x => (x.Instance, x.Cell.Address.TableRowId, x.Cell.Address.ColumnDefId), x => x.Cell.Value.ValueRegistryEntryId));
        long? RowPermitOf(ImportCellAddress cell)
        {
            var instance = instanceOf[(cell.TableDefId, cell.SheetCopyId)];
            return rowIds.TryGetValue(instance, out var ids) && ids.TryGetValue(cell.RowKey, out var rowId)
                ? permitCells.Value.GetValueOrDefault((instance, rowId, cell.ColumnDefId))
                : null;
        }

        var parts = await splitCells
            .FindAsync(documentId, period, snapshot, tables, writes, RowPermitOf, canReadColumn, ct).ConfigureAwait(false);
        if (parts.Count == 0)
        {
            return diffs;
        }

        return
        [
            .. diffs.Select((diff, i) =>
            {
                var placeOf = new Lazy<Func<ImportChange, string?>>(() => AddressesOf(blocks[i].Block));
                List<SplitChange> SplitsOf(IEnumerable<ImportChange> list, bool changedSinceExport)
                    => [.. list.Where(c => parts.ContainsKey(AddressOf(i, c)))
                        .Select(c => new SplitChange(
                            c, parts[AddressOf(i, c)] ?? [], changedSinceExport, tables[i].Id, copyOf[diff.TableInstanceId],
                            PartsHidden: parts[AddressOf(i, c)] is null,
                            ExcelCell: placeOf.Value(c)))];
                List<SplitChange> splits = [.. SplitsOf(diff.Changes, false), .. SplitsOf(diff.Overwritable ?? [], true)];
                if (splits.Count == 0)
                {
                    return diff;
                }

                // The conflict "changed after export" of such a cell goes too: the mark of the row would not write it.
                var aside = splits.Select(s => (s.Change.RowKey, s.Change.ColumnCode)).ToHashSet();
                return diff with
                {
                    Changes = [.. diff.Changes.Where(c => !aside.Contains((c.RowKey, c.ColumnCode)))],
                    Overwritable = diff.Overwritable?.Where(c => !aside.Contains((c.RowKey, c.ColumnCode))).ToList(),
                    Rejected =
                    [
                        .. diff.Rejected.Where(r => !(aside.Contains((r.RowKey, r.ColumnCode))
                            && string.Equals(r.MessageKey, ImportMessageKeys.RowChangedSinceExport, StringComparison.Ordinal))),
                    ],
                    Splits = splits,
                };
            }),
        ];
    }

    /// <summary>The divided cell as the preview shows it.</summary>
    private static ImportSplitCell Shown(SplitChange split) => new(
        split.Change.RowKey, split.Change.ColumnCode, split.Change.OldValue, split.Change.NewValue, split.CanReplace, split.Parts,
        split.Change.TableCode, split.Change.TableNameL10n, split.Change.SheetNameL10n, split.Change.TableInstanceId,
        split.TableDefId, split.SheetCopyId, split.PartsHidden, split.ExcelCell, split.Change.ColumnNameL10n);

    /// <summary>Where the person finds a change in the workbook.</summary>
    private static Func<ImportChange, string?> AddressesOf(ExcelTableBlock block)
    {
        var rows = block.Rows.GroupBy(r => r.RowKey, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Number, StringComparer.Ordinal);
        var columns = block.Columns.GroupBy(c => c.Code, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Number, StringComparer.Ordinal);

        return change => rows.TryGetValue(change.RowKey, out var row) && columns.TryGetValue(change.ColumnCode, out var column)
            ? XLHelper.GetColumnLetterFromNumber(column) + row.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;
    }

    /// <summary>
    /// Whether the table has changes of cells kept in the rows of another period about which the workbook does not say what
    /// they held at the export.
    /// </summary>
    private static bool ChangesNotCompared(ExcelTableBlock block, TableDef table, TableDiff diff, IReadOnlySet<int> elsewhere)
    {
        var unknown = block.Columns
            .Where(c => elsewhere.Contains(c.ColumnDefId) && c.OtherPeriod != true).Select(c => c.ColumnDefId).ToHashSet();
        var codes = table.Columns.Where(c => unknown.Contains(c.Id)).Select(c => c.Code).ToHashSet(StringComparer.Ordinal);

        return codes.Count > 0 && diff.Changes.Any(c => codes.Contains(c.ColumnCode));
    }

    /// <summary>
    /// ✎ B20: displayed sheet name of every table instance whose sheet group has copies ("&lt;Name&gt; N",
    /// <see cref="SheetCopyNaming"/> - the same rule as API tabs and workbook sheets). Sheet instances without copies
    /// are not included: the table name is enough there.
    /// </summary>
    private async Task<Dictionary<long, LocalizedText>> SheetCopyNamesAsync(
        long documentId,
        IReadOnlyList<SheetDef> sheets,
        Dictionary<int, TableDef> tables,
        IReadOnlyList<TableInstanceRef> instances,
        CancellationToken ct)
    {
        var names = new Dictionary<long, LocalizedText>();
        if (sheetCopies is null || !instances.Any(i => i.SheetCopyId is not null))
        {
            return names;
        }

        var groups = (await sheetCopies.ListGroupsAsync(documentId, ct).ConfigureAwait(false))
            .Where(g => g.Copies.Count > 0)
            .GroupBy(g => g.SheetDefId)
            .ToDictionary(g => g.Key, g => g.First());
        if (groups.Count == 0)
        {
            return names;
        }

        var sheetsById = sheets.ToDictionary(s => s.Id);
        foreach (var instance in instances)
        {
            if (!tables.TryGetValue(instance.TableDefId, out var table)
                || !groups.TryGetValue(table.SheetDefId, out var group)
                || !sheetsById.TryGetValue(table.SheetDefId, out var sheet))
            {
                continue;
            }

            var ordinal = instance.SheetCopyId is { } copyId
                ? group.Copies.FirstOrDefault(c => c.SheetCopyId == copyId)?.Ordinal
                  ?? (short)(Ecr.Domain.Entities.Documents.DocumentSheet.OriginalOrdinal + 1)
                : Ecr.Domain.Entities.Documents.DocumentSheet.OriginalOrdinal;

            names[instance.TableInstanceId] = SheetCopyNaming.Display(
                SheetCopyNaming.Effective(sheet.NameL10n, group.NameOverride), ordinal, groupHasCopies: true);
        }

        return names;
    }

    /// <summary>
    /// ✎ B20/B27: every table diff row (changes, refusals, overwritable) carries its table instance and the name
    /// of the copy sheet (<c>null</c> - a sheet without copies), and the name of its column.
    /// </summary>
    private static TableDiff WithSource(
        TableDiff diff, long tableInstanceId, LocalizedText? sheetName, Func<string, LocalizedText?> columnName) => diff with
    {
        Changes = diff.Changes
            .Select(c => c with { TableInstanceId = tableInstanceId, SheetNameL10n = sheetName, ColumnNameL10n = columnName(c.ColumnCode) }).ToList(),
        Rejected = diff.Rejected
            .Select(r => r with { TableInstanceId = tableInstanceId, SheetNameL10n = sheetName, ColumnNameL10n = columnName(r.ColumnCode) }).ToList(),
        Overwritable = diff.Overwritable?
            .Select(c => c with { TableInstanceId = tableInstanceId, SheetNameL10n = sheetName, ColumnNameL10n = columnName(c.ColumnCode) }).ToList(),
    };

    /// <summary>Table → codes of its mapped columns, for tables with an effective "rows from permit" binding.</summary>
    private async Task<IReadOnlyDictionary<int, IReadOnlySet<string>>> PermitLockedColumnsAsync(
        List<int> tableDefIds, CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlySet<string>>();
        if (permitBindings is null
            || tableDefIds.Count == 0
            || !await permitBindings.AnyActiveRowsAsync(tableDefIds, ct).ConfigureAwait(false))
        {
            return result;
        }

        foreach (var view in await permitBindings.ListActiveRowsAsync(tableDefIds, ct).ConfigureAwait(false))
        {
            result[view.Binding.SheetTableDefId] = view.Columns
                .Select(c => view.SheetColumnCodes.GetValueOrDefault(c.SheetColumnDefId))
                .Where(code => code is not null)
                .Select(code => code!)
                .ToHashSet(StringComparer.Ordinal);
        }

        return result;
    }

    /// <summary>
    /// Whether the workbook was exported before the map began to carry row versions (D1-02)
    /// and entered cell fingerprints (AN-118).
    /// </summary>
    /// <remarks>
    /// ⛔ AN-118 (R1-02). Without a version a row changed after export does not become
    /// a conflict, and without a fingerprint an unchanged cell of a conflicting row is not
    /// distinguished from an edit: a stale value from such a workbook brings back
    /// someone else's newer one and, once written by import, becomes "human" (`HumanOriginsSql`)
    /// - integration will no longer correct it. Rejecting such a workbook is not allowed:
    /// weeks of offline edits can sit in it (D-41), and a refusal would force a person
    /// to enter them again. So - a warning in the preview: the person sees the list
    /// of changes and can export the workbook again.
    /// ⚠ A block without entered columns has no fingerprint and needs none; a row without a
    /// version does not occur in a new workbook (export takes versions in the same batch as rows).
    /// </remarks>
    public static bool OutdatedWorkbook(ExcelWorkbookMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        return map.Tables.Any(block =>
            block.Columns.Any(c => !c.IsCalculated)
            && block.Rows.Any(row => row.Version is null || row.Cells is null));
    }

    /// <summary>How many cells the diff will change without overwriting conflicting rows (AN-103).</summary>
    public Task<int> CountPendingChangesAsync(long documentId, string previewToken, CancellationToken ct)
        => CountPendingChangesAsync(documentId, previewToken, null, ct);

    /// <inheritdoc />
    public async Task<int> CountPendingChangesAsync(
        long documentId, string previewToken, IReadOnlyList<ImportOverwriteRow>? overwriteRows, CancellationToken ct)
    {
        var plan = await LoadPlanAsync(previewToken, documentId, ct).ConfigureAwait(false);

        return Effective(plan, overwriteRows).Plan.Tables.Sum(t => t.Changes.Count);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ImportSplitCell>> SplitCellsLeftAsync(
        long documentId, string previewToken, IReadOnlyList<ImportOverwriteRow>? overwriteRows, CancellationToken ct)
    {
        var plan = await LoadPlanAsync(previewToken, documentId, ct).ConfigureAwait(false);

        return
        [
            .. Effective(plan, overwriteRows).Plan.Tables
                .Where(t => t.Splits is { Count: > 0 })
                .SelectMany(t =>
                {
                    var written = t.Changes.Select(c => (c.RowKey, c.ColumnCode)).ToHashSet();
                    return t.Splits!.Where(s => !written.Contains((s.Change.RowKey, s.Change.ColumnCode)));
                })
                .Select(Shown),
        ];
    }

    /// <summary>Applies the diff without overwriting conflicting rows (AN-103).</summary>
    public Task<PatchCellsResponse> ApplyAsync(long documentId, string previewToken, CancellationToken ct)
        => ApplyAsync(documentId, previewToken, null, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ `DAT-05` ("all or nothing"). Before this change the loop below called
    /// <c>patch.HandleAsync</c> for EACH table separately - each with its
    /// own transaction and its own recalculation job. A conflict on the third of ten
    /// meant: two already applied and committed, the client gets an error WITHOUT
    /// a list of what was applied, and the document is left in a state nobody
    /// ordered. The main argument is not transactions: the user had just seen the
    /// diff of the WHOLE WORKBOOK and pressed "Apply" on it - a partial apply
    /// matches no screen of the system (`D14-04`). The alternative "partial
    /// result with a list" was rejected deliberately: it is more honest than the former
    /// behaviour, but requires a new "applied 2 of 10" screen and leaves the same
    /// unordered state.
    ///
    /// ⚠ One transaction for the whole workbook works without changes in the stores:
    /// <c>NormalizedCellStore.ApplyAsync</c> joins the ambient transaction
    /// (<c>db.Database.CurrentTransaction</c>) instead of opening its own,
    /// <c>RowStore</c>, <c>DocumentStore</c> and <c>AuditWriter</c> go through
    /// the SAME <c>EcrDbContext</c> (one DI scope), and the nested
    /// <c>ExecuteInTransactionAsync</c> inside <c>PatchCellsHandler</c>
    /// sees the open transaction and simply runs the body, leaving the commit to us.
    ///
    /// ⚠ The price is a longer transaction; the limit is set by the workbook size (`S-16`/`S-17`), and
    /// under RCSI it does not block readers.
    ///
    /// ⚠ Recalculation is queued ONCE per document. The moment depends on the scheduler
    /// (MI-02 (в), <see cref="IBackgroundJobScheduler.EnlistsInCallerTransaction"/>):
    /// a database queue - as the LAST statement of the workbook transaction, after all writes
    /// (a workbook rollback rolls back the job too); Quartz keeps the queue in memory - AFTER
    /// the commit, because the worker starts before the commit and would read either old data
    /// or - after a rollback - data that never existed.
    ///
    /// ⛔ Precisely last (condition "Audit" 2): enqueueing on a target takes
    /// UPDLOCK+HOLDLOCK on a slot in <c>UX_JobProgress_Target_Queued</c> until the end of the
    /// transaction, and at the start or middle of the workbook it would be held through its whole
    /// write (<c>ExcelImportTransactionalEnqueueTests</c> - the order test).
    ///
    /// ⛔ P8 (apply 3/3): the workbook writes by ONE workbook path
    /// (<see cref="PatchCellsHandler.HandleWorkbookAsync"/>), not a loop of
    /// per-item PATCHes - ~18 database calls PER TABLE (219 for a workbook of
    /// 12 tables) became constant per workbook (<c>ExcelImportApplyWorkbookTests</c>).
    /// The rules are the same - the same handler, the same rule methods.
    /// </remarks>
    public async Task<PatchCellsResponse> ApplyAsync(
        long documentId, string previewToken, IReadOnlyList<ImportOverwriteRow>? overwriteRows, CancellationToken ct)
    {
        var loaded = await LoadPlanAsync(previewToken, documentId, ct).ConfigureAwait(false);

        // ✎ AN-114 (D-338): the plan with added changes of rows that a person explicitly
        // marked "overwrite" - from here on the whole path works with it.
        var (plan, overwritten) = Effective(loaded, overwriteRows);

        var applied = 0;
        var versions = new Dictionary<string, string>(StringComparer.Ordinal);
        var validation = new List<ValidationMessageDto>();
        var seeds = new List<RecalculationSeed>();
        var rowWindowChanges = new List<RowWindowChange>();
        // Q-17: seeds of OWNER instances (columns with another owner, under the flag) - a separate job for the owner's period.
        var ownerRecalcs = new List<PatchCellsHandler.WorkbookOwnerRecalc>();
        long seedTableInstanceId = 0;
        var diffs = plan.Tables.Where(t => t.Changes.Count > 0).ToList();
        var seenParts = diffs
            .SelectMany(d => d.Splits ?? [], (d, s) => (Key: (d.TableInstanceId, s.Change.RowKey, s.Change.ColumnCode), Split: s))
            .ToDictionary(x => x.Key, x => x.Split.PartValues());

        var period = new PeriodKey(plan.PeriodKey);
        var (sheets, templateVersions, monthSheets) = await SheetsInLockOrderAsync(documentId, period, plan, ct).ConfigureAwait(false);

        var recalculation = new ChangeRecalculation(jobs, outbox);

        // ⚠ One job for the WHOLE workbook, not one per table. The cascade is
        // document-wide anyway: `RecalculationService.RunAsync` resolves the document from
        // the passed table instance and then reads ALL tables of the document for the
        // period - a neighbouring sheet's formula may read this one. So
        // `TableInstanceId` here is only an entry point into the document, and the seeds
        // (`seeds`) are collected from all tables of the workbook.
        // ⛔ W-1 (audit 2026-11): the id of the WORKBOOK formula job goes into the response (`PatchCellsResponse.RecalculationJobId`): without
        // it the client re-read slices BEFORE recalculation and showed calculated columns stale (the same class as D-1/CL-01).
        // Owner jobs (`ownerRecalcs`) are another period; the client watches the document period, so we do not return them.
        string? recalculationJobId = null;

        async Task EnqueueRecalculationAsync(CancellationToken token)
        {
            // O1: merge by document-period (system enqueue - a target without an author).
            recalculationJobId = null;
            var items = new List<(string TargetKey, object? Payload)>();
            if (seeds.Count > 0)
            {
                items.Add(JobOf(plan.PeriodKey, seedTableInstanceId, seeds));
            }

            items.AddRange(ownerRecalcs.Select(o => JobOf(o.PeriodKey, o.TableInstanceId, o.Seeds)));
            if (items.Count == 0)
            {
                return;
            }

            // One call for all of them: the queue then locks the targets in one order. Two workbooks with the same months in another order
            // would wait for each other.
            var ids = new List<string>();
            if (jobs.EnqueuesInBatch)
            {
                ids.AddRange(await jobs.EnqueueCoalescedManyAsync<IFormulaRecalculationJob>(items, token).ConfigureAwait(false));
            }
            else
            {
                foreach (var (target, payload) in items)
                {
                    ids.Add(await jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(target, payload, token).ConfigureAwait(false));
                }
            }

            recalculationJobId = seeds.Count > 0 ? ids[0] : null;
        }

        (string TargetKey, object? Payload) JobOf(int periodKey, long tableInstanceId, IReadOnlyList<RecalculationSeed> cells) => (
            FormulaRecalculationTarget.Of(documentId, periodKey, createdByUserId: null),
            new
            {
                DocumentId = documentId,
                TableInstanceId = tableInstanceId,
                PeriodKey = periodKey,
                Cells = ClosedPeriodEditSeeds.Cells(cells, periodKey, tableInstanceId, uow),
            });

        await uow.ExecuteInTransactionAsync(
            async innerCt =>
            {
                // ⛔ The first action of the transaction - shared locks on ALL sheets of the
                // workbook in the order of the key "document × sheet × period" (within the
                // workbook - `SheetDefId` ascending), the same order as in
                // `RecalculationService`. Before that each
                // `PatchCellsHandler` took them itself - in the order of the WORKBOOK TABLES: the
                // lock queue is FIFO, a shared request queues behind an exclusive one (submit)
                // already waiting, and import (B, then A) against recalculation
                // (A, then B) with two submits in the queue gave a cycle. A repeated
                // shared lock on the same sheet in the handler - the same
                // owner, it is granted at once.
                //
                // ⚠ Sheet state is not checked here: `PatchCellsHandler`
                // does that with its own refusal (`ECR-ACCS-0403`), so two
                // truths about "submitted" do not appear. The state read here under
                // the lock it receives ready-made - without a second call.
                // ⛔ L6-02: even earlier - the document structure (order `doc-structure` →
                // `sheet-edit`). Sheets above were read by version BEFORE the transaction;
                // a move that was committed since then is a refusal, not a lock
                // on sheets of the old structure.
                var locked = await sheetGate.EnterStructureForPeriodAsync(documentId, exclusive: false, plan.PeriodKey, innerCt)
                    .ConfigureAwait(false);
                foreach (var version in templateVersions)
                {
                    DocumentStructure.EnsureUnchanged(locked, version, documentId);
                }

                // ⛔ L6-02 / N1-04. `templateVersions` above come from instances read AT apply time, so
                // after a move between preview and apply they are already of the new version and match
                // `locked`: the mismatch was hidden. The preview (rejections, reference book codes, cell types)
                // was built by the version from the plan - and that is the yardstick. Plans from before this change have no version.
                if (plan.TemplateVersionId is { } previewedVersion)
                {
                    DocumentStructure.EnsureUnchanged(locked, previewedVersion, documentId);
                }

                // ⛔ R7-Y2-02 (X6-02): waiting (up to 30 s) is allowed only for the FIRST sheet, while import does not yet
                // hold any. The following ones - without a queue (`EnterEditNoWaitAsync`): the `sp_getapplock` queue is FIFO, and
                // an import that waited for sheet N (it is being submitted), holding S on sheets 1…N-1, queued behind itself
                // the submits of those sheets, and behind them - the autosave of everyone who edited them. A refusal
                // (`409 ECR-DOC-4091 sheetBeingSubmitted`) rolls back the transaction and releases everything taken:
                // a synchronous import is retried by the client as transient, a background one (`ExcelImportJob`) postpones itself.
                // ⛔ C-3 (audit 2026-11): a sheet copy (RS) has its OWN lock and state - key `(sheet, copy)`, as in
                // the per-item PATCH (`EnterEditOfAsync`). Before that the workbook took the lock and state of the ORIGINAL: import into a draft copy
                // was refused as soon as the original was submitted, and submitting a copy did not conflict with an import into it.
                var statuses = new Dictionary<(int SheetDefId, long? SheetCopyId), Ecr.Domain.Enums.DocumentStatus>();
                var holdsAny = false;
                foreach (var (sheetDefId, sheetCopyId) in sheets)
                {
                    // ⛔ Q-17: a sheet with "months in columns" tables (flag on) is locked for ALL months of the year
                    // as one set in ascending period key order - the workbook handler (owners and annual periods) then only
                    // re-takes the locks already held. Without this import would hold "October" and wait for "January", while
                    // CreateRow/DeleteRow (exclusive, 1..12) - the reverse: a cycle.
                    var keys = monthSheets.Contains(sheetDefId)
                        ? Enumerable.Range(1, 12).Select(m => (period.Year * 100) + m).Append(period.Value).Distinct().Order().ToList()
                        : [period.Value];

                    foreach (var key in keys)
                    {
                        // ⚠ Month columns of OTHER periods are taken by the workbook handler per the sheet without a copy
                        // (`EnsureColumnPeriodsEditableAsync`) - here the same key, so that its taking is a repeat.
                        var copy = key == period.Value ? sheetCopyId : null;
                        var status = holdsAny
                            ? await sheetGate.EnterEditNoWaitOfAsync(documentId, sheetDefId, new PeriodKey(key), copy, innerCt).ConfigureAwait(false)
                            : await sheetGate.EnterEditOfAsync(documentId, sheetDefId, new PeriodKey(key), copy, innerCt).ConfigureAwait(false);
                        holdsAny = true;

                        if (key == period.Value)
                        {
                            statuses[(sheetDefId, sheetCopyId)] = status;
                        }
                    }
                }

                // ⚠ Accumulators are reset AT THE START of the closure, not next to
                // the declaration: <c>ExecuteInTransactionAsync</c> hands the body to the
                // EF retry strategy (<c>EnableRetryOnFailure</c>), which is
                // entitled to run it again after a transient failure. Without
                // the reset the second pass would add its numbers to the first one's.
                applied = 0;
                versions.Clear();
                validation.Clear();
                seeds.Clear();
                rowWindowChanges.Clear();
                ownerRecalcs.Clear();
                seedTableInstanceId = 0;

                // ⚠ Row versions are taken from the PREVIEW and passed as
                // baseVersion. This is what makes the ordinary write path reject
                // the whole workbook if between preview and apply someone edited the same
                // rows (ECR-CELL-0409) - i.e. the conflict is caught by one
                // check, not two that can diverge.
                //
                // ⚠ The same handler as batch PATCH, with Origin = "Import":
                // a separate write path would mean audit, validation and
                // recalculation work differently for import.
                var requests = diffs
                    .Select(diff => new PatchCellsRequest(
                        diff.TableInstanceId,
                        diff.PeriodKey,
                        CellChangeOrigins.Import,
                        [.. diff.Changes
                            .GroupBy(c => c.RowKey, StringComparer.Ordinal)
                            .Select(g => new PatchRow(
                                g.Key,
                                BaseRowVersion(diff.RowVersions, g.Key),
                                [.. g.Select(c => new PatchCell(
                                    c.ColumnCode,
                                    c.NewValue,
                                    // ✎ D-461: a manual value instead of a formula from the workbook - a fixed import reason.
                                    OverrideReason: c.ReplacesFormula ? PatchCellsHandler.ExcelImportOverrideReason : null,

                                    // A cell of another month is protected by the value the person saw in the preview,
                                    // the row version from it says nothing about such a cell.
                                    Expected: new ExpectedCellValue(c.OldValue),

                                    // The parts the preview showed; none for a cell that was not divided then.
                                    ExpectedParts: seenParts.GetValueOrDefault(
                                        (diff.TableInstanceId, c.RowKey, c.ColumnCode), [])))]))]))
                    .ToList();

                IReadOnlyList<PatchCellsResponse> responses;
                try
                {
                    responses = await patch
                        .HandleWorkbookAsync(requests, seeds, rowWindowChanges, innerCt, statuses, overwritten, ownerRecalcs)
                        .ConfigureAwait(false);
                }
                catch (EcrException error) when (Blame(error, diffs) is { } named)
                {
                    throw named;
                }

                foreach (var response in responses)
                {
                    applied += response.AppliedCells;
                    validation.AddRange(response.Validation);

                    foreach (var (key, version) in response.RowVersions)
                    {
                        versions[key] = version;
                    }
                }

                seedTableInstanceId = diffs.Count > 0 ? diffs[0].TableInstanceId : 0;

                // ⛔ MI-02 (в): the last statement of the transaction - see remarks.
                await recalculation
                    .BeforeCommitAsync(
                        [
                            .. (seeds.Count > 0 ? new[] { plan.PeriodKey } : []).Concat(ownerRecalcs.Select(o => o.PeriodKey)).Distinct()
                                .Select(p => new CalculationTarget(documentId, new PeriodKey(p))),
                        ],
                        EnqueueRecalculationAsync, innerCt)
                    .ConfigureAwait(false);
            },
            ct)
            .ConfigureAwait(false);

        await recalculation.AfterCommitAsync(ct).ConfigureAwait(false);

        // ⛔ L6-11: pulling in row windows - only AFTER the workbook commit, as in the
        // per-item PATCH: a job enqueued inside the transaction would read
        // data before the commit, and after a rollback would be left with no data at all.
        await patch.NotifyRowWindowsAsync(rowWindowChanges, ct).ConfigureAwait(false);

        // Removed ONLY after success: if apply failed on a conflict,
        // the user can look at the preview again, rather than build it
        // anew from a file that may no longer be at hand.
        await previews.RemoveAsync(previewToken, ct).ConfigureAwait(false);

        return new PatchCellsResponse(applied, versions, validation, recalculationJobId);
    }

    /// <summary>Row version from the preview for the apply <c>baseVersion</c> (L6-08).</summary>
    /// <param name="versions">Table row versions at preview time.</param>
    /// <param name="rowKey">Workbook row.</param>
    /// <returns>Version from the preview; if the row was not there then - a zero version that a live row never has.</returns>
    /// <remarks>
    /// ⛔ What it was: a row without a version went with <c>baseVersion = null</c>, and for
    /// <c>PatchCellsHandler</c> that is the intent to CREATE a row (R-B2). Workbook rows are those that
    /// existed at export; a row that disappeared before the preview would be silently recreated
    /// by import, and in a table with a creation ceiling it takes an exclusive sheet lock on top
    /// of the shared one already taken - a hidden deadlock of two imports.
    /// A zero version is an ordinary <c>ECR-CELL-0409</c> conflict ("the row changed").
    /// </remarks>
    public static string BaseRowVersion(IReadOnlyDictionary<string, string> versions, string rowKey)
    {
        ArgumentNullException.ThrowIfNull(versions);
        return versions.GetValueOrDefault(rowKey) ?? MissingRowVersion;
    }

    /// <summary>Zero <c>rowversion</c> in base64: a live row never has such a version.</summary>
    public static readonly string MissingRowVersion = Convert.ToBase64String(new byte[8]);

    /// <summary>
    /// The plan that is actually applied: the saved preview plus row changes
    /// that a person explicitly marked "overwrite" (AN-114, D-338), and these rows grouped
    /// by instance - for the log.
    /// </summary>
    /// <param name="plan">Saved preview plan.</param>
    /// <param name="overwriteRows">Marked rows; <c>null</c>/empty - the plan unchanged (AN-103).</param>
    /// <returns>The plan to apply and the overwritten rows (<c>TableInstanceId</c> → <c>RowKey</c>).</returns>
    /// <remarks>
    /// ⛔ ONLY a row that the preview showed as a "changed after export"
    /// conflict can be overwritten (<see cref="TableDiff.Overwritable"/>). Any other is
    /// a refusal of the whole apply (<c>ECR-IMP-0422</c>, <c>overwriteNotConflict</c>),
    /// not a silent skip: a client that asks to overwrite the wrong thing saw
    /// a different preview. Refusals of rights, type and bounds do not get into <c>Overwritable</c>
    /// at all (<see cref="ImportDiffBuilder"/>), so the flag does not bypass them.
    /// <para>
    /// ⚠ The row version for <c>baseVersion</c> is the same one, from the PREVIEW: the overwrite
    /// is agreed for someone else's value that the person saw; an edit that arrived after the
    /// preview still rejects the workbook with a <c>ECR-CELL-0409</c> conflict.
    /// </para>
    /// </remarks>
    /// <exception cref="BusinessRuleException"><c>ECR-IMP-0422</c> - the row was not a conflict.</exception>
    public static (ImportPlan Plan, IReadOnlyDictionary<long, IReadOnlySet<string>>? Overwritten) Effective(
        ImportPlan plan, IReadOnlyList<ImportOverwriteRow>? overwriteRows)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (overwriteRows is null || overwriteRows.Count == 0)
        {
            return (plan, null);
        }

        // ✎ B27: the mark is on (table, row, INSTANCE): the same table with the same row key stands on every
        // copy sheet, and without the instance a mark on the "Vessel 2" row overwrote "Vessel 1" too. Instance `null` -
        // a pre-B27 client: the former behaviour (all instances with this table and row).
        // fx-import-split-month: a mark with a column is about one divided cell, a mark without it - about the row; neither implies
        // the other. Such a mark always names the instance: the same cell stands on every sheet copy.
        var wanted = new HashSet<(string TableCode, string RowKey, long? TableInstanceId, string? ColumnCode)>();
        foreach (var row in overwriteRows)
        {
            if (row?.TableCode is null || row.RowKey is null)
            {
                throw OverwriteNotConflict(row?.TableCode, row?.RowKey);
            }

            wanted.Add((row.TableCode, row.RowKey, row.TableInstanceId, row.ColumnCode));
        }

        var matched = new HashSet<(string TableCode, string RowKey, long? TableInstanceId, string? ColumnCode)>();
        var overwritten = new Dictionary<long, IReadOnlySet<string>>();
        var tables = new List<TableDiff>(plan.Tables.Count);

        foreach (var diff in plan.Tables)
        {
            var taken = (diff.Overwritable ?? [])
                .Where(c => c.TableCode is not null
                            && (wanted.Contains((c.TableCode, c.RowKey, diff.TableInstanceId, null))
                                || wanted.Contains((c.TableCode, c.RowKey, null, null))))
                .ToList();
            var replaced = (diff.Splits ?? [])
                .Where(s => s.CanReplace
                            && s.Change.TableCode is not null
                            && wanted.Contains((s.Change.TableCode, s.Change.RowKey, diff.TableInstanceId, s.Change.ColumnCode)))
                .ToList();

            if (taken.Count == 0 && replaced.Count == 0)
            {
                tables.Add(diff);
                continue;
            }

            foreach (var change in taken)
            {
                matched.Add((change.TableCode!, change.RowKey, diff.TableInstanceId, null));
                matched.Add((change.TableCode!, change.RowKey, null, null));
            }

            foreach (var change in replaced.Select(s => s.Change))
            {
                matched.Add((change.TableCode!, change.RowKey, diff.TableInstanceId, change.ColumnCode));
            }

            overwritten[diff.TableInstanceId] = taken
                .Concat(replaced.Where(s => s.ChangedSinceExport).Select(s => s.Change))
                .Select(c => c.RowKey)
                .ToHashSet(StringComparer.Ordinal);
            tables.Add(diff with { Changes = [.. diff.Changes, .. taken, .. replaced.Select(s => s.Change)] });
        }

        if (wanted.FirstOrDefault(w => !matched.Contains(w)) is { TableCode: not null } stray)
        {
            throw stray.ColumnCode is null
                ? OverwriteNotConflict(stray.TableCode, stray.RowKey)
                : SplitNotReplaceable(
                    stray.TableCode, stray.RowKey, stray.ColumnCode, ShownName(plan, stray.ColumnCode, stray.TableInstanceId));
        }

        return (plan with { Tables = tables }, overwritten);
    }

    /// <summary>Refusal: asked to overwrite a row that was not a "changed after export" conflict.</summary>
    private static BusinessRuleException OverwriteNotConflict(string? tableCode, string? rowKey)
        => new(
            "ECR-IMP-0422",
            "Only rows that were changed after the workbook was exported can be overwritten.",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["messageKey"] = "err.ECR-IMP-0422.overwriteNotConflict",
                ["tableCode"] = tableCode ?? string.Empty,
                ["rowKey"] = rowKey ?? string.Empty,
            });

    /// <summary>
    /// The name of the column as the preview showed it at a divided cell; <c>null</c> - it showed none there, and then only the code
    /// the client sent is repeated: the column may be one this person must not see.
    /// </summary>
    private static LocalizedText? ShownName(ImportPlan plan, string columnCode, long? tableInstanceId)
        => plan.Tables
            .Where(t => t.TableInstanceId == tableInstanceId)
            .SelectMany(t => t.Splits ?? [])
            .Select(s => s.Change)
            .FirstOrDefault(c => string.Equals(c.ColumnCode, columnCode, StringComparison.Ordinal))?.ColumnNameL10n;

    /// <summary>Refusal: the marked cell is not a divided one the workbook leaves empty.</summary>
    private static BusinessRuleException SplitNotReplaceable(
        string tableCode, string rowKey, string columnCode, LocalizedText? columnName)
        => new(
            "ECR-IMP-0422",
            "Only a divided cell that is empty in the workbook can be replaced.",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["messageKey"] = "err.ECR-IMP-0422.splitNotReplaceable",
                ["tableCode"] = tableCode,
                ["rowKey"] = rowKey,
                ["columnCode"] = columnCode,
                ["columnName"] = columnName,
            });

    /// <summary>
    /// Table sheets of the workbook that apply writes into - in the order in which
    /// their lock is taken (<c>SheetDefId</c> ascending), and the template versions
    /// they were determined by (checked under the structure lock, L6-02).
    /// </summary>
    /// <remarks>
    /// ⚠ Read BEFORE the transaction: this is structure (instance → table → sheet)
    /// that does not change between preview and apply. An instance that is no longer
    /// in the document does not get here - <c>PatchCellsHandler</c> will reject it
    /// with its own refusal.
    /// </remarks>
    private async Task<(IReadOnlyList<(int SheetDefId, long? SheetCopyId)> Sheets, IReadOnlyList<int> TemplateVersions, IReadOnlySet<int> MonthSheets)>
        SheetsInLockOrderAsync(long documentId, PeriodKey period, ImportPlan plan, CancellationToken ct)
    {
        var changed = plan.Tables.Where(t => t.Changes.Count > 0).Select(t => t.TableInstanceId).ToHashSet();
        if (changed.Count == 0)
        {
            return ([], [], new HashSet<int>());
        }

        // Q-17: whether owner routing is in effect for the document (flag + monthly project).
        var routing = monthRouter is { Enabled: true }
                      && await monthRouter.GetDocumentAsync(documentId, ct).ConfigureAwait(false) is not null;
        var monthSheets = new HashSet<int>();

        var instances = await rowStore.GetTableInstancesAsync(documentId, period, ct).ConfigureAwait(false);
        // C-3: a copy instance (RS) has its own key; order `(SheetDefId, SheetCopyId ?? 0)`, like `RecalculationService.EnterSheetsAsync`.
        var sheets = new HashSet<(int SheetDefId, long? SheetCopyId)>();
        var templateVersions = new List<int>();

        foreach (var group in instances.Where(i => changed.Contains(i.TableInstanceId)).GroupBy(i => i.TemplateVersionId))
        {
            templateVersions.Add(group.Key);
            var snapshot = await metadata.GetAsync(group.Key, ct).ConfigureAwait(false);
            var tables = snapshot.Sheets
                .SelectMany(s => s.Tables)
                .ToDictionary(t => t.Id);

            foreach (var instance in group)
            {
                if (tables.TryGetValue(instance.TableDefId, out var table))
                {
                    sheets.Add((table.SheetDefId, instance.SheetCopyId));
                    if (routing && monthRouter!.AppliesToTable(table))
                    {
                        monthSheets.Add(table.SheetDefId);
                    }
                }
            }
        }

        return ([.. sheets.OrderBy(s => s.SheetDefId).ThenBy(s => s.SheetCopyId ?? 0)], templateVersions, monthSheets);
    }

    /// <summary>
    /// Version conflict of the table the workbook stopped at - only with cells that
    /// changed after the preview; <c>null</c> - leave the refusal as is.
    /// </summary>
    /// <remarks>
    /// ⚠ The table number (<c>tableInstanceId</c>) is already carried by the refusal - it is added by the
    /// workbook path (<see cref="PatchCellsHandler.HandleWorkbookAsync"/>) with the same
    /// key that the former per-item loop added here. What remains is what the
    /// handler cannot know: what the preview showed.
    ///
    /// ⛔ F-24: a version conflict is ROW-level, and the write handler lists EVERY
    /// cell of the batch in the mismatching row. For import this meant a list of
    /// cells that nobody but import itself touched: their current
    /// value is exactly what the preview showed as "was". What remains are those that
    /// really changed after the preview - these are what the person needs to check.
    /// </remarks>
    private static ConcurrencyConflictException? Blame(EcrException error, IReadOnlyList<TableDiff> diffs)
    {
        if (error is not ConcurrencyConflictException
            || error.Details is not { } source
            || source.GetValueOrDefault("tableInstanceId") is not string instance
            || source.GetValueOrDefault("conflicts") is not IEnumerable<CellConflictDto> conflicts
            || diffs.FirstOrDefault(d => string.Equals(
                   d.TableInstanceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                   instance,
                   StringComparison.Ordinal)) is not { } diff)
        {
            return null;
        }

        var details = new Dictionary<string, object?>(source, StringComparer.Ordinal)
        {
            ["conflicts"] = ChangedSincePreview(conflicts, diff),
        };

        return new ConcurrencyConflictException(error.ErrorCode, error.Message, details);
    }

    /// <summary>
    /// Mismatches where the cell's current value is NO LONGER what the preview
    /// showed as "was" (F-24).
    /// </summary>
    /// <remarks>
    /// ⚠ A cell without a pair in the plan stays: it is unknown what the preview saw -
    /// and removing a real mismatch is worse than showing an extra one.
    /// </remarks>
    private static List<CellConflictDto> ChangedSincePreview(
        IEnumerable<CellConflictDto> conflicts, TableDiff diff)
    {
        var previewed = new Dictionary<(string RowKey, string ColumnCode), object?>();

        foreach (var change in diff.Changes)
        {
            previewed[(change.RowKey, change.ColumnCode)] = change.OldValue;
        }

        return
        [
            .. conflicts.Where(conflict =>
                conflict.TheirParts is not null
                || !previewed.TryGetValue((conflict.RowKey, conflict.ColumnCode), out var old)
                || !SameScalar(old, conflict.TheirValue)),
        ];
    }

    /// <summary>
    /// Whether it is the same value: from the plan (after JSON - <see cref="JsonElement"/>) and
    /// from the database (a CLR scalar).
    /// </summary>
    private static bool SameScalar(object? previewed, object? current)
    {
        var left = CellValueReader.Normalize(previewed);
        var right = CellValueReader.Normalize(current);

        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        if (TryNumber(left, out var a) && TryNumber(right, out var b))
        {
            return a == b;
        }

        if (right is DateTime date && left is string text
            && DateTime.TryParse(
                text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed == date;
        }

        return string.Equals(
            Convert.ToString(left, System.Globalization.CultureInfo.InvariantCulture),
            Convert.ToString(right, System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    private static bool TryNumber(object value, out decimal number)
    {
        switch (value)
        {
            case decimal d:
                number = d;
                return true;
            case int i:
                number = i;
                return true;
            case long l:
                number = l;
                return true;
            default:
                number = 0;
                return false;
        }
    }

    /// <summary>
    /// Reads and parses a previously saved <see cref="ImportPlan"/>.
    /// </summary>
    /// <param name="previewToken">Preview token.</param>
    /// <param name="documentId">
    /// Apply document; <c>null</c> - the call only COUNTS changes
    /// (<c>CountPendingChangesAsync</c>) and the document is not yet known to the handler.
    /// </param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⚠ Shared by <c>CountPendingChangesAsync</c> and
    /// <c>ApplyAsync</c> (directive №11, T10 #45): the threshold decision
    /// "synchronously or queued" counts changes with THE SAME read by which they are then
    /// applied - a second independent parse of <c>previewToken</c> could
    /// one day count differently from what it applies.
    /// </remarks>
    private async Task<ImportPlan> LoadPlanAsync(string previewToken, long? documentId, CancellationToken ct)
    {
        // ⛔ An empty token is the same "no preview", not `ArgumentException`:
        // it comes from the request body (`{"previewToken": ""}`) and gave a 500.
        var stored = (string.IsNullOrWhiteSpace(previewToken)
                         ? null
                         : await previews.FindAsync(previewToken, ct).ConfigureAwait(false))
                     ?? throw new BusinessRuleException(
                         "ECR-IMP-0422",
                         "Перегляд імпорту не знайдено або його строк вийшов: побудуйте його заново.",

                         // ⛔ F-24: without a key the detail arrived as a Ukrainian
                         // sentence under an English heading.
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-IMP-0422.previewExpired" });

        var plan = JsonSerializer.Deserialize<ImportPlan>(stored, Options)
                   ?? throw new BusinessRuleException(
                       "ECR-IMP-0422", "The saved import preview cannot be read.",
                       new Dictionary<string, object?> { ["messageKey"] = "err.ECR-IMP-0422.previewUnreadable" });

        // ⛔ L1-20: the preview token belongs to the user who built it; someone else's token is the same "no preview"
        // (we do not disclose that it exists). Plans without an owner (before this change) stay valid until they expire.
        if (plan.UserId is { } owner && owner != currentUser.UserId)
        {
            throw new BusinessRuleException(
                "ECR-IMP-0422",
                "Перегляд імпорту не знайдено або його строк вийшов: побудуйте його заново.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-IMP-0422.previewExpired" });
        }

        if (documentId is not null && plan.DocumentId != documentId)
        {
            throw new BusinessRuleException(
                "ECR-IMP-0422",
                $"Перегляд належить документу {plan.DocumentId}, а застосування йде в {documentId}.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-IMP-0422.previewOtherDocument" });
        }

        EnsureAllOrNothing(plan);

        return plan;
    }

    /// <summary>How many forbidden cells are named in a refusal (the rest - only a number).</summary>
    public const int MaxDeniedCellsShown = 20;

    /// <summary>
    /// Whether the preview is built by an assignee with an effective month delegation: at least one cell decision is allowed PRECISELY by
    /// the delegation, or forbidden by the delegation state (Filled / Validated / Deadline passed).
    /// </summary>
    /// <param name="decisions">Access decisions for the whole workbook (instance → cell → decision).</param>
    /// <returns><c>true</c> - the EA model is in effect for this user.</returns>
    /// <remarks>
    /// ⚠ Not "the document has delegations" (<c>AssignmentsPresent</c>): that flag is carried by decisions for the owner
    /// and for outside roles too, while the "all or nothing" rule is about the assignee. <c>LockedByOwner</c> is not counted either:
    /// it is also received by the one who has been given no delegation.
    /// </remarks>
    public static bool IsUnderAssignment(
        IReadOnlyDictionary<long, IReadOnlyDictionary<CellAddress, EditDecision>> decisions)
    {
        ArgumentNullException.ThrowIfNull(decisions);

        foreach (var table in decisions.Values)
        {
            foreach (var decision in table.Values)
            {
                if (decision.ViaAssignment
                    || (!decision.IsAllowed
                        && (decision.Reason is Ecr.Domain.Enums.EditDenyReason.AssignmentFilled
                                or Ecr.Domain.Enums.EditDenyReason.AssignmentValidated
                                or Ecr.Domain.Enums.EditDenyReason.AssignmentExpired
                            or Ecr.Domain.Enums.EditDenyReason.NotAssignedToYou)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// ⛔ RC21 (EA-6, human decision 12.10, quiz 5 №13): a preview of an assignee with a month delegation, containing at least
    /// one cell forbidden to them, is NOT applied AT ALL - 403, nothing written.
    /// </summary>
    /// <param name="plan">Preview plan.</param>
    /// <exception cref="AccessDeniedException"><c>ECR-ACCS-0403</c>, <c>importDeniedCells</c>.</exception>
    /// <remarks>
    /// ⚠ Non-disclosure: only cells the assignee sees (their read columns) are named, up to
    /// <see cref="MaxDeniedCellsShown"/>; cells of hidden columns are only included in <c>deniedCount</c>.
    /// The check is in <see cref="LoadPlanAsync"/>, i.e. BEFORE the "to queue" threshold, BEFORE the transaction and BEFORE any write.
    /// Only for refusals by RIGHTS (<c>ECR-ACCS-0403</c>): a calculated cell, type, bounds and version conflict
    /// stay shown as preview refusals, as before.
    /// </remarks>
    private static void EnsureAllOrNothing(ImportPlan plan)
    {
        // ✎ P53 (human word 12.10 + P2-A): a CHANGE in a monthly column of a closed/submitted/approved month rejects the whole
        // batch - with the same refusal as PATCH (`err.ECR-ACCS-0403.deniedCells`, `reason`). Regardless of delegations.
        var periodDenied = plan.Tables.SelectMany(t => t.PeriodDenied ?? []).ToList();
        if (periodDenied.Count > 0)
        {
            throw new AccessDeniedException(
                "ECR-ACCS-0403",
                $"The import was refused as a whole: {periodDenied.Count} changed cell(s) belong to a closed or submitted month. Nothing was written.",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["messageKey"] = "err.ECR-ACCS-0403.deniedCells",
                    ["deniedCount"] = periodDenied.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["reason"] = periodDenied[0].Reason,
                });
        }

        if (plan.AllOrNothing == true)
        {
            EnsureNoDeniedCells(plan);
        }

        // ✎ AN-143 (human word p53: "all or nothing", refusal on the SERVER): any preview refusal (type, bounds,
        // calculated cell, missing table, etc.) rejects the WHOLE batch - nothing is written. Before, only
        // the client held this (it blocked "Apply"), while a direct call applied valid changes of other rows.
        // ⚠ A "row changed after export" conflict is not a refusal: the person resolves it separately (skip or
        // `overwriteRows`, AN-103/AN-114); the client does not count it as rejected either (`ImportPanel.isRowConflict`).
        // ✎ P1 12.11 (coordinator decision, Land doc 96): a calculated cell (`ECR-CELL-4221`: changed in the workbook or
        // recalculated after export) is a WARNING, not a refusal: the value from the file is not written to it (it is not
        // in the change plan), the rest of the workbook is applied. Before, one such cell rejected the whole batch. A manual value instead of a
        // formula (D-461, `ReplacesFormula`) goes as an ordinary change and is not affected by this.
        var rejectedCount = plan.Tables.Sum(t => t.Rejected.Count(
                                r => !string.Equals(r.MessageKey, ImportMessageKeys.RowChangedSinceExport, StringComparison.Ordinal)
                                     && !ImportMessageKeys.IsCalculatedSkip(r.MessageKey)))
                            + (plan.RejectedOutsideTables ?? 0);
        if (rejectedCount > 0)
        {
            throw new BusinessRuleException(
                "ECR-IMP-0422",
                $"The import was refused as a whole: {rejectedCount} cell(s) in the file were rejected by the preview. Nothing was written.",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["messageKey"] = ImportRejectedMessageKey,
                    ["rejectedCount"] = rejectedCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }
    }

    /// <summary>Catalog key of the refusal "the preview has rejected cells: nothing applied" (AN-143).</summary>
    public const string ImportRejectedMessageKey = "err.ECR-IMP-0422.importHasRejected";

    private static void EnsureNoDeniedCells(ImportPlan plan)
    {
        var denied = new List<ImportRejection>();
        var hiddenCount = 0;
        foreach (var table in plan.Tables)
        {
            var hidden = (table.HiddenDenied ?? [])
                .Select(h => (h.RowKey, h.ColumnCode))
                .ToHashSet();
            foreach (var rejection in table.Rejected.Where(r => r.ReasonCode == "ECR-ACCS-0403"))
            {
                if (hidden.Contains((rejection.RowKey, rejection.ColumnCode)))
                {
                    hiddenCount++;
                }
                else
                {
                    denied.Add(rejection);
                }
            }
        }

        var total = denied.Count + hiddenCount;
        if (total == 0)
        {
            return;
        }

        var shown = denied
            .Take(MaxDeniedCellsShown)
            .Select(r => new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["tableCode"] = r.TableCode,
                ["rowKey"] = r.RowKey,
                ["columnCode"] = r.ColumnCode,
                ["excelCell"] = r.ExcelCell,
                ["messageKey"] = r.MessageKey,
            })
            .ToList();

        throw new AccessDeniedException(
            "ECR-ACCS-0403",
            $"The import was refused as a whole: {total} cell(s) in the file are not allowed to you. Nothing was written.",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["messageKey"] = "err.ECR-ACCS-0403.importDeniedCells",
                ["deniedCount"] = total.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["shownCount"] = shown.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["cells"] = shown,
            });
    }

    /// <summary>Opens the workbook or says that it is not a workbook.</summary>
    /// <remarks>
    /// ⛔ S10: first - <see cref="XlsxSafetyGate"/> (limits of unpacked
    /// size, compression and entry count) OUTSIDE the <c>try</c> below: its
    /// refusal already has a code and key, and ClosedXML does not see an unsuitable package
    /// at all.
    /// </remarks>
    internal static XLWorkbook Open(Stream file)
    {
        XlsxSafetyGate.EnsureSafe(file);

        try
        {
            return new XLWorkbook(file);
        }
        // ⛔ F-07: a file that is not a workbook ClosedXML rejects with anything but
        // what was listed here: text and PDF - `OpenXmlPackageException`,
        // a zip without a workbook part - even a `NullReferenceException` from inside
        // `XLWorkbook.LoadSpreadsheetDocument`. Each of these became a 500. So the
        // filter is not by type but by place: the constructor only PARSES the file, and
        // any failure of it means "this is not a workbook" (cancellation is not a
        // parse failure, it propagates as is).
#pragma warning disable CA1031 // The reason is in the ⛔ above: the list of third-party parser failure types is not closed.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            throw new BusinessRuleException(
                "ECR-IMP-0422", "The file cannot be read as an .xlsx workbook.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-IMP-0422.notAWorkbook" });
        }
    }

    /// <summary>Refusal "the document for the period does not exist or is empty" (one for both reasons, CNT-4).</summary>
    private static NotFoundException PeriodMissing(long documentId, int periodKey)
        => new(
            "ECR-DOC-0404",
            $"Документа {documentId} за період {periodKey} не існує або він порожній.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0404.periodEmpty",
                ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["periodKey"] = periodKey.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    /// <summary>Workbook map from the hidden sheet.</summary>
    /// <remarks>
    /// ⛔ A workbook without a map is not imported: without it it is unknown which table, column and
    /// row stand where.
    /// ⚠ Y5-01 (audit 7): the map itself does NOT protect against shifts - it holds positions at
    /// export time, and a column inserted by the user shifts data one place to the right
    /// just the same. A shift is caught by fingerprints of row labels and column headers
    /// (<see cref="LayoutFingerprint"/>, the check - at the start of <c>ImportDiffBuilder.Build</c>).
    /// </remarks>
    private static ExcelWorkbookMap ReadMap(XLWorkbook workbook)
    {
        if (!workbook.Worksheets.TryGetWorksheet(ExcelWorkbookMap.SheetName, out var sheet))
        {
            throw new BusinessRuleException(
                "ECR-IMP-0422",
                "У книзі немає службового аркуша з картою: імпортувати можна лише файл, "
                + "вивантажений цією системою.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-IMP-0422.noMapSheet" });
        }

        // ⚠ The map consists of all non-empty cells of column A: the exporter
        // cuts it into chunks of 30 000 characters, because Excel does not accept more than
        // 32 767 in one cell (`A7-29`). Workbooks saved before this
        // are read by the same code: they have exactly one chunk.
        // ⛔ CNT-1 (audit 2026-12): the map is the first thing read from a foreign file, before any check of it. Before that
        // `GetString()` EVALUATED a formula in column A (a string formula without a stored result became the map JSON).
        // Export writes the map as text only, so any formula here is a corrupted map, and only text is read.
        var cells = sheet.Column(1)
            .CellsUsed()
            .OrderBy(c => c.Address.RowNumber)
            .ToList();
        var json = cells.Any(c => c.HasFormula)
            ? null
            : string.Concat(cells.Select(c => ImportCellReader.Value(c).ToString(System.Globalization.CultureInfo.InvariantCulture)));

        ExcelWorkbookMap? map;

        try
        {
            map = string.IsNullOrWhiteSpace(json)
                ? null
                : JsonSerializer.Deserialize<ExcelWorkbookMap>(json, Options);
        }
        catch (JsonException)
        {
            // ⚠ A hand-corrupted map - the same refusal as an empty one, not a 500.
            map = null;
        }

        return map
               ?? throw new BusinessRuleException(
                   "ECR-IMP-0422", "The workbook map is empty or damaged.",
                   new Dictionary<string, object?> { ["messageKey"] = "err.ECR-IMP-0422.mapBroken" });
    }

    /// <summary>
    /// Codes of reference book records (<c>RegistryDefId</c> → code → <c>Id</c>) and records that
    /// apply would reject by <c>C7</c> (<c>Id</c> → key of the preview refusal text).
    /// </summary>
    /// <remarks>
    /// ⛔ Y5-03 (audit 7). <see cref="IRegistryStore.ListEntriesAsync"/> returns ALL records
    /// - deleted, disabled, not in force - and the code of such a record was resolved in the preview into
    /// an ordinary change. Apply (<c>PatchCellsHandler.CheckLookupStandings</c>)
    /// rejected it with <c>ECR-CELL-4223</c> for the WHOLE workbook, after an already approved preview.
    /// Now the record state is computed here by the same rule and in the same order of reasons
    /// (deleted → disabled → not in force on the last day of the period, D-158), and
    /// <see cref="ImportDiffBuilder"/> rejects such a cell with a single preview refusal.
    /// A value already in the cell is not a new choice (as in C7): it is filtered out
    /// earlier by the comparison with the current one.
    /// </remarks>
    private async Task<(IReadOnlyDictionary<int, IReadOnlyDictionary<string, long>> Codes,
        IReadOnlyDictionary<long, string> Unusable,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> Ambiguous,
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, long>> Hidden)> LookupsAsync(
        TemplateVersionSnapshot snapshot, long documentId, int periodKey, AccessProfile profile, CancellationToken ct)
    {
        var registryIds = snapshot.ColumnsById.Values
            .Where(c => !c.IsDeleted && c.LookupRegistryDefId is not null)
            .Select(c => c.LookupRegistryDefId!.Value)
            .Distinct()
            .ToList();

        var result = new Dictionary<int, IReadOnlyDictionary<string, long>>();
        var unusable = new Dictionary<long, string>();
        var ambiguousByTarget = new Dictionary<int, IReadOnlyDictionary<string, string>>();
        var hiddenByTarget = new Dictionary<int, IReadOnlyDictionary<string, long>>();

        if (registryIds.Count == 0)
        {
            return (result, unusable, ambiguousByTarget, hiddenByTarget);
        }

        // Effective date is the last day of the period (D-158), as in the grid picker and in C7.
        var bounds = periods is null
            ? null
            : await periods.FindPeriodBoundsAsync(documentId, periodKey, ct).ConfigureAwait(false);
        var asOf = bounds?.PeriodEnd;

        // Decision 26.10: the document project - only for a profile without a global View with scoped roles.
        var viewProject = Ecr.Application.Permits.Groups.LookupTargetMatcher.ViewProjectNeeded(profile)
            ? await access.DocumentProjectIdAsync(documentId, ct).ConfigureAwait(false)
            : null;

        foreach (var registryId in registryIds)
        {
            // Permits PRMG: a group target = union of member registry records; for the rest - records of the registry itself.
            var targetEntries = await Ecr.Application.Permits.Groups.LookupTargetEntries
                .ListAsync(registries, groups, registryId, ct, profile, viewProject).ConfigureAwait(false);
            Ecr.Application.Permits.Groups.LookupTargetEntries.BuildImportCodes(targetEntries, out var codes, out var ambiguous);
            result[registryId] = codes;
            if (ambiguous.Count > 0)
            {
                ambiguousByTarget[registryId] = ambiguous;
            }

            foreach (var entry in targetEntries.Select(e => e.Entry))
            {
                var reason = entry.IsDeleted ? ImportMessageKeys.LookupDeleted
                    : !entry.IsActive ? ImportMessageKeys.LookupInactive
                    : asOf is { } date && !entry.IsValidOn(date) ? ImportMessageKeys.LookupNotValidOnDate
                    : null;

                if (reason is not null)
                {
                    unusable[entry.Id] = reason;
                }
            }

            // ⛔ C-12 (audit 2026-11): export writes the code from the FULL list, while the codes above are only records the profile
            // can choose. The code of a record the profile cannot choose, already in the cell, became "unrecognised" and
            // rejected the whole workbook. Codes of such records are kept separately: `ImportDiffBuilder` recognises them ONLY as an unchanged
            // current value (otherwise - as a non-existent code, with no existence oracle, S18).
            var allEntries = await Ecr.Application.Permits.Groups.LookupTargetEntries
                .ListAsync(registries, groups, registryId, ct).ConfigureAwait(false);
            var choosable = targetEntries.Select(e => e.Entry.Id).ToHashSet();
            Ecr.Application.Permits.Groups.LookupTargetEntries.BuildImportCodes(allEntries, out var allCodes, out _);
            var hidden = allCodes.Where(p => !choosable.Contains(p.Value))
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            if (hidden.Count > 0)
            {
                hiddenByTarget[registryId] = hidden;
            }
        }

        return (result, unusable, ambiguousByTarget, hiddenByTarget);
    }
}

/// <summary>Import plan saved between preview and apply.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKey">Period.</param>
/// <param name="Tables">Table diffs.</param>
/// <param name="UserId">User who built the preview (L1-20); <c>null</c> - a plan from before the binding.</param>
/// <param name="TemplateVersionId">
/// Template version the preview was built on (L6-02 / N1-04); <c>null</c> - a plan from before this change,
/// the version check is then only by instances read at apply time.
/// </param>
/// <param name="AllOrNothing">
/// ✎ RC21 (EA-6, human decision 12.10): the preview was built by an assignee with an effective month delegation
/// (<see cref="ExcelImporter.IsUnderAssignment"/>). Then at least one cell forbidden to them by rights
/// rejects the WHOLE change list on apply - nothing is written. <c>null</c>/<c>false</c> -
/// the former behaviour (forbidden cells are only shown, the rest is applied).
/// </param>
/// <param name="RejectedOutsideTables">
/// ✎ AN-143 (human decision p53 "all or nothing"): preview refusals absent from <c>Tables[].Rejected</c> -
/// a table from the file is missing/the sheet was renamed, values outside table rows. Together with table refusals
/// they reject the apply entirely. <c>null</c> - a plan from before this change.
/// </param>
public sealed record ImportPlan(
    long DocumentId,
    int PeriodKey,
    IReadOnlyList<TableDiff> Tables,
    int? UserId = null,
    int? TemplateVersionId = null,
    bool? AllOrNothing = null,
    int? RejectedOutsideTables = null);
