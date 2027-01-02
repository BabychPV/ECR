using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// R4: a row added after a month was approved is not part of that month (<c>LateRowRule</c>), so whoever shows or counts rows has
/// to ask the rule. A reader that is forgotten shows or counts more rows than the others. Therefore every place that reads the
/// rows is listed here with its class; a new one is red until somebody has decided about it.
/// </summary>
/// <remarks>
/// <para>The first month of the year holds the rows of the whole year: the rule is asked per month and never inside the row store.</para>
/// <para>
/// Not seen by this search: a reader that starts from the journal of rows (<c>aud.RowChange</c>), as <c>StaleInputChanges</c> does.
/// </para>
/// <para>Mutation: add <c>db.TableRows</c> to any other file, or remove a line of the list - red.</para>
/// </remarks>
public sealed class LateRowReadersGuardTests
{
    /// <summary>What a place has to do with a late row.</summary>
    private enum Use
    {
        /// <summary>Shows, exports, checks or counts the rows of a month: has to ask the rule.</summary>
        Shown,

        /// <summary>Finds a row by an id or a key it was given, or describes a row somebody else has chosen.</summary>
        Known,

        /// <summary>Creates, changes or removes rows: a late one stays a row of the year. Does not put it into an approved month.</summary>
        Writer,

        /// <summary>Works on all rows whatever the month shows: maintenance, archive, deletion, is something used, planning.</summary>
        Whole,

        /// <summary>Hands out what it is asked for. Its callers are in this list.</summary>
        Store,

        /// <summary>Ought to ask the rule and does not yet; the reason says what it still reads. To be decided, not an example.</summary>
        Open,
    }

    private static readonly Dictionary<string, (Use Use, int Places, string Reason)> Reviewed = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Infrastructure/Persistence/BindingCondition.cs"] = (Use.Known, 3, "The row of a result, by its key: whether it meets the condition of the binding, and whether a cell of the condition was changed, also under the column of the version that was left."),
        ["src/Ecr.Adapters.Excel/ExcelExporter.cs"] = (Use.Shown, 2, "Rows of the exported file."),
        ["src/Ecr.Adapters.Excel/ExcelImporter.cs"] = (Use.Shown, 2, "Rows a file is compared with; the late row is not in the month that is imported."),
        ["src/Ecr.Application/Audit/CellChangeRowPositions.cs"] = (Use.Known, 1, "Position of a row in the history of a cell."),
        ["src/Ecr.Application/Documents/CalculationIssueHints.cs"] = (Use.Known, 1, "Values for issues that were already chosen."),
        ["src/Ecr.Application/Documents/CalculationIssueHints.Year.cs"] = (Use.Known, 1, "The same for all months of a year."),
        ["src/Ecr.Application/Documents/CalculationReasonsReadCache.cs"] = (Use.Open, 6, "Why a cell has no result, for the rows of the opened month and of the first month. Still reads the late rows of the first month."),
        ["src/Ecr.Application/Documents/CreateRowHandler.cs"] = (Use.Writer, 2, "Creates a row in every month of the year."),
        ["src/Ecr.Application/Documents/DocumentDataExporter.cs"] = (Use.Shown, 1, "Rows of the data export."),
        ["src/Ecr.Application/Documents/EventMonthsExport.cs"] = (Use.Shown, 1, "Rows of the event tables in every month of an exported year."),
        ["src/Ecr.Application/Documents/GetTableSliceHandler.cs"] = (Use.Shown, 4, "The grid."),
        ["src/Ecr.Application/Documents/MirroredRowCreation.cs"] = (Use.Writer, 1, "Which months already have the row that is created."),
        ["src/Ecr.Application/Documents/PatchCellStylesHandler.cs"] = (Use.Known, 2, "Colour of a named row, and its name in a refusal."),
        ["src/Ecr.Application/Documents/PatchCellsHandler.MonthRouting.cs"] = (Use.Writer, 2, "Finds or creates the row of the month a value is kept in."),
        ["src/Ecr.Application/Documents/PatchCellsHandler.PermitValidity.cs"] = (Use.Known, 1, "The permit of an edited row."),
        ["src/Ecr.Application/Documents/PatchCellsHandler.RowNames.cs"] = (Use.Known, 1, "Name of a row in a refusal."),
        ["src/Ecr.Application/Documents/PatchCellsHandler.Workbook.cs"] = (Use.Writer, 4, "Edited rows of a workbook, and the ceiling of the number of rows."),
        ["src/Ecr.Application/Documents/PatchCellsHandler.cs"] = (Use.Writer, 6, "Edited rows; a late row stays editable."),
        ["src/Ecr.Application/Documents/RequiredInputs/GetDocumentRequiredInputsHandler.cs"] = (Use.Shown, 1, "Which required cells of the month are empty."),
        ["src/Ecr.Application/Documents/RequiredInputs/GetRequiredInputsHandler.cs"] = (Use.Shown, 2, "Which required cells of the month are empty."),
        ["src/Ecr.Application/Documents/RowsLeftOut.cs"] = (Use.Known, 1, "Numbers of the rows somebody has just added, for the message that approved months do not take them."),
        ["src/Ecr.Application/Documents/StepTableReads.cs"] = (Use.Known, 1, "Number of a row a recorded step of a calculation has read."),
        ["src/Ecr.Application/Documents/ValidateDocumentHandler.cs"] = (Use.Shown, 2, "Issues of the month."),
        ["src/Ecr.Application/Integration/RawData/CellSourceHandler.cs"] = (Use.Known, 1, "Source of one cell the user opened."),
        ["src/Ecr.Application/Permits/Bindings/PreviewPermitBindingHandler.cs"] = (Use.Writer, 1, "Which rows a refresh from the permit would add."),
        ["src/Ecr.Application/Permits/Bindings/RefreshPermitBindingHandler.cs"] = (Use.Writer, 1, "Adds rows from the permit; an approved month is refused."),
        ["src/Ecr.Application/Permits/History/PermitHistoryHandlers.cs"] = (Use.Shown, 2, "Permits of the rows of the month."),
        ["src/Ecr.Application/Permits/History/PermitHistorySupport.cs"] = (Use.Known, 1, "Permit history of one row."),
        ["src/Ecr.Application/Permits/History/SaveCellSplitsHandler.cs"] = (Use.Known, 1, "Split of the month of one row."),
        ["src/Ecr.Application/Recalculation/CopyPass.cs"] = (Use.Known, 1, "Rows that a copy of a sheet reads after an edit of another sheet; read for RecalculationService, which decides what of an approved month is written."),
        ["src/Ecr.Application/Recalculation/RecalculationService.cs"] = (Use.Open, 2, "Recalculates an approved month only when somebody orders it. Its sums and those of the month leave the late rows out (F13), each late row gets its own numbers. Those of another month a formula refers to stay out as well."),
        ["src/Ecr.Application/Security/LateRows.cs"] = (Use.Shown, 1, "Rows of a table that is read in pages: its sums, filter, sort and manual cells count the rows the grid shows."),
        ["src/Ecr.Application/Validation/PermitCoverageIssues.cs"] = (Use.Shown, 2, "Permit checks of the month."),
        ["src/Ecr.Application/Validation/RelationCheckRunner.cs"] = (Use.Shown, 1, "Relation checks of the month."),
        ["src/Ecr.Application/Workflow/ApprovalSnapshotRefresh.cs"] = (Use.Known, 1, "Checks before the approval of a submitted month, so no row of it is late."),
        ["src/Ecr.Application/Workflow/SubmitSheetHandler.cs"] = (Use.Known, 2, "Checks before the submission of a month that is not approved, so no row of it is late."),
        ["src/Ecr.Calculations/CalculationInputBuilder.cs"] = (Use.Open, 2, "Input of a calculation, also from another month. Still reads the late rows of the first month."),
        ["src/Ecr.Calculations/MethodologyResolver.cs"] = (Use.Known, 3, "Rows of the month that is being calculated; an approved month is not, see RecalculationService."),
        ["src/Ecr.Calculations/MonthColumnArgumentsModule.cs"] = (Use.Open, 2, "Arguments from the columns of other months. Still reads the late rows of the first month."),
        ["src/Ecr.Calculations/ScriptRuntime.cs"] = (Use.Shown, 2, "Rows of a table a script reads: those an approved sheet of the month does not have are left out, its own ones and, for a number of the year, those of another sheet too (F13)."),
        ["src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.cs"] = (Use.Writer, 6, "Rows collected values are written to, also where a year table keeps them in another month."),
        ["src/Ecr.Infrastructure/Jobs/EmptiedWindowCells.cs"] = (Use.Writer, 2, "The row of a cell a person emptied: the source is asked for its number again."),
        ["src/Ecr.Infrastructure/Jobs/CalculationConsistencyChecks.cs"] = (Use.Known, 5, "Rows without a result; approved instances are left out before the rows are read."),
        ["src/Ecr.Infrastructure/Jobs/MonthRowsCheck.cs"] = (Use.Whole, 1, "Whether a copy that is not read holds a typed value."),
        ["src/Ecr.Infrastructure/Jobs/ConsistencyCheckJob.cs"] = (Use.Whole, 1, "Broken references of all rows."),
        ["src/Ecr.Infrastructure/Jobs/EditAutoRecalculation.cs"] = (Use.Whole, 1, "What an edit has to recalculate; a wider answer only costs time."),
        ["src/Ecr.Infrastructure/Jobs/FirstEditWarmer.cs"] = (Use.Whole, 4, "Runs the queries once with an id that does not exist."),
        ["src/Ecr.Infrastructure/Jobs/MaterializationScheduler.PermitRows.cs"] = (Use.Writer, 1, "Which months still need rows from the permit."),
        ["src/Ecr.Infrastructure/Jobs/MaterializationScheduler.Windows.cs"] = (Use.Writer, 1, "Rows of an opened month whose time window waits for the source, for the collection; no month that is not open. Held in memory one month at a time (about 5 to 10 MB for 200 documents)."),
        ["src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.CellBindings.cs"] = (Use.Writer, 1, "Rows collected values are written to."),
        ["src/Ecr.Infrastructure/Persistence/OwnerCellsAtCommit.cs"] = (Use.Writer, 1, "The row of a number the collection has just written, in the month that keeps it."),
        ["src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.Settled.cs"] = (Use.Known, 2, "The row of a bound cell, found by the key of the binding: does the cell have the value of the source, does a person hold it."),
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.YearResults.cs"] = (Use.Shown, 2, "Which rows an approved month shows: only their results of the year are held."),
        ["src/Ecr.Infrastructure/Jobs/RowWindowFetchJob.cs"] = (Use.Writer, 1, "Period of validity of the rows that data is collected for."),
        ["src/Ecr.Infrastructure/Jobs/SourceDocumentChangeHook.cs"] = (Use.Whole, 1, "Which months a page has cells for, those of deleted and late rows too: the readers of these months are told."),
        ["src/Ecr.Infrastructure/Jobs/SourceEventSyncJob.cs"] = (Use.Writer, 12, "Adds and removes rows from source events."),
        ["src/Ecr.Infrastructure/Jobs/SourceRefreshJob.cs"] = (Use.Known, 1, "Whether the row of a refused time window still exists; an approved month is not refreshed."),
        ["src/Ecr.Infrastructure/Jobs/UnlockedMonthRecalculation.cs"] = (Use.Known, 4, "Rows of the template that a new version added: they belong to every month and are never late."),
        ["src/Ecr.Infrastructure/Jobs/WaitingValueSweep.cs"] = (Use.Whole, 2, "Is the row of a stored waiting value deleted; shows nothing."),
        ["src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.LateRows.cs"] = (Use.Known, 2, "A21: whether an approved month has the row a value was typed into; the rule of late rows itself, in SQL."),
        ["src/Ecr.Infrastructure/Jobs/AddedOrDeletedRows.cs"] = (Use.Known, 1, "Keys of the rows a value was typed into, to find in the journal whether one of them was added or deleted since. Whether an approved month has the row is asked by ReaderMonthMarks.LateRows.cs."),
        ["src/Ecr.Infrastructure/Jobs/OutOfDateMarks.cs"] = (Use.Whole, 1, "Whether a month without a run has a stored calculated value of a formula that reads the header, as StaleFormulaRegistries does for a registry: a late row has its number too, and without it nobody would be told that this number is old."),
        ["src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.cs"] = (Use.Known, 4, "Row of a value changed after the approval: the value of a late row marks no month (the rule in SQL, with the mark, the row of the template and the mirror), the month of a row of the template that has one, and on which copy of the sheet the row is."),
        ["src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.Formulas.cs"] = (Use.Known, 1, "Name and sheet copy of the row of a changed value that a formula of an approved month reads; the value of a late row marks no month, by the same text of the rule as in ApprovedReadsMark.cs."),
        ["src/Ecr.Infrastructure/Persistence/ArchiveAwareCellReader.cs"] = (Use.Store, 9, "Cells, rows and names of rows, archived or not; the caller asks the rule."),
        ["src/Ecr.Infrastructure/Persistence/ArchivedOwnerCells.cs"] = (Use.Store, 3, "Rows and owner cells of an archived month for MonthRoutedCellStore; the caller asks the rule."),
        ["src/Ecr.Infrastructure/Persistence/AuditReader.ChangedCellMarks.cs"] = (Use.Known, 7, "Cells changed since a submission; a sheet that waits for a decision has no approval a row could be later than."),
        ["src/Ecr.Infrastructure/Persistence/AuditReader.Lineage.cs"] = (Use.Known, 1, "Cells of the rows of an audit record."),
        ["src/Ecr.Infrastructure/Persistence/AuditReader.PermitLabels.cs"] = (Use.Known, 2, "Label of the row of an audit record."),
        ["src/Ecr.Infrastructure/Persistence/AuditReader.SubmittedSheet.cs"] = (Use.Known, 2, "Rows of the changes since a submission, and rows of other months to leave out; a sheet that waits for a decision has no approval a row could be later than."),
        ["src/Ecr.Infrastructure/Persistence/AuditReader.cs"] = (Use.Known, 1, "Key of the row of an audit record."),
        ["src/Ecr.Infrastructure/Persistence/CalculationResultStore.WithoutInstance.cs"] = (Use.Known, 1, "The row of a result of an approved sheet, by its key: the result is copied as it is."),
        ["src/Ecr.Infrastructure/Persistence/CalculationResultStore.Year.cs"] = (Use.Open, 4, "Rows and cells for the year view, which shows the late rows of the first month."),
        ["src/Ecr.Infrastructure/Persistence/CellSourceStore.cs"] = (Use.Known, 3, "Source of one cell the user opened."),
        ["src/Ecr.Infrastructure/Persistence/CellStyleStore.cs"] = (Use.Known, 2, "Colours by row id; a row that is not shown shows none."),
        ["src/Ecr.Infrastructure/Persistence/ConsistencyIssueReader.cs"] = (Use.Known, 2, "Where the row of a finding is."),
        ["src/Ecr.Infrastructure/Persistence/DocumentDeletionStore.cs"] = (Use.Whole, 5, "Counts and deletes the rows of a document."),
        ["src/Ecr.Infrastructure/Persistence/DocumentPurgeStore.cs"] = (Use.Whole, 1, "Deletes a document."),
        ["src/Ecr.Infrastructure/Persistence/DocumentSheetCopyStore.cs"] = (Use.Whole, 2, "Deletes a sheet copy: the rows are listed, then deleted in portions."),
        ["src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.MonthCopies.cs"] = (Use.Known, 4, "Values of month columns kept in the first month, as SourceDocumentCompositionReader takes them; an approved month takes none for a late row. Three places are one read of a page: its first and last row, the rows as one range, or row by row."),
        ["src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.Planned.cs"] = (Use.Whole, 1, "Whether a page of a source has a row of the template: a move gives it another stamp, late or not, and the state of the source counts them all."),
        ["src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.States.cs"] = (Use.Open, 7, "State of a source month. Still reads the late rows of the first month. Six places are two reads of an instance, three each: its first and last row, the rows as one range, or row by row."),
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.cs"] = (Use.Writer, 29, "Moves the rows of a document to another template version, and compares them before that."),
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.TypedNumbers.cs"] = (Use.Whole, 1, "Typed numbers the next load may replace after a move, those of late rows too: they can be lost like the others."),
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.WithoutFormula.cs"] = (Use.Writer, 3, "Takes away the numbers of formulas the new version does not have; a submitted or approved month keeps all of its own, a late row too. The other places are the table and the key of rows known by id, and whether another quarter keeps a number the same parts divide (F308)."),
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionStore.cs"] = (Use.Shown, 2, "Content of a submission: a late row must not look like a change since the approval. The other place is the label of a known row."),
        ["src/Ecr.Infrastructure/Persistence/EcrDbContext.cs"] = (Use.Whole, 1, "The table itself."),
        ["src/Ecr.Infrastructure/Persistence/FieldMapConversionStore.OfProject.cs"] = (Use.Whole, 2, "The same after a move of one project, for its documents."),
        ["src/Ecr.Infrastructure/Persistence/FieldMapConversionStore.cs"] = (Use.Whole, 2, "Numbers of people in the cells that a binding fills, and the journal of their rows."),
        ["src/Ecr.Infrastructure/Persistence/FormulaErrorStore.cs"] = (Use.Known, 4, "Formula errors that are stored, as in 18-document-issue-counts.sql, and the number of a row, which a later id never moves."),
        ["src/Ecr.Infrastructure/Persistence/FormulaOverrideStore.cs"] = (Use.Known, 6, "Manual values somebody entered; an approved month takes none."),
        ["src/Ecr.Infrastructure/Persistence/OutdatedYearResults.cs"] = (Use.Known, 3, "Counts the rows the approval covers, and tells an edit of a late row from another one: the late ones are named by LateRowYearResults."),
        ["src/Ecr.Infrastructure/Persistence/LateRowYearResults.cs"] = (Use.Known, 4, "The late rows themselves: which of them have no result of the year, and the values that say whether the methodology counts them."),
        ["src/Ecr.Infrastructure/Persistence/LateRowReader.cs"] = (Use.Shown, 2, "The rule itself for the rows of instances, live or archived."),
        ["src/Ecr.Infrastructure/Persistence/MonthRoutedCellStore.cs"] = (Use.Store, 8, "Cells of the month a value is kept in, joined by the key of the row; the caller asks the rule. Two count rows to choose the cheaper read."),
        ["src/Ecr.Infrastructure/Persistence/NormalizedCellStore.cs"] = (Use.Store, 6, "Cells of an instance, and the claim of an edited row; the caller asks the rule. Four places are the one source of the rows of a slice (F260): with the seek by the table, twice in its line, and without it for the two reads of named rows."),
        ["src/Ecr.Infrastructure/Persistence/OrphanScanner.cs"] = (Use.Whole, 3, "Marks rows whose registry entry is gone."),
        ["src/Ecr.Infrastructure/Persistence/OverrideMarkOwnerRepair.cs"] = (Use.Whole, 2, "Moves marks to the month the value is kept in."),
        ["src/Ecr.Infrastructure/Persistence/PageCellReader.cs"] = (Use.Store, 1, "Cells of the rows of a page, by id; the caller asks the rule."),
        ["src/Ecr.Infrastructure/Persistence/PermitBindingService.Year.cs"] = (Use.Writer, 3, "A new row of the permit goes to the month and to the first month of the year; an approved first month does not show it."),
        ["src/Ecr.Infrastructure/Persistence/PermitBindingService.cs"] = (Use.Writer, 4, "Adds and refreshes rows from the permit."),
        ["src/Ecr.Infrastructure/Persistence/PermitDataMonthsReader.cs"] = (Use.Open, 1, "Months with data for a permit: shared numbers of a late row lie in the first month."),
        ["src/Ecr.Infrastructure/Persistence/ArchivedEntryUsage.cs"] = (Use.Whole, 8, "Is an entry used by any archived row; two places ask whether PermitStore counts the live copy already, a late row like any other: it counts those too (F308)."),
        ["src/Ecr.Infrastructure/Persistence/PermitHistoryUsage.cs"] = (Use.Whole, 3, "Is a permit used by any row."),
        ["src/Ecr.Infrastructure/Persistence/PermitTaskStore.cs"] = (Use.Whole, 5, "Does a row still need its permit replaced: a late row is no part of the approved month, but the months after it need the permit. Three places are the row, by its cell, by the cell in the documents of one owner, and by its history; the other two are the same row in a later month."),
        ["src/Ecr.Infrastructure/Persistence/PermitStore.cs"] = (Use.Whole, 6, "Documents that use a permit; for the types in two ways, by how many cells they have. The list of its places names a late row too, under its month: a permit that is still used must not look unused."),
        ["src/Ecr.Infrastructure/Persistence/ProjectPurgeStore.cs"] = (Use.Whole, 1, "Deletes a project."),
        ["src/Ecr.Infrastructure/Persistence/RegistryStore.cs"] = (Use.Whole, 1, "Documents that use a registry entry."),
        ["src/Ecr.Infrastructure/Persistence/RowHold.cs"] = (Use.Known, 1, "Locks the rows a cell write names, by key, before their cells; shows and counts nothing."),
        ["src/Ecr.Infrastructure/Persistence/RowLockStore.cs"] = (Use.Known, 2, "Rows a lock names, by key."),
        ["src/Ecr.Infrastructure/Persistence/RowMonthFillDoubts.cs"] = (Use.Whole, 3, "Whether two months keep the same rows and values, once after the update; shows nothing."),
        ["src/Ecr.Infrastructure/Persistence/RowStore.cs"] = (Use.Store, 23, "The rows themselves; it creates them and answers for an instance, and says which months have any. Never filter here: the first month holds the rows of the whole year."),
        ["src/Ecr.Infrastructure/Persistence/RuleCoverageReader.cs"] = (Use.Whole, 1, "Combinations of values no rule covers."),
        ["src/Ecr.Infrastructure/Persistence/SharedReadChangesReader.cs"] = (Use.Known, 1, "Whether the row of a journal record stands in a copy of the sheet, by its id. A late row counts as a change: a kept number is kept once more, and no row is shown."),
        ["src/Ecr.Infrastructure/Persistence/SheetChangeStore.cs"] = (Use.Known, 2, "Which rows changed since a moment, so that an open page reads them again."),
        ["src/Ecr.Infrastructure/Persistence/ArchivedSourceDocuments.cs"] = (Use.Known, 2, "The archived twin of SourceDocumentCompositionReader."),
        ["src/Ecr.Infrastructure/Persistence/SourceDocumentCompositionReader.cs"] = (Use.Known, 2, "Values of month columns; an approved month takes none for a late row."),
        ["src/Ecr.Infrastructure/Persistence/SoughtRows.cs"] = (Use.Store, 4, "The row of a cell or of a segment, by its key; two places in each of two lines. Whoever takes rows from it is counted in this list."),
        ["src/Ecr.Infrastructure/Persistence/SourceDocumentReader.cs"] = (Use.Whole, 1, "Newest change of the year; a late row makes it newer once and changes no value."),
        ["src/Ecr.Infrastructure/Persistence/SourceEmptyMonths.cs"] = (Use.Known, 2, "Starts from results; an approved month has none for a late row. The second place is the same rows in the archive."),
        ["src/Ecr.Infrastructure/Persistence/SourceEventViewStore.cs"] = (Use.Known, 1, "The row a source event was written to."),
        ["src/Ecr.Infrastructure/Persistence/Sql/03-archive-proc.sql"] = (Use.Whole, 35, "Archives and restores all rows; three places are only the name of the table in a refusal."),
        ["src/Ecr.Infrastructure/Persistence/Sql/05-rpt-views.sql"] = (Use.Shown, 33, "Report views; two places are the rule itself, rpt.fn_LateRow; six (F60) read the values of the first month of a year layout that its approval leaves out, for columns added later. In a year layout the first month carries the values of the whole year, so its late rows stay. The long views show a value only under the month that owns it, so they no longer read the rows of that month for the copies in other months (area-f-owner-month-once). The rows hidden in other months are left out. One place only asks which condition of a binding a row meets; the rows of a stable view are joined in one of two places of the text, before the sheet or after it. Four (F171: rpt.fn_PermitOfRow, rpt.fn_PermitOfYear and the two joins of the archive in rpt.v_CalculationResult) show no row and count none: they look up the permit written in the row that a result of a methodology names already, and an approved month has no result for a late row; the same look-up of rpt.v_DocumentNumbersByPermit is made for cells that have passed the rule."),
        ["src/Ecr.Infrastructure/Persistence/Sql/12-archive-tables.sql"] = (Use.Whole, 10, "The archive table itself and its indexes."),
        ["src/Ecr.Infrastructure/Persistence/Sql/17-rpt-datasets.sql"] = (Use.Open, 2, "Which months of a year sheet have a value; takes the rows the report views show, so it is decided together with 05-rpt-views.sql."),
        ["src/Ecr.Infrastructure/Persistence/Sql/18-document-issue-counts.sql"] = (Use.Known, 5, "Formula errors that are stored; an approved month gets none for a late row, it is not calculated. The other four are the parts of OutdatedYearResults and LateRowYearResults, which name the late rows apart."),
        ["src/Ecr.Infrastructure/Persistence/Sql/integrity/data-integrity-invariants.sql"] = (Use.Whole, 3, "Integrity checks over all rows."),
        ["src/Ecr.Infrastructure/Persistence/PartialRunInheritance.cs"] = (Use.Known, 1, "F398: whether the first run of a month has left a number of an approved sheet as it was; the rule of late rows itself, in SQL: the run calculates those."),
        ["src/Ecr.Infrastructure/Persistence/StaleFormulaRegistries.cs"] = (Use.Whole, 1, "Whether a month without a run has a stored calculated value of a formula that reads a changed registry. In a year layout a late row has its number of the year in the first month and the page of the year shows it; without the row nobody would be told that this number is old (MonthMirrorRowsApiTests.LateRowRegistry)."),
        ["src/Ecr.Infrastructure/Persistence/SystemHealthStore.cs"] = (Use.Known, 1, "Values of the month; an approved month takes none for a late row."),
        ["src/Ecr.Infrastructure/Persistence/TableFillStore.Archive.cs"] = (Use.Store, 4, "The counters of a month in the archive; TableFillStore.cs asks the rule and hands the late rows over."),
        ["src/Ecr.Infrastructure/Persistence/TableFillStore.cs"] = (Use.Shown, 4, "Fill counters of the month."),
        ["src/Ecr.Infrastructure/Persistence/TableQueryCellReader.cs"] = (Use.Store, 2, "Cells of a few columns of an instance; the caller keeps those of the rows it got from LateRows."),
        ["src/Ecr.Infrastructure/Persistence/TableRowStateReader.cs"] = (Use.Known, 1, "State of the rows of a page, by id."),
        ["src/Ecr.Infrastructure/Persistence/TableTotalsReader.cs"] = (Use.Store, 3, "Sums of an instance without the rows the caller names, and its version; the caller asks the rule."),
        ["src/Ecr.Infrastructure/Persistence/TemplateVersionDiscardStore.cs"] = (Use.Whole, 2, "Is a version used by any row."),
        ["src/Ecr.Infrastructure/Persistence/WaitingIssueReader.cs"] = (Use.Known, 1, "The cell of a stored waiting value, by its row key."),
        ["src/Ecr.Infrastructure/Persistence/WaitingValueStore.cs"] = (Use.Known, 1, "The cell of a stored waiting value, by its row key: is the approved value a person left still there."),
        ["src/Ecr.Infrastructure/Persistence/WhereUsedStore.cs"] = (Use.Whole, 1, "Is a column used by any row."),
        ["src/Ecr.Infrastructure/Persistence/WorkflowStore.cs"] = (Use.Writer, 2, "A month returned to work gets the rows back that were hidden in it."),
        ["src/Ecr.Infrastructure/Security/AccessDecisionService.cs"] = (Use.Open, 5, "Which approvals protect a row; the other places decide about rows that were read already."),
        ["src/Ecr.Infrastructure/Security/FormulaOverrideFacts.cs"] = (Use.Known, 2, "Manual marks by row id; a row that is not shown shows none."),
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Every_place_that_reads_rows_is_reviewed()
    {
        var found = Places();

        var wrong = found.Keys.Union(Reviewed.Keys)
            .Where(file => found.GetValueOrDefault(file) != (Reviewed.TryGetValue(file, out var known) ? known.Places : 0))
            .Order(StringComparer.Ordinal)
            .Select(file => $"{file}: {found.GetValueOrDefault(file)} place(s), reviewed "
                            + (Reviewed.TryGetValue(file, out var known) ? $"{known.Places} as {known.Use}" : "none"))
            .ToList();

        Assert.True(
            wrong.Count == 0,
            "Does the place show or count the rows of an approved month? Then it asks LateRowRule. Decide, then correct the list:\n"
            + string.Join('\n', wrong));
    }

    /// <summary>The class alone proves nothing: a place that shows rows has to ask the rule.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    public void Every_place_that_shows_rows_asks_the_rule()
    {
        var root = Root();
        var silent = Reviewed
            .Where(r => r.Value.Use == Use.Shown && !Asks.IsMatch(File.ReadAllText(Path.Combine(root, r.Key))))
            .Select(r => r.Key)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(silent.Count == 0, "Shows the rows of a month and does not ask LateRowRule:\n" + string.Join('\n', silent));
    }

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("var x = db.TableRows.Where(r => !r.IsDeleted);", 1)]
    [InlineData("var x = context.Set<TableRow>();", 1)]
    [InlineData("  join r in SoughtRows.ById(db)", 1)]
    [InlineData("  // db.TableRows", 0)]
    [InlineData("  .GetRowIdsBatchAsync(ids, period, ct)", 1)]
    [InlineData("  await rows.GetRowsAsync(id, period, ct); // rows.GetRowsAsync(", 1)]
    [InlineData("  public Task<IReadOnlyList<RowState>> GetRowsAsync(", 0)]
    [InlineData("  JOIN doc.TableRow AS r ON r.Id = c.TableRowId", 1)]
    [InlineData("  JOIN [doc].[TableRow] r ON r.Id = c.TableRowId", 1)]
    [InlineData("  var from = $\"arc.TableRow AS row\";", 1)]
    [InlineData("  -- FROM doc.TableRow", 0)]
    [InlineData("  SELECT NEXT VALUE FOR doc.TableRowSeq", 0)]
    [InlineData("EntityType: \"doc.TableRow\",", 0)]
    public void The_search_sees_code_and_not_comments(string line, int places)
        => Assert.Equal(places, Count(line));

    private static Dictionary<string, int> Places()
    {
        var root = Root();
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.*", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (!(path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".sql", StringComparison.Ordinal))
                || path.Split('/').Any(p => p is "Migrations" or "seed" or "bin" or "obj" or "node_modules"))
            {
                continue;
            }

            var places = Count(File.ReadAllText(file));
            if (places > 0)
            {
                result[path] = places;
            }
        }

        return result;
    }

    private static int Count(string text)
        => text.Split('\n')
            .Select(l => l.Trim())
            .Where(l => !l.StartsWith("//", StringComparison.Ordinal) && !l.StartsWith("--", StringComparison.Ordinal))
            .Sum(l => Read.Count(Tail.Replace(l, string.Empty)));

    private static string Root()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Ecr.sln was not found.");
    }

    // No match limit: it is wall-clock time, so a paused thread fails the guard. NonBacktracking is linear without one.
    private static readonly Regex Read = new(
        @"\bSoughtRows\.By\w+\(|\.TableRows\b|\bSet<TableRow>\(|\.GetRow(?:s|Ids|Versions)\w*Async\(|\b(?:doc|arc)\]?\.\[?TableRow(?:[^\w""]|$)",
        RegexOptions.NonBacktracking);

    private static readonly Regex Asks = new(
        @"\bLateRows\s*\.(?:LeaveOut|Content)Async\(|\bLateRowRule\.IsLate\(|\.GetLateRowIdsAsync\(|\bLateRowReader\b|\brpt\.fn_LateRow\(",
        RegexOptions.NonBacktracking);

    private static readonly Regex Tail = new(
        @"\s(?://|--).*$",
        RegexOptions.NonBacktracking);
}
