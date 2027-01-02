import { Fragment, memo, Suspense, useCallback, useDeferredValue, useEffect, useMemo, useRef, useState, type JSX } from 'react';
import { ActionIcon, Badge, Button, Group, Popover, Stack, Text, VisuallyHidden } from '@mantine/core';
import { useMediaQuery } from '@mantine/hooks';
import { RevoGrid } from '@revolist/react-datagrid';
import { RevoGridDefaults } from './revoGridDefaults';
import type { ColumnRegular } from '@revolist/revogrid';
import { useQueries, useQuery, useQueryClient } from '@tanstack/react-query';
import type { UseQueryResult } from '@tanstack/react-query';
import { apiFetch, EcrApiError, isSessionClosed, type RequiredInputCell } from '@/api/client';
import { usePagedSlice } from './paging/usePagedSlice';
import { rowLabelsOf } from './paging/pageFetch';
import { usePagedTotals } from './paging/usePagedTotals';
import type { ManualCell } from './paging/manualCells';
import { useKnownRows } from './paging/manualCount';
import { loadQueryModule, useServerQuery } from './paging/useServerQuery';
import { loadedSliceOf, PlaceholderCellClass, sliceForRows } from './paging/pagedRows';
import './paging/placeholderRows.css';
import { queryKeys } from '@/api/queryKeys';
import type {
  CellConflictDto,
  ColumnDto,
  RegistryEntryDto,
  TableSliceDto,
  UnitRef,
} from '@/api/types';
import { useColumnWidths } from '@/features/preferences/columnWidthsSync';
import { RecalculatedLine } from '@/features/documents/calcStatus/RecalculatedLine';
import { useFrozenColumns } from '@/features/preferences/frozenColumnsSync';
import { applyFrozenColumns, defaultFrozenCount, frozenProbesOf, resolveFrozenCount } from './frozenColumns';
import { cellAppearanceClassOf, cellAppearanceOf, withExplicitTextColour } from './cellAppearance';
import { cellFormatOf, withCellFormat } from './conditionalAppearance';
import './cellColorMenuBar.css';
import { headerStyleProps, userStyleOf, withRowStyle, withUserStyle, type StyleScope } from './userCellStyle';
import { cellDisplayMemo, cellText, isNumericColumn, isTextColumnType, sameColumnValue } from './cellValue';
import { columnIndexOf, entryIndexOf, rowIndexOf } from './rowIndex';
import type { PasteRejection } from './clipboard';
import { toClipboard } from './tsvCopy';
import {
  asShownStep,
  captureEdit,
  type CapturedEdit,
  captureOverInFlight,
  coerce,
  revertStep,
  revertsToSaved,
  valueOf,
  withKnownVersions,
} from './edits';
import { NumericTypes, numericInputProblem, showNumericProblem } from './numericInput';
import { onSeen, overUnsaved, seenCellOf, type SeenCell } from './seenBasis';
import { captureRange, isRangeEdit, type RangeEditDetail } from './rangeEdit';
import type { editsOverTheirs, OpenConflict } from './conflictModel';
import { cellStateClass, cellStateOf, gridReadOnlyFor, rowsLockedBySheet, sheetLockClass, type LocalCellFlags } from './cellState';
import { isMissingColumns, isSliceEmpty } from './emptiness';
import { columnWidth, fitRowLabelWidth, headerMarksWidth, headerWordMinWidth, stepRowLabelWidth, TightTotalClass, totalIsTight, wholeNumberMinWidth, widthsFromEvent } from './columnWidths';
import { CopiedEntriesType, copiedEntries, copiedTextOf, unnamedColumnOf, type ListNames } from './listClipboard';
import { createLookupCellEditor, lookupCellDisplay, NameOnItsWay } from './LookupCellEditor';
import { lateColumnMark } from './lateColumn';
import { entriesOfLevel, sharedLookupLevel } from './lookupLevel';
import { unlistedIdsOf, unlistedLabelsOf, useUnlistedLookupDetails } from './unlistedLookupEntries';
import { boolCellDisplay, createBoolCellEditor } from './BoolCellEditor';
import { createUnitCellEditor, unitCellDisplay } from './UnitCellEditor';
import { createDateCellEditor } from './DateCellEditor';
import type { RoundedCell } from './rounding';
import { attachLater } from './attachLater';
import { copyPiece, filterEditorPiece, listEditorPiece, pastePiece, revealGridCell, revealPiece, showGridColumn, type PastePiece } from './gridPieces';
import {
  addRowDenialOf,
  cellKey,
  cellsNeedingConfirmation,
  confirmationOf,
  decide,
  rowKeyOfCellKey,
} from './permissions';
import { markConfirmed } from './confirmedEdits';
import {
  annotateOverrideHistory,
  historyWriteOf,
  manualCellHint,
  manualCellOf,
  overrideIntentOf,
  splitOverrideEdits,
} from './formulaOverride';
import {
  isPiManual,
  loadedPiText,
  overrideKindOf,
  piSourceOf,
  usePiText,
  type OverrideKind,
  type PiText,
} from './piCells';
import { calcErrorHint, calcErrorOf } from './calcError';
import { useEmptyYearCells, useWaitingCells, waitingCellKey, waitingTableKey } from './waitingMarks';
import { sinceSubmissionCellKey, useSinceSubmissionCells, type SinceSubmissionCells } from './sinceSubmissionMarks';
import { markOverrideReason, overrideReasonOf, previousOverrideReasonOf } from './overrideReasons';
import { periodNameOf, useDocumentPeriod, usePeriodName, type PeriodName } from '@/features/documents/documentPeriod';
import { reasonToEdit } from '@/features/piData/overrideReason';
import {
  publishTableAttention,
  requestAttentionFocus,
  rowAttentionReason,
  rowLookupProblemsOf,
  rowWarningFocusKey,
  rowWarningsOf,
  tableAttentionOf,
  useRowFindings,
  type RowLookupProblem,
} from './rowAttention';
import { DialogNotLoaded, InlineNotLoaded, PanelNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { GridDialogsNotLoaded } from './gridDialogsNotLoaded';

/**
 * ✎ D-461: history step with the "manual value / formula" state before and after (`annotateOverrideHistory`) — Undo/Redo
 * restore exactly the state of the formula cell, not just the number.
 */
function withOverrideHistory<S extends { edits: CellEdit[] }>(
  slice: TableSliceDto,
  tableInstanceId: number,
  periodKey: number,
  step: S,
  revert = false,
): S {
  if (slice.formulaOverride?.canOverride !== true) return step;

  const pending = pendingSlice(tableInstanceId, periodKey);

  return {
    ...step,
    edits: annotateOverrideHistory(
      slice,
      step.edits,
      {
        held: (cell) => pending.get(pendingCellKey(cell)),
        reason: (cell) => overrideReasonOf(tableInstanceId, periodKey, cell),
        previousReason: (cell) => previousOverrideReasonOf(tableInstanceId, periodKey, cell),
      },
      revert,
    ),
  };
}

// ✎ D-461: manual-value reason dialog — a lazy module (`D-132`): needed only when the person really
// replaces a formula.
const ConflictPanel = lazyPart(async () => ({ default: (await import('./ConflictPanel')).ConflictPanel }), PanelNotLoaded);
const FormulaOverrideReasonDialog = lazyPart(() => import('./FormulaOverrideReasonDialog'), DialogNotLoaded);
// ⛔ Grid chunk budget: rarely used dialogs and the "View ▾" menu content go into separate chunks.
const GridDialogs = lazyPart(() => import('./GridDialogs'), GridDialogsNotLoaded);
const GridRowActions = lazyPart(() => import('./GridRowActions'), InlineNotLoaded);
const GridViewMenu = lazyPart(() => import('./GridViewMenu'), InlineNotLoaded);
const RestoreFormulaButton = lazyPart(() => import('./RestoreFormulaButton'), InlineNotLoaded);
const SaveErrorAlert = lazyPart(async () => ({ default: (await import('./GridNoticeBlocks')).SaveErrorAlert }), PanelNotLoaded);
const RoundedNotice = lazyPart(async () => ({ default: (await import('./GridNoticeBlocks')).RoundedNotice }), PanelNotLoaded);
const PatchNoticesAlert = lazyPart(async () => ({ default: (await import('./GridNoticeBlocks')).PatchNoticesAlert }), PanelNotLoaded);
const NoReasons: readonly RejectedCellReason[] = [];
/** The right of “Bind to PI…” — the same as in the builder's “PI” tab (`TemplateVersionPage` → `canManagePiBindings`). */
const PiBindPermission = 'Integration.Manage';
// ✎ D-603: "Bind to PI…" — the dialog host loads with the first click.
const GridBindingHost = lazyPart(() => import('@/features/piBinding/GridBindingHost'), InlineNotLoaded);
// ✎ doc-header-1366-4 (PSS-20 budget, the RowLockDialog chunk pulls in the grid): colour palette is a lazy module; while loading -
// a placeholder with the same markup and size (buttons disabled), so the panel does not jump. Loading starts when the grid mounts.
// ✎ integ-table-filter-sort: the query bar and the filter engine are lazy (grid chunk budget); preloaded on grid mount.
const loadTableQueryBar = async (): Promise<{ default: typeof import('./TableQueryBar').TableQueryBar }> => {
  const [bar] = await Promise.all([import('./TableQueryBar'), loadTableQueryEngine()]);
  return { default: bar.TableQueryBar };
};
const TableQueryBar = lazyPart(loadTableQueryBar, InlineNotLoaded);
const RequiredInputsBlockedAlert = lazyPart(async () => ({ default: (await import('./requiredInputsAlert')).RequiredInputsBlockedAlert }), PanelNotLoaded);
// Grid chunk budget: the counter shows only when required cells are empty; preloaded on grid mount, its row has a constant height.
const loadNeedsInputCounter = () => import('./NeedsInputCounter');
const NeedsInputCounter = lazyPart(async () => ({ default: (await loadNeedsInputCounter()).NeedsInputCounter }), InlineNotLoaded);
const loadStickyGroupLabels = () => import('./stickyGroupLabels');
// Grid chunk budget: the colour menu with everything it needs - which cells, whether they may be painted, the write.
const loadCellColorMenu = () => import('./GridCellColour');
const GridCellColour = lazyPart(loadCellColorMenu, InlineNotLoaded);

function CellColorMenuPlaceholder({ scope }: { scope: StyleScope }): JSX.Element {
  return (
    <div className="ecr-cell-color-menu" aria-hidden="true">
      <select className="ecr-cell-color-scope" disabled value={scope} onChange={() => undefined}>
        <option value="selection">{t('grid.cellColor.scope.selection')}</option>
        <option value="row">{t('grid.cellColor.scope.row')}</option>
        <option value="column">{t('grid.cellColor.scope.column')}</option>
        <option value="table">{t('grid.cellColor.scope.table')}</option>
      </select>
      <Button variant="default" data-disabled>
        {t('grid.cellColor.fill')}
      </Button>
      <Button variant="default" data-disabled>
        {t('grid.cellColor.text')}
      </Button>
    </div>
  );
}
import { markSliceHidden } from './sliceCache';
import { editorOpenIn, useHeldWhileEditing } from './heldWhileEditing';
import { useReportDrawnTable } from './drawnTables';
import { installGridKeyNav, pageRowsOf, type GridExtent } from './gridKeyNav';
import { UndoStack, type CellEdit } from './undo';
import {
  buildRequest,
  moreConflictsOf,
  useCellPatch,
  useRecalculationStatus,
  settleRecalculation,
  type PendingEdit,
} from './useCellPatch';
import {
  noteBusyRetryResolved,
  holdRejectedEdits,
  isBusyRetryWaiting,
  noteSaveSucceeded,
  registerSliceSaver,
  scheduleAutosave,
  useBusyRetryWaiting,
  useFailedSave,
} from './autosave';
import { beginInFlight, deferUntilInFlightSettles, inFlightEdit, splitByInFlight } from './inFlightEdits';
import { afterSaved } from './afterSaved';
import { saveInParts, type PartResult } from './saveInParts';
import { createGridRowsCache, RowLabelProp, rowLabelOf, type GridRow } from './gridRowModels';
import { GridAriaPlugin } from './gridAria';
import { useEarlyFilterShortcut } from './filterShortcut';
import { withHeaderGroups } from './headerGroups';
import { mergePatchNotices, type PatchNotice } from './patchNotices';
import { dedupeRequiredInputs } from './requiredInputsDedupe';
import {
  needsInputByColumn,
  needsInputCells,
  needsInputInfoCells,
  needsInputInfoMap,
  needsInputMaps,
  type NeedsInputCell,
  type NeedsInputSources,
} from './needsInput';
import { clearNeedsInput, installNeedsInputKeys, publishNeedsInput, stepNeedsInput, useNeedsInputEmphasis } from './needsInputStore';
import { useNoticeHost } from '@/features/documents/notices/noticeStore';
import { useOpenStatus } from '@/features/documents/notices/useOpenStatus';
import { NoticeRow } from '@/features/documents/notices/NoticeRow';
import { getRequiredInputs, requiredInputsKey } from './requiredInputsServer';
import { preloadRefreshIssues } from '@/features/calculationIssues/refreshIssuesPiece';
import { calculationIssuesKey, calculationIssuesYearKey, getCalculationIssues } from '@/features/calculationIssues/api';
// ⚠ The STORE cell key under its own name: this file already has `cellKey`
// from `permissions.ts`, and although both produce `rowKey:columnCode`, the key of the edits
// map must be exactly the one the store module itself builds.
import {
  cellKey as pendingCellKey,
  discardPendingEdit,
  discardPendingRows,
  pendingSlice,
  putPendingEdit,
  putPendingEdits,
  editsToSaveAgain,
  markPendingRejected,
  usePendingRejections,
  usePendingSlice,
} from './pendingStore';
import { rowDisplayName } from '@/features/permits/history/rowName';
import { installF2Edit } from './f2Edit';
import { installEnterKeyCompat } from './keyboardCompat';
import {
  deferWhileCommitting,
  hasWaitingKeys,
  installPasteQueue,
  installCopyDefer,
  installKeyCommitGate,
  isInCellEditor,
} from './keyCommitGate';
import { gridShortcut } from './shortcutKey';
import { trackEditorTouched, type EditorTouched } from './editorTouched';
import { installBodyPasteRedirect } from './bodyPaste';
import {
  TableCornerAnchor,
  clampSelection,
  trackFocusedCell,
  trackSelection,
  type GridSelection,
  type TotalsSelection,
} from './selection';
import { publishFocus } from './focusStore';
import { publishSelection, useSelectedRange } from './selectionStore';
import {
  NavigationHighlightMs,
  cellCoordinateOf,
  completeCellNavigation,
  FirstRowKey,
  requestCellNavigation,
  type CellNavigationRequest,
  type CellNavigationTarget,
} from './cellNavigation';
import { GridFormulaBar } from './GridFormulaBarSlot';
import { useLoadingRowGuard, type LoadingPlace } from './loadingRowGuard';
import { GridStatusBar } from './GridStatusBar';
import { useOutOfWindowMarks } from './outOfWindowMarks';
import {
  isCounted,
  isTotalableColumn,
  showsTotal,
  isTotalsRow,
  totalOfModel,
  totalsRows,
  unitOfTotal,
  type ColumnTotal,
  type GridTotalsRow,
  type TotalsView,
} from './gridTotals';
import { useColumnTotals } from './useColumnTotals';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError, showWarning } from '@/shared/ui/notify';
import {
  computedEditsOf,
  deniedCellReasons,
  deniedCountOf,
  refusalText,
  rejectedCellReasons,
  type RejectedCellReason,
} from './saveErrors';
import { clearedRequired, isAmong, requiredKeptText, restoreLabel } from './requiredKept';
import { useAddRow } from './useAddRow';
import { GridRowActionsPlaceholder } from './GridRowActionsPlaceholder';
import { useRowHeight } from '@/shared/theme/preferences';
import { TextScale, useTextSize } from '@/shared/theme/textSize';
import { language, t } from '@/shared/i18n';
import { useMonthColumnMonths, useMonthColumnStatuses, type MarkedMonthStatus } from '@/features/grid/monthColumnStatus';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { chooseMarkedMonth, chosenMonthOf, monthColumnShown, useDecisionView, useMonthColumnToShow, type DecisionView } from '@/features/workflow/decisionTarget';
// ⚠ Style order preserved: `cell-states.css` (previously in `App.tsx`) comes
// BEFORE `cellEditors.css`, as it did in the single bundle. The reason the file is
// here and not in the entry chunk is the route budget (`D-132`).
import '@/shared/theme/cell-states.css';
import './cellEditors.css';
import './headerGroups.css';
import './frozenColumns.css';
import './gridToolbar.css';

/** ✎ AC-5 item 4: from this window width "Delete row" and "Lock rows" go into the "⋯" menu. */
export const NarrowToolbarQuery = '(max-width: 1100px)';
export const PanelNarrowQuery = '(min-width: 1181px) and (max-width: 1800px)';

/** Open inspector or Discussion: `data-inspector-open` / `data-discussion-open` marks on `<body>`. */
function useSidePanelOpen(): boolean {
  const read = (): boolean => document.body.hasAttribute('data-inspector-open') || document.body.hasAttribute('data-discussion-open');
  const [open, setOpen] = useState(read);
  useEffect(() => {
    const observer = new MutationObserver(() => setOpen(read()));
    observer.observe(document.body, { attributes: true, attributeFilter: ['data-inspector-open', 'data-discussion-open'] });
    setOpen(read());

    return () => observer.disconnect();
  }, []);

  return open;
}
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { LookupEntriesStaleTimeMs } from '@/features/registries/lookupEntriesStaleTime';
import {
  documentLookupTargetsQuery,
  isPermitTarget,
  lookupTargetsQuery,
  useLookupTargetsSource,
} from '@/features/registries/lookupTargets';
import { splitRefusalOf, type SplitRefusal } from '@/features/permits/history/splitRefusal';
import { usePermitGridMarks } from '@/features/permits/history/usePermitGridMarks';
import { useEditAfterMarks } from '@/features/permits/history/useEditAfterMarks';
import { headerEnds } from './headerEnds';
import { requestCellSplit } from '@/features/permits/history/splitRequest';
import { permitHistoryKey, usePermitHistory } from '@/features/permits/history/permitHistoryRead';
import { localized } from '@/shared/i18n/localized';
import { withRowLockMarks } from '@/features/rowLocks/gridRowLockMarks';
import { activeLocksByRow, belongsTo } from '@/features/rowLocks/rowLockModel';
import { useRowLocks } from '@/features/rowLocks/useRowLocks';
import type { GridBindingRequest } from '@/features/piBinding/GridBindingHost';
import { can, MeQueryKey, type MeDto } from '@/shared/session/useSession';
import { GridHeight } from '@/features/grid/gridFitHeight';
import { useTableQueryState } from './tableQueryState';
import { FilterButtonFace, HistoryButtonFace } from './FilterButtonFace';
import { useToolbarFit } from './toolbarFit';
import { asViewOf, useTableQueryView, wholeTableOf } from './useTableQueryView';
import type { QueryContext } from './tableQuery';
import { EmptyQuery, isEmptyQuery, loadTableQueryEngine, nextSort, NoStaleRows, useTableQueryEngine } from './tableQueryBasics';
import { preloadPart } from '@/shared/ui/partFailures';

/** Grid properties. */
interface DocumentGridProps {
  /** Document. */
  documentId: number;
  /** Table instance. */
  tableInstanceId: number;
  /** Table definition — the column-width key (`D-201`). */
  tableDefId: number;
  /** Period key. */
  periodKey: number;
  /**
   * Table sheet — the key of the monthly column statuses (D-441, `useMonthColumnStatuses`). Not set — columns
   * without marks (grid outside a document page).
   */
  sheetDefId?: number;
  /** ✎ RS: sheet copy (the monthly column statuses key of the copy); not set/`null` — the original. */
  sheetCopyId?: number | null;
  /**
   * ✎ B139 (B75): sheet and table codes — the row-lock address (`RowLockDto.sheetCode`/`tableCode`). Not set
   * (grid outside a document page) — locks are not requested, no lock icons or buttons.
   */
  sheetCode?: string;
  tableCode?: string;
  /**
   * Last day of the document period (`PeriodDto.periodEnd`, `YYYY-MM-DD`) —
   * `asOf` of the cells' temporal Lookup registries (FR-8.5). `null` — the project
   * calendar is not loaded yet (or the grid is outside a document page): then
   * the temporal registry is not requested at all.
   *
   * ⛔ The date comes from the server and is not derived from `periodKey` (D1-02): previously
   * `YYYYMM` arithmetic stood here, and for quarterly Q2 (202602) the picker asked the
   * registry for 28.02 instead of 30.06, and for yearly 2026 — for 31.01 instead of
   * 31.12. The cell PATCH checked validity against the real `PeriodEnd`, and
   * the value picked from the list was rejected (`PeriodKey.cs` explicitly forbids
   * deriving the month from the key).
   */
  periodEnd?: string | null;
  /** Whether editing is available at the level of the whole table. */
  readOnly: boolean;

  /**
   * ✎ D-442: sheet state. Approved — "read-only" without hatching (`sheetLockClass`, the lock stays);
   * submitted and approved — no adding or deleting rows (`rowsLockedBySheet`): the approver edits
   * only values. Not set — as before.
   */
  sheetState?: string | undefined;

  /** F337: the rows are of the month `periodKey` and no other (a table of source events in a year document). */
  ownMonth?: boolean;

  /**
   * Whether the user adds rows.
   *
   * ⛔ The DOMAIN's answer, not the table mode. Composing `Dynamic || Mixed` on
   * the client would mean introducing a second definition of the same rule — and it
   * has already once diverged from itself inside the server, costing the
   * `Mixed` mode entirely (`A7-41`).
   */
  allowsDynamicRows: boolean;

  /** Row count ceiling; `null` — no ceiling. */
  maxDynamicRows: number | null;

  /**
   * Request to navigate to a cell of this table (`FR-5.6`); `null` — none.
   *
   * ⚠ Comes from `SheetTables` only to the TARGET grid: the other grids of the sheet are
   * not redrawn by a click on a remark of another table.
   */
  navigateTo?: CellNavigationRequest | null;

  /**
   * Grid is mounted but hidden (`C1-01`): "one table" mode, another table is selected.
   *
   * ⚠ A hidden slice is not re-requested after recalculation or import — it only becomes stale
   * (`markSliceHidden`), and is re-read at the moment the grid is shown again.
   */
  hidden?: boolean;
}

/**
 * Whether the slice has at least one row with its own label.
 *
 * ⛔ The label column appears only when labels really exist. In a table
 * with dynamic rows (`RowMode` allows adding your own) there are no labels
 * by construction — `Label` is `null` on every row there — and a column of bare
 * technical keys would take width from the data while explaining nothing.
 */
function hasRowLabels(slice: TableSliceDto): boolean {
  // ✎ Paging: the server says it of the whole table when it is opened (`hasRowLabels` of the frame): the column does not appear while
  // scrolling. Without its word (a whole slice, an older server) — by the rows, which are then all here.
  return rowLabelsOf(slice) ?? wholeTableOf(slice).rows.some((row) => row.label !== null && row.label.length > 0);
}

/**
 * Converts a GRID column index (what RevoGrid events carry and what is read by
 * `selection.ts` — `GridSelection.anchor.columnIndex`, `SelectionRange.from/
 * toColumn`) into a DATA column index (`data.columns`, i.e. `slice.columns`).
 *
 * ⛔ When row labels exist, `gridColumns` (below) inserts the
 * `RowLabelProp` column FIRST — and shifts the rest of the columns one position to the right.
 * `selection.ts` deliberately does not know about this (the module parses the raw event, without
 * slice context — see the comment above `FocusedCell`): `columnIndex`/`x`/`x1`
 * there are coordinates in the RENDERED columns. Without this conversion
 * `onPaste`/`onCopy` on any table with row labels (almost all
 * fixed-row forms) work shifted one column to the right:
 * the same defect category that audit §10.1 already closed for the row anchor.
 *
 * @returns Index into `data.columns`, clamped to 0. The label column itself is
 * `readonly`, so it has no corresponding index in `data.columns`; the corner
 * `gridColumnIndex === 0` (the label column itself, when labels exist) maps to the
 * first DATA column, not to a negative index — so pasting into the label
 * silently writes nothing there (`planPaste` works only with `data.columns`
 * codes anyway), and copying from a range that touches the label does not drag
 * an extra data column beyond the selected range.
 */
function dataColumnIndexOf(gridColumnIndex: number, data: TableSliceDto): number {
  return hasRowLabels(data) ? Math.max(0, gridColumnIndex - 1) : gridColumnIndex;
}

/**
 * Default width of the label column.
 *
 * ⚠ Wider than a data column (`DefaultColumnWidth`), because it carries not a number but the
 * indicator name — "Gross carbon dioxide emissions" does not fit in the width that
 * `1 234,56` needs. The operator can change it, and the change is stored by the
 * same mechanism as for the other columns.
 */
const RowLabelColumnWidth = 260;

/** The width of the label column: the user's own, or the default for the text of the page. */
const rowLabelWidth = (widths: Readonly<Record<string, number>>, scale: number): number =>
  widths[RowLabelProp] ?? Math.ceil(RowLabelColumnWidth * scale);

const NoGroupCounts: ReadonlyMap<string, { readonly shown: number; readonly total: number }> = new Map();

/** ARIA fixes on top of the built-in `WCAGPlugin` (see `gridAria.ts`). The array is stable: a new one on every render would recreate the plugins. */
const GridPlugins = [GridAriaPlugin];

/**
 * `combine` for the `useQueries` of Lookup registry entries: parallel arrays by
 * registry index. A module-level function is a stable reference, so TanStack does not
 * recompute the result without a data change, and `replaceEqualDeep` keeps the `data`/`isPending`
 * arrays the same objects until their content changes.
 */
function combineLookupEntries(results: UseQueryResult<RegistryEntryDto[]>[]): {
  data: (RegistryEntryDto[] | undefined)[];
  isPending: boolean[];
  error: Error | null;
  refetch: UseQueryResult<RegistryEntryDto[]>['refetch'][];
} {
  return {
    data: results.map((result) => result.data),
    isPending: results.map((result) => result.isPending),
    error: results.find((result) => result.error !== null)?.error ?? null,
    refetch: results.map((result) => result.refetch),
  };
}

/**
 * Registries for which the server required `asOf`, although they are non-temporal in the list (D1-06): parts of a composition with a
 * temporal parent. Module-level, not grid state: on a document with up to 91 tables they share a registry, and each should not
 * get the same refusal anew.
 */
const asOfRequiredCodes = new Set<string>();

/** Forgets the remembered "registry requires asOf" (for tests). */
export function forgetAsOfRequired(): void {
  asOfRequiredCodes.clear();
}

/** `422` "asOf is required" (`ECR-REQ-0422`, `err.ECR-REQ-0422.asOfRequired`). */
function isAsOfRequired(error: unknown): boolean {
  return (
    error instanceof EcrApiError &&
    error.problem.errorCode === 'ECR-REQ-0422' &&
    error.problem.extensions2?.['messageKey'] === 'err.ECR-REQ-0422.asOfRequired'
  );
}

/**
 * Document grid editor.
 *
 * Required capabilities (`B21` §12, criteria FQ-1):
 *  1. keyboard navigation like Excel: Tab / Enter / arrows / Home-End / Ctrl+arrows;
 *  2. range selection with the mouse, Shift+arrows, Ctrl+A;
 *  3. **paste from Excel**: Ctrl+V of a multi-cell buffer with correct parsing of
 *     separators and the decimal comma;
 *  4. copying in a format Excel accepts;
 *  5. fill-handle (drag-fill);
 *  6. **Undo/Redo ≥50 steps** within a table;
 *  7. virtualization: 5000 rows without slowdown;
 *  8. per-cell permissions with a visual distinction.
 *
 * ⚠ Items 1, 2, 5 and 7 are provided by RevoGrid; items 3, 4, 6 and 8 are our code, and
 * they are the ones extracted into the pure modules `clipboard.ts`, `undo.ts`,
 * `permissions.ts`. This is not style: undo needs **its own command model**, and
 * that is where most grid libraries break.
 *
 * ⛔ The paste behaviour into read-only cells is defined **before** implementation: if the
 * pasted range contains forbidden cells — **the whole batch is rejected**, and
 * the user sees the list of forbidden ones. Partial application is forbidden at
 * API level (B04 §2.3), and the UI must not imitate it.
 */
export function DocumentGridView(props: DocumentGridProps): JSX.Element {
  const {
    documentId,
    tableInstanceId,
    tableDefId,
    periodKey,
    sheetDefId,
    sheetCopyId = null,
    sheetCode,
    tableCode,
    periodEnd = null,
    readOnly: pageReadOnly,
    sheetState,
    ownMonth = false,
    allowsDynamicRows,
    maxDynamicRows,
    navigateTo = null,
    hidden = false,
  } = props;
  const rowsReadOnly = pageReadOnly || rowsLockedBySheet(sheetState);

  // ✎ Paging (DESIGN-doc-server-paging, PR 2): the table is a frame (columns, maps, length) + pages of rows read as they come into
  // view. `paged.data` is FULL-LENGTH (grey placeholders where rows are not loaded yet), so indexes, selection and navigation
  // work as before; `slice` is the frame query - pending, error and «re-read the table» are the table's, not a page's.
  // ⛔ The whole slice (`['table-slice', inst, period]`, `GET …/tables/{id}`) is never read by the grid again (guard test).
  // ✎ integ-table-filter-sort: column filters/sorting — a VIEW over the table (stored values, `Ordinal`, `RowKey` are untouched). A table of
  // one page: the local engine, 0 server requests, edited values come from `queryContextRef`. A longer one: the server (`useServerQuery`).
  const [tableQuery, setTableQuery] = useTableQueryState(tableDefId);
  const columnNames = useRef<(columnCode: string) => string>((code) => code);
  // ✎ D-461: «Only rows with manual values»: a table of one page - a VIEW of its slice (`baseView`), a longer one - the server's.
  const [manualOnly, setManualOnly] = useState(false);
  const serverQuery = useServerQuery(documentId, tableInstanceId, periodKey, tableQuery, setTableQuery, (code) => columnNames.current(code), manualOnly, setManualOnly);
  const { change: changeQuery, long: longTable, locate: locateRow } = serverQuery;
  const paged = usePagedSlice(documentId, tableInstanceId, periodKey, { hidden, view: serverQuery.view });
  columnNames.current = (code) => paged.data?.columns.find((column) => column.code === code)?.header ?? code;
  const slice = paged.frame;

  // ✎ D-461: "Only rows with manual values". The manual cell index — once per slice (not per render nor per
  // cell); the filter is a VIEW of the slice (`view`), not a second cache: everything that addresses rows by index (selection,
  // paste, colour, "Restore formula", navigation) works with the same rows the grid shows. Writing is
  // by `rowKey`, so it does not touch hidden rows. Without manual cells the filter has no effect.
  const fullSlice = paged.data;
  // What Issues and the names of closed entries are made of: for a long table with its lost rows that are not loaded.
  const known = useKnownRows(documentId, tableInstanceId, periodKey, fullSlice, longTable);
  const knownSlice = known?.slice;
  // The rows in the grid's order before the "manual values" filter: a long table under a query — the server's view of it.
  const listed = useMemo(
    () => (paged.view === undefined || fullSlice === undefined ? fullSlice : asViewOf(paged.view, fullSlice)),
    [paged.view, fullSlice],
  );
  const manualRows = useMemo(() => {
    const manual = manualOnly && !longTable ? listed?.formulaOverride?.manualCells : undefined;
    return manual === undefined || listed === undefined ? [] : listed.rows.filter((row) => listed.columns.some((column) => `${row.rowKey}:${column.code}` in manual));
  }, [listed, longTable, manualOnly]);
  const filteringManual = manualRows.length > 0;
  const baseView = useMemo(() => (listed === undefined || !filteringManual ? listed : { ...listed, rows: manualRows }), [listed, filteringManual, manualRows]);
  const queryContextRef = useRef<QueryContext>({});
  const filterRowsRef = useRef<HTMLDivElement>(null);
  const earlyFilter = useEarlyFilterShortcut();
  const queryEngine = useTableQueryEngine(!isEmptyQuery(tableQuery));
  useEffect(() => {
    preloadPart(loadTableQueryBar);
    preloadPart(loadNeedsInputCounter);
    pastePiece.preload();
    listEditorPiece.preload();
    filterEditorPiece.preload();
    revealPiece.preload();
    preloadRefreshIssues();
    preloadPart(loadStickyGroupLabels);
  }, []);
  useEffect(() => {
    if (longTable) copyPiece.preload();
  }, [longTable]);
  const localView = useTableQueryView(baseView, longTable ? EmptyQuery : tableQuery, queryContextRef, queryEngine);
  const queryView = longTable
    ? { ...localView, result: serverQuery.view?.result ?? null, refresh: serverQuery.refresh, busy: serverQuery.busy, applied: serverQuery.view?.query ?? EmptyQuery }
    : localView;
  const view = localView.view;
  const appliedQuery = queryView.applied;
  const cancelQuery = useCallback(() => setTableQuery(appliedQuery), [setTableQuery, appliedQuery]);

  // AN-142: a submitted sheet with a cell editable (by the server's decision) — the anchor text — is not locked entirely.
  const readOnly = useMemo(
    () => gridReadOnlyFor(pageReadOnly, sheetState, paged.data),
    [pageReadOnly, sheetState, paged.data],
  );

  const { patch, isPending, status: saveStatus, recalculationJobId } = useCellPatch(documentId);

  // L4: cell colour (`GridCellColour`). The scope lives here: the toolbar is drawn anew after every undo step, and the choice stays.
  const styleSelection = useSelectedRange(tableInstanceId, periodKey);
  const [styleScope, setStyleScope] = useState<StyleScope>('selection');
  const styleOffset = view === undefined || !hasRowLabels(view) ? 0 : 1;

  const queryClient = useQueryClient();
  // ✎ speed-first-open: the first slice arrived — the page starts the second queue of reads (`DocumentPage`, key `first-slice`).
  useEffect(() => {
    if (slice.isSuccess) queryClient.setQueryData(['first-slice', documentId, periodKey], true);
  }, [slice.isSuccess, queryClient, documentId, periodKey]);

  // C1-01: a hidden grid does not take part in re-requests after recalculation (`invalidateSlices`).
  useEffect(
    () => (hidden ? markSliceHidden(tableInstanceId, periodKey) : undefined),
    [hidden, tableInstanceId, periodKey],
  );

  // C1-01 / X2-05: shown again — the table is re-read if an invalidation was SKIPPED while the grid was hidden; with paging this
  // lives next to the page loader (`usePagedSlice`, `hidden`): the re-read must start before the loader asks for stale pages.
  const { refetch: refetchSlice } = slice;

  /**
   * A version conflict the person has not yet resolved (`B-09`).
   *
   * ⛔ Not hook state (`useCellPatch.conflicts`): it is reset on EVERY
   * next patch, and editing a neighbouring cell dismissed the panel although the conflicting
   * edit remained held — with a red corner and no explanation of what to
   * do with it. Now the panel lives as long as the conflicting cells are unsaved.
   */
  const [openConflict, setOpenConflict] = useState<OpenConflict | null>(null);

  // ⚠ `BE-05`: recalculation tracking is ONLY a read of the job state. This hook
  // does not touch the slice at all (no `invalidateQueries`, no `refetch`): it was the
  // slice re-request on every save that `CL-01…03` removed, and it must not be brought back
  // under the guise of "refresh computed columns".
  const recalc = useRecalculationStatus(recalculationJobId);

  // ⛔ `CL-01` (DoD): zero slice `GET`s until the job completes and exactly ONE after.
  // Without it computed columns stayed stale until F9 (`D-1`), although the row
  // said "Recalculated": local application of the response's computed values
  // does not know. One `jobId` — one re-request.
  const refetchedFor = useRef<string | null>(null);
  useEffect(() => {
    if (recalc.outcome !== 'succeeded' || !recalculationJobId) return;
    if (refetchedFor.current === recalculationJobId) return;

    refetchedFor.current = recalculationJobId;
    // ⛔ N-1 (RC15): recalculation changes OTHER tables of the document too (Rollup targets on "Contract", formulas over them),
    // and the slices' `staleTime` is 5 min: switching tabs showed stale data from the cache. So not only the own slice:
    // all document slices for the period — mounted ones are re-requested, the rest are marked stale.
    // ⚠ AN-108 / P2-02: a recalculation that wrote nothing (`writtenCount = 0`) does not touch slices.
    settleRecalculation(
      queryClient,
      recalculationJobId,
      documentId,
      periodKey,
      recalc.writtenCount,
      recalc.writtenPeriods,
    );
  }, [recalc.outcome, recalculationJobId]);

  // Adding a row to a dynamic table (`FR-3.2`) — `useAddRow.ts` (A7-39, Y7-03).
  const addRow = useAddRow(documentId, tableInstanceId, (rowKey) => { serverQuery.append(rowKey); void slice.refetch(); }, periodKey);
  const history = useRef(new UndoStack(`${tableInstanceId}:${periodKey}`));
  const [rejected, setRejected] = useState<PasteRejection[]>([]);
  const [rejectedClipped, setRejectedClipped] = useState({ rows: 0, columns: 0 });

  /**
   * Current grid selection (audit §10.1).
   *
   * ⛔ A `ref`, not state: the value is read only by the `onPaste`/`onCopy` handlers at the
   * moment of the keypress, and redrawing the whole grid on every selection movement by
   * mouse would mean recomputing 500×60 columns for every pixel of
   * dragging.
   */
  const selection = useRef<GridSelection | null>(null);
  /** The columns selected in the pinned total row; `null` - the selection is in the table (`selection`). */
  const totalsSelection = useRef<TotalsSelection | null>(null);

  /**
   * Unsaved edits of THIS slice — a view over the document store
   * (`pendingStore.ts`, `D14-12`).
   *
   * ⛔ `useState` stood here, and it cost data (`W-02`): the state died
   * with the grid, and grids are unmounted by both sheet switching and scrolling
   * (`SheetTables.tsx`). An edit younger than 500 ms vanished SILENTLY. Now the grid
   * only SHOWS what belongs to the document: `putPendingEdit` writes,
   * `discardPendingRows` confirms, and who sends it and when is decided one level above
   * (`autosave.ts`).
   *
   * ⚠ Not all grids are redrawn on every keypress: `usePendingSlice`
   * returns a snapshot of the SLICE, and `useSyncExternalStore` compares it by reference
   * — grids whose slice did not change see the same reference and do not render.
   */
  const pending = usePendingSlice(tableInstanceId, periodKey);

  // ⚠ Values confirmed by the operator (`FR-2.16`, `#43`) that the server has not yet
  // seen: until a fresh slice arrives, the grid shows THEM, not the saved
  // value from `data` — otherwise the confirmed input would vanish from the screen until
  // the first successful save.
  const [overrides, setOverrides] = useState<Map<string, unknown>>(new Map());

  // ⚠ The confirmation request is a separate state, not part of `pending`: until "Continue" is clicked
  // the value is NOT applied at all (`onBeforeEdit` blocks it
  // synchronously), and showing it as an unsaved edit would lie
  // about what has already happened.
  const [confirmRequest, setConfirmRequest] = useState<{
    rowKey: string;
    columnCode: string;
    value: unknown;
    hint: string;
    /** What the cell held when the value was entered: the table may be re-read under the dialog. */
    seen: SeenCell | undefined;
  } | null>(null);

  // ⛔ `FR-2.16`: a batch edit (paste, drag) that contains
  // `AllowWithConfirmation` cells — ONE dialog per batch. Until "Continue" is clicked the batch
  // is not applied AT ALL: neither store, nor history, nor grid (drag-fill is
  // blocked in `onBeforeRangeEdit`), so "Cancel" has nothing to roll back.
  // `apply` — what the batch would do without the dialog, plus the confirmation mark.
  const [batchConfirm, setBatchConfirm] = useState<{ count: number; apply: () => void } | null>(
    null,
  );

  // ✎ D-461: request for the reason of a manual value instead of a formula. As with the confirmation above — until "Save" the value is NOT
  // applied anywhere (`onBeforeEdit`/`onBeforeRangeEdit` block it synchronously); `apply` does the rest with the reason.
  const [overrideRequest, setOverrideRequest] = useState<{
    count: number;
    initialReason: string;
    /** ✎ D-603: formula, PI or both — the dialog wording. */
    kind: OverrideKind;
    apply: (reason: string) => void;
  } | null>(null);

  /**
   * Requests IN FLIGHT and why a second request to the same row is not sent (the registry is `inFlightEdits.ts`).
   *
   * ⛔ `keyboardPath.spec.ts` (`FR-14.16`), step 6: Ctrl+V sends the patch IMMEDIATELY
   * (`saveThroughStore`), and the reflexive Ctrl+S right after it (`FR-4.1`) calls
   * `save([...pending.values()])` — the same `onKeyDown`, which deliberately does NOT
   * look at `isPending` (`DocumentGrid.concurrentSave.test.tsx`, §10.2).
   * Both read the row version from ONE and the same slice cache
   * (`withKnownVersions`), which is raised only by the response to the FIRST request — i.e. the
   * second patch carries the same just-pasted cells and the same, already stale
   * version. The first arrives, the row gets a new version; the second arrives right after
   * and collides with its own old one — `409` on its own, just-sent values.
   *
   * ⚠ An `isPending` gate on Ctrl+S would remove this, but it would also remove the §10.2 scenario:
   * there TWO concurrent requests are deliberate, verified behaviour, only the rows in
   * them are different. Here it is different: the same cell with the same value. So the fix is
   * not forbidding the second path, but deduplicating EXACTLY such a match: the second request
   * adds nothing new for the server, and not sending it is cheaper and safer than
   * catching its own `409`.
   *
   * ✎ AN-104 (`D1-01`): deduplicating "the same cell, the same value" was
   * not enough — ANOTHER cell (or another value) of the same row, while the first
   * request is in flight, went with the same old version, and the store answered
   * `409` to its own just-saved edit. Now the "in flight" registry is
   * module-level (`inFlightEdits.ts`, seen by both the ownerless slice and the tab-close
   * beacon), and a row whose request is in flight is not sent a second time at all:
   * its edits wait for the response and go with the new version. The "same
   * cell, same value" match is a special case of this rule.
   */

  const save = useCallback(
    async (requested: PendingEdit[], versionOverrides?: ReadonlyMap<string, string>) => {
      if (requested.length === 0) return;

      // ⛔ `B-09`: the row version is taken at the moment of SENDING, not of typing. An edit that
      // waited for a retry would otherwise go with the old version and get a `409` on
      // its own changes — on every retry, forever (`withKnownVersions`).
      // ✎ Paging: rows held by edits whose page left the cache (LRU) or went stale are read by key first (DESIGN §3).
      const materialized = sliceForRows(queryClient, documentId, { tableInstanceId, periodKey }, requested.map((edit) => edit.rowKey));
      const cached = materialized instanceof Promise ? await materialized : materialized;

      // ⛔ Live pass 10.11: an edit of a computed cell (formula, e.g. `SHEETNAME()` of a fresh dynamic row)
      // is NOT sent — the server would reject the whole batch with `403 deniedCells`. It stays unsaved with a reason, and
      // the banner names the column, row and reason (`computedEditsOf`).
      const { send: guarded, blocked, summary } = computedEditsOf(cached, requested);
      if (blocked.length > 0) {
        markPendingRejected(tableInstanceId, periodKey, blocked);
        setSaveError(summary);
        setSaveErrorReasons(
          blocked.map(({ edit, message }) => ({ rowKey: edit.rowKey, columnCode: edit.columnCode, message })),
        );
        setSplitRefusal(null);
      }

      const allEdits = withKnownVersions(guarded, cached, versionOverrides);

      // ⛔ AN-104 (`D1-01`): a row whose request is already in flight is not sent a second time with the
      // old version (see the comment above). Deferred edits stay in the
      // store and are repeated by autosave as soon as the in-flight request frees up.
      // "Keep mine" (`versionOverrides`) carries the server version — we do not defer it.
      const { now: edits, deferred } = splitByInFlight(
        tableInstanceId,
        periodKey,
        allEdits,
        versionOverrides,
      );

      if (deferred.length > 0) deferUntilInFlightSettles(scheduleAutosave);

      if (edits.length === 0) return;

      const endInFlight = beginInFlight(tableInstanceId, periodKey, edits);

      /**
       * ONE part of the batch (PSS-17, `patchParts.ts`): the response or refusal concerns exactly its rows — just
       * as before it concerned the rows of the single request.
       *
       * @returns What happened to the part (`PartResult`); the refusal has already been shown here (banner, markers, conflict).
       */
      const savePart = async (part: PendingEdit[]): Promise<PartResult> => {
        // ⚠ The rows of THIS patch — exactly their required-input marks are replaced
        // below. Marks of other rows (from a previous, not yet retried
        // save) stay as they are: this call knows nothing about them.
        const touchedRowKeys = new Set(part.map((edit) => edit.rowKey));

        // ⚠ A snapshot of WHAT WENT to the server — `discardPendingRows` uses it
        // to tell a confirmed edit from one the operator made to the same
        // cell while the patch was in flight.
        const sent = new Map(part.map((edit) => [pendingCellKey(edit), edit]));

        let response: Awaited<ReturnType<typeof patch>>;
        try {
          response = await patch(buildRequest(tableInstanceId, periodKey, part));
        } catch (error) {
          // ⛔ `V-01`: rejected edits are HELD — they stay unsaved, with
          // a marker and a reason, but the following autosave batches no longer
          // carry them. Correct edits rejected together with them are delivered separately.
          holdRejectedEdits(tableInstanceId, periodKey, error, part);

          if (error instanceof EcrApiError && error.isConflict) {
            // ⛔ `B-09`: a conflict has an EXIT, not just a list — the panel
            // ("Keep mine" / "Discard mine") lives until it is resolved.
            setOpenConflict({
              conflicts: error.conflicts as CellConflictDto[],
              more: moreConflictsOf(error),
            });

            // Divided values somebody else has entered: the marks and the split window show them as well.
            if ((error.conflicts as CellConflictDto[]).some((conflict) => conflict.theirParts != null)) {
              void queryClient.invalidateQueries({ queryKey: permitHistoryKey(documentId, periodKey) });
            }
          }

          if (error instanceof EcrApiError && error.isRequiredInputMissing) {
            setRequiredInputBlocked((prev) => [
              ...prev.filter((c) => !touchedRowKeys.has(c.rowKey)),
              ...error.requiredInputCells,
            ]);

            // ⚠ `ECR-CALC-0437` already has its own, fuller `Alert` above
            // (`requiredInputBlocked`) — a second banner with essentially the same
            // message would scatter attention rather than add information.
            setSaveError(null);
            setSaveErrorReasons([]);
          } else if (error instanceof EcrApiError && error.isTransientBusy) {
            // ⛔ AN-123 (`R1-03`/`R2-01`): "data busy" is not a refusal but a wait.
            // No red banner: edits are not held, the retry is scheduled
            // (`holdRejectedEdits` → `scheduleBusyRetry`), and the person sees a
            // neutral "waiting" state (`busyWaiting`) in the button row.
            // ⛔ R7-Y8 / Y8-02: if the retry is NOT scheduled (`503 databaseBusy` exhausted
            // `DatabaseBusyAutoRetries`), this is already a refusal — the reason is in the banner, next to it
            // "Retry save" and the mark (`noteSaveFailed` in `holdRejectedEdits`).
            if (!isBusyRetryWaiting()) setSaveError(refusalText(error));
            setSaveErrorReasons([]);
            setSplitRefusal(null);
          } else {
            // ⛔ Q-30x (High): here is the fix itself — the real, localized server
            // text ("Column «C1» expects a number." and the like) is shown as
            // is, and not lost in an unhandled promise rejection. This is exactly
            // the line the "NOT SAVED — SEE THE ERROR ABOVE" stub meant,
            // which until now had nothing to point at.
            //
            // ✎ `FR-14.9a`: `refusalText`, not `error.message` — a detail without
            // `messageKey` is written in Ukrainian, which does not exist in the product; instead of
            // it — the problem name from the catalogue. The same for a refusal that is not ours
            // (network, `TypeError`): before that `String(error)` stood here.
            // ✎ Live pass 10.11: `403 deniedCells` does not list cells — they and the reason (not the technical name) are named by
            // `deniedCellReasons`, and the general text has no "Reason for the first: CalculatedCell".
            const denied = deniedCellReasons(error, part, cached);
            setSaveError(
              denied.length > 0 ? t('grid.deniedCellsSummary', { count: deniedCountOf(error, denied.length) }) : refusalText(error),
            );
            setSaveErrorReasons(denied.length > 0 ? denied : rejectedCellReasons(error));
            setSplitRefusal(splitRefusalOf(error));
          }

          // ⚠ A rethrow is NOT performed: no caller (`onPaste`, the "Save" button,
          // `applyHistory`, autosave) awaits this promise or
          // handles the failure itself — all call `void save(...)`. The state
          // above already shows the reason to the user; a repeated `throw` here
          // would give ONLY an unhandled promise rejection in the console (exactly the
          // symptom documented by Stage 1), with no addressee.
          // ⚠ "Data busy" with a scheduled retry is not a refusal: the person sees "waiting", not a banner (PSS-17, M1).
          return error instanceof EcrApiError && error.isTransientBusy && isBusyRetryWaiting() ? 'waiting' : 'refused';
        }

        // ⛔ F58: the server has accepted the part - nothing below may turn it into a refusal (`afterSaved.ts`).
        afterSaved(queryClient, { tableInstanceId, periodKey }, [
          // ⛔ Audit 2026-09-16 §10.2 (High, silent data loss): `setPending(new Map())`
          // stood here — an unconditional clearing of ALL unsaved
          // edits, not only the rows of THIS patch. `save()` is called by four
          // independent, non-serialized paths (autosave, Ctrl+S, paste,
          // undo/redo), and nothing prevents two requests from being in flight
          // simultaneously: a slow patch of row A, on completing, threw away the edit
          // of row C, which NOBODY had sent yet. The same resolve invalidates the slice,
          // so the value vanished from the screen too — no error, no
          // "unsaved" mark, no recovery.
          //
          // ⚠ The filter is the same `touchedRowKeys` by which
          // `requiredInputBlocked`/`requiredInputWarnings` below are already filtered: a patch's success
          // concerns EXACTLY its rows and nobody else's.
          //
          // ⚠ `D14-12`: the confirmation goes into the document STORE, not into the grid
          // state. `sent` is mandatory here — without it the edit the
          // operator made to the same cell while this patch was in flight would vanish too.
          () => discardPendingRows(tableInstanceId, periodKey, touchedRowKeys, sent),
          // ⚠ `G1-03`: the slice save went through — closing the tab trusts the beacon again.
          () => noteSaveSucceeded(tableInstanceId, periodKey),

          // ⚠ The same state as `pending`: the next slice already carries the real
          // value, and the local basis is no longer needed by anyone — but likewise
          // only for the rows of this patch. The key here is `rowKey:columnCode`
          // (`cellKey`), so the row is taken from the key, not from the value.
          () => {
            setOverrides((prev) => discardRows(prev, touchedRowKeys, (key) => rowKeyOfCellKey(key)));

            // ⚠ The success of THIS patch removes the banner. Markers of rejected cells live in the
            // store (`V-01`) and are removed there, exactly with the cells the
            // server has just accepted (`discardPendingRows` above): a rejected cell
            // of the same row that was not in the batch stays marked.
            // ⚠ Computed cells separated before sending (`blocked`) are not saved — their banner stays.
            if (blocked.length === 0) {
              setSaveError(null);
              setSaveErrorReasons([]);
            }
          },
          () => {
            // Success means that among the rows of this patch there is no Block:
            // otherwise the server would have rejected the whole batch (ECR-CALC-0437) and not returned
            // 200. Warn, on the contrary, comes EXACTLY in a successful response.
            setRequiredInputBlocked((prev) => prev.filter((c) => !touchedRowKeys.has(c.rowKey)));
            // ⚠ Read here and not inside the state update: an error there would take the whole table off the screen.
            const missing = response.validation
              .filter(
                (m): m is typeof m & { rowKey: string; columnCode: string } =>
                  m.ruleCode === 'ECR-CALC-0437' && m.rowKey !== null && m.columnCode !== null,
              )
              .map((m) => ({
                rowKey: m.rowKey,
                columnCode: m.columnCode,
                ruleCode: m.ruleCode,
                message: m.message,
                methodologies: m.methodologies ?? null,
              }));
            setRequiredInputWarnings((prev) => dedupeRequiredInputs([...prev.filter((c) => !touchedRowKeys.has(c.rowKey)), ...missing]));
            setPatchNotices((prev) => mergePatchNotices(prev, touchedRowKeys, response.validation));
          },
          // ⚠ AN-123: the save went through — the "waiting for data to free up" state is cleared.
          // ⛔ Y8-04: only for THIS slice — the retry of another slice is not cancelled.
          () => noteBusyRetryResolved(tableInstanceId, periodKey),
        ]);

        return 'saved';
      };

      try {
        // ⛔ PSS-17: a batch above the server ceiling (50,000 cells) — in sequential parts, not one `PATCH`
        // that the server would reject entirely. A batch within the ceiling is one part, the same request as before.
        // The next part takes row versions from the cache already raised by the previous response; the first refusal
        // stops the rest (unsent stays unsaved in the store) — `patchParts.ts`.
        await saveInParts(edits, savePart, {
          tableInstanceId,
          periodKey,
          slice: () => loadedSliceOf(queryClient, { tableInstanceId, periodKey }),
          versionOverrides,
        });
      } finally {
        // ⚠ ONLY its own entry is removed (`beginInFlight`), and this wakes the deferred
        // edits of this request's rows — now the version in the cache is new. Rows of ALL parts stay "in flight" until
        // the end of the batch: an edit of such a row made between parts waits and goes with the version from the response.
        endInFlight();
      }
    },
    [patch, documentId, periodKey, tableInstanceId, queryClient],
  );

  /**
   * Sends edits that did NOT pass through `applyEditedValue` (paste, undo/redo),
   * — but first puts them into the document store.
   *
   * ⛔ Before, paste and undo/redo built the patch bypassing the store: a rejected paste
   * showed the reason but without a cell marker and "Retry save", and vanished with
   * a reload; and an unsaved keyboard edit of the same cell
   * stayed in the store and the next autosave OVERWROTE the just-
   * cancelled value. Now it is the same path as an ordinary edit: success removes the
   * edit from the store (`discardPendingRows`), refusal holds it (`V-01`) — with
   * a marker, Retry and without blocking the others.
   *
   * ⚠ Sending is IMMEDIATE, as before: paste from Excel is one deliberate action, and
   * there is nothing to wait for with a debounce.
   */
  // The divided values the marks show (set below, where the marks are): clearing a cell says which ones the person saw.
  const seenPartsRef = useRef<((edit: PendingEdit) => PendingEdit) | null>(null);
  const saveThroughStore = useCallback(
    (entered: PendingEdit[]) => {
      const unsaved = pendingSlice(tableInstanceId, periodKey);
      const table = unsaved.size === 0 ? undefined : loadedSliceOf(queryClient, { tableInstanceId, periodKey });
      const planned =
        table === undefined
          ? entered
          : entered.map((edit) => overUnsaved(table, edit, unsaved.get(pendingCellKey(edit)), inFlightEdit(tableInstanceId, periodKey, edit)));
      const edits = seenPartsRef.current === null ? planned : planned.map(seenPartsRef.current);

      // ⛔ As a batch, not a `putPendingEdit` loop: one-by-one each cell copied
      // the whole slice and notified subscribers — pasting 30,000 cells became
      // quadratic in the synchronous `onPaste`.
      putPendingEdits(tableInstanceId, periodKey, edits);

      void save(edits);
    },
    [save, queryClient, tableInstanceId, periodKey],
  );

  // The person's own «save again» (`editsToSaveAgain`): Ctrl+S and the retry buttons.
  const shownVersion = view?.templateVersionId;
  const saveAgain = useCallback(
    () => void save(editsToSaveAgain(tableInstanceId, periodKey, shownVersion)),
    [save, tableInstanceId, periodKey, shownVersion],
  );

  // ⚠ `save` is read from outside the React render (document autosave), so
  // the LATEST incarnation of it is needed, not the one at subscription time.
  const saveRef = useRef(save);
  useEffect(() => {
    saveRef.current = save;
  }, [save]);

  /*
   * ⛔ `D14-12`, step 2. A debounce cancellation on unmount stood here —
   * and it was a deliberate trade "better to lose an edit than to send a `PATCH` from
   * a dead component" (`W-02`). The trade is gone: the edit lives in the
   * document store, and the save plan is in one debouncer per document
   * (`autosave.ts`). The grid only declares itself the saver of ITS slice for the time
   * it is on screen: while it is here, the patch result is visible to it (banner,
   * conflicts, cell markers); as soon as it is gone, the document takes over the slice.
   *
   * ⚠ A stable wrapper over `saveRef` is registered, not `save` itself:
   * otherwise every change of `save` (and it depends on `patch`) would re-register the
   * saver, and between removal and installation there would be a window in which the slice
   * looked ownerless.
   */
  useEffect(
    () =>
      registerSliceSaver(tableInstanceId, periodKey, (edits) => {
        void saveRef.current([...edits]);
      }),
    [tableInstanceId, periodKey],
  );

  // ⛔ Rounded cells (D-116, FR-9.16c) — a list of "was → became", not
  // a flag for the whole slice. The mark is placed only on CHANGED cells: otherwise
  // the counter "rounded N values" would show all numbers with a fractional part
  // and nobody would look at it any more. The original is stored because
  // a message without a list is "something changed, figure it out yourself".
  const [rounded, setRounded] = useState<readonly RoundedCell[]>([]);
  const [showRounded, setShowRounded] = useState(false);
  // ✎ DOCUX L1 (BUG-8): "Rounded N value(s)" is closed with a cross; cell marks stay until the next paste.
  const [roundedNoticeOpen, setRoundedNoticeOpen] = useState(false);
  // ⛔ Grid chunk budget: `GridDialogs` (lazy) is mounted with the first opening of any dialog and stays
  // mounted — closing goes with the Mantine animation, as before the extraction.
  const [dialogsMounted, setDialogsMounted] = useState(false);
  if (!dialogsMounted && (showRounded || rejected.length > 0 || confirmRequest !== null || batchConfirm !== null)) {
    setDialogsMounted(true);
  }

  // ⛔ Directive "required methodology input columns": two different
  // server messages about the same fact ("the row already has a methodology defined,
  // and it has an unfilled input") — Block REJECTS the batch
  // (`ECR-CALC-0437` with `EcrApiError`), Warn PASSES and is returned in
  // `PatchCellsResponse.validation`. Both are stored per ROW, not as a
  // whole slice: another table or another row must not go out here.
  const [requiredInputBlocked, setRequiredInputBlocked] = useState<
    readonly RequiredInputCell[]
  >([]);
  const [requiredInputWarnings, setRequiredInputWarnings] = useState<
    readonly RequiredInputCell[]
  >([]);
  // The rest of `Warning`/`Info` of a successful patch (`patchNotices.tsx`).
  const [patchNotices, setPatchNotices] = useState<readonly PatchNotice[]>([]);

  // ⛔ Q-30x (High): previously the real reason for a save refusal (for example,
  // `Column «C1» expects a number.`, ECR-CELL-0422) reached the client
  // correctly but was shown nowhere — the toolbar drew only the stub
  // "NOT SAVED — SEE THE ERROR ABOVE", and the text itself was lost in an unhandled
  // promise rejection that only the developer console sees. `saveError` is
  // the server TEXT as is (FR-14.24), `rejections` — the cells it
  // concerns (`cellsOfSaveError`, `saveErrors.ts`), for a marker over
  // the cell on the same pattern as the required input columns (Q-306).
  //
  // ⚠ NOT for `ECR-CALC-0437`: that refusal already has its own, fuller `Alert`
  // (`requiredInputBlocked` below) — duplicating the same text in two
  // banners would scatter attention where the reason is already named.
  const [lastSaveError, setSaveError] = useState<string | null>(null);
  // ✎ D2: reasons from the 422 body (`cells[].message`) — the banner names the rule, not just the count.
  const [saveErrorReasons, setSaveErrorReasons] = useState<readonly RejectedCellReason[]>([]);
  // ✎ (j) j3: «not saved — the month is split between two permits»: the banner offers «Split <month>».
  const [splitRefusal, setSplitRefusal] = useState<SplitRefusal | null>(null);

  // ⛔ `V-01`: the cells the server rejected come from the document STORE, not from the
  // grid state. Autosave sees them there (so as not to carry them), they
  // survive grid unmounting there, and they are removed there as soon as the cell is accepted
  // or corrected.
  const rejections = usePendingRejections(tableInstanceId, periodKey);

  // ⛔ AN-123 (`R1-03`/`R2-01`): the document is waiting for a retry after "data busy".
  // This is not a refusal: edits are not held, autosave will repeat them itself, so
  // a red mark and "Retry save" at this time would only scare and call for manual work.
  const busyWaiting = useBusyRetryWaiting();
  // ⚠ `G1-04`: the last save of THIS slice did not go through (network, `5xx`) —
  // document knowledge, not grid knowledge: a grid mounted anew after returning to the
  // sheet has `saveStatus` `idle`, and without this "Retry save" did not appear.
  const failedSave = useFailedSave(tableInstanceId, periodKey);

  // ⚠ `FR-2.16`: cells the server wrote under `Warn` outside the access window
  // (`PatchCellsResponse.outOfWindow`, `outOfWindowMarks.ts`), and those the server
  // remembers from the log (`TableSliceDto.outOfWindowCells`) — after F5 too.
  const outOfWindow = useOutOfWindowMarks(
    tableInstanceId,
    periodKey,
    paged.data?.outOfWindowCells,
  );

  // ⚠ History change counter. The stack lives in a `ref` — otherwise every edit
  // would recreate it and lose depth; but then React does not know that
  // "can undo" has changed, and the buttons would stay grey forever.
  // ⚠ Widths — per user and table DEFINITION (`FR-14.29`, `D-201`):
  // the key is `tableDefId`, not `tableInstanceId`, otherwise widths would be lost on
  // every new period. The hook resets its state itself when the table changes.
  const textScale = TextScale[useTextSize()];
  const { widths, onResize: saveColumnWidths, reset: resetColumnWidths } = useColumnWidths(tableDefId, columnWidth(undefined, null, undefined, 0, textScale));
  useEffect(() => {
    preloadPart(loadCellColorMenu);
  }, []);
  // ✎ Frozen key columns: the user's choice per table (`frozenColumnsSync.ts`); `undefined` - the default rule.
  const { count: frozenOverride, setCount: setFrozenOverride } = useFrozenColumns(tableDefId);

  const [historyRevision, setHistoryRevision] = useState(0);
  const touchHistory = useCallback(() => setHistoryRevision((value) => value + 1), []);

  // ⛔ History is reset on moving to another table: a step applied to
  // a foreign slice would write values into cells with the same codes but
  // of another document. The same for another version of the template (F381).
  useEffect(() => {
    history.current.rescope(`${tableInstanceId}:${periodKey}:${shownVersion}`);
    touchHistory();
  }, [tableInstanceId, periodKey, shownVersion, touchHistory]);

  useEffect(() => {
    // ⚠ `pending` is NO LONGER reset here, and this is not an oversight: edits live in
    // the store under the key `tableInstanceId:periodKey`, so a slice change just
    // moves the view to another key. Resetting would mean erasing someone else's thing —
    // edits of the slice the operator has just left and may return to.
    setOverrides(new Map());
    setConfirmRequest(null);
    setBatchConfirm(null);
    setOverrideRequest(null);
    setManualOnly(false);
    manualCursor.current = null;

    // ⚠ Selection also belongs to THIS slice: row index 50 in another table
    // points to other data, and a paste would start from a foreign anchor.
    selection.current = null;
    totalsSelection.current = null;

    // ⚠ And focus — for the same reason (`UI-08`): the formula bar would show
    // the expression of the column with the same number, but from another table.
    publishFocus(tableInstanceId, periodKey, null);
    publishSelection(tableInstanceId, periodKey, null);

    touchHistory();

    // ⚠ And the debounce is no longer cancelled here. Before, it was a mandatory
    // cleanup: the timer carried `tableInstanceId`/`periodKey` in its
    // closure and after the switch would have saved the edit into a FOREIGN slice. Now
    // the scheduled batch is built from the store itself, where each edit already
    // lies under its own slice key — there is nothing to mix up.
  }, [tableInstanceId, periodKey, touchHistory]);

  /**
   * Column width change.
   *
   * ⚠ The cache (`localStorage`) is written immediately, the server (`BE-20`,
   * `grid.columnWidths.{tableDefId}`) — with a debounce and on unmount:
   * the hook collapses a series of border-drag events into one request.
   */
  const onColumnResize = useCallback(
    (event: { detail: unknown }) => {
      const changed = widthsFromEvent(event.detail);
      if (Object.keys(changed).length === 0) return;

      saveColumnWidths(changed);
    },
    [saveColumnWidths],
  );

  const data = view;

  /**
   * Highlighted navigation target from a remark (`FR-5.6`).
   *
   * ⚠ Together with the request number: a repeated navigation to the SAME cell must
   * restart both the highlight and its timer — otherwise a second click would extinguish the
   * highlight on the remainder of the first.
   */
  const [navigated, setNavigated] = useState<{ key: string; seq: number } | null>(null);
  const navigatedCell = navigated?.key ?? null;

  // ✎ integ-table-filter-sort (review #1416): a navigation target hidden by the table FILTER is not silently dropped —
  // the query bar says so and offers "clear filter"; that clears the filters (sort stays) and replays the target locally.
  const [hiddenTarget, setHiddenTarget] = useState<CellNavigationRequest | null>(null);
  const [replayTarget, setReplayTarget] = useState<CellNavigationRequest | null>(null);
  const replaySeq = useRef(-1_000_000);
  const goTo = useCallback((target: CellNavigationTarget & { readonly position?: number }) => {
    replaySeq.current -= 1;
    setReplayTarget({ ...target, seq: replaySeq.current });
  }, []);
  const serverOrder = serverQuery.view?.order;
  const hiddenByFilter = useCallback(
    (rowKey: string): boolean =>
      (tableQuery.filters.length > 0 || manualOnly) &&
      (serverOrder !== undefined ? !serverOrder.includes(rowKey) : listed !== undefined && cellCoordinateOf(listed, false, rowKey, null) !== null),
    [tableQuery.filters.length, manualOnly, listed, serverOrder],
  );
  const showHiddenRow = useCallback(() => {
    if (hiddenTarget === null) return;
    setTableQuery({ ...tableQuery, filters: [] });
    setManualOnly(false);
    goTo(hiddenTarget);
    setHiddenTarget(null);
  }, [hiddenTarget, tableQuery, setTableQuery, goTo]);
  const dismissHiddenRow = useCallback(() => setHiddenTarget(null), []);
  const hiddenRowText = useMemo(() => {
    if (hiddenTarget === null || hiddenTarget.rowKey === null || (tableQuery.filters.length === 0 && !manualOnly) || fullSlice === undefined) return null;
    const index = fullSlice.rows.findIndex((row) => row.rowKey === hiddenTarget.rowKey);

    // A long table: the row may be on a page never loaded.
    if (index < 0) return longTable ? t('grid.rowUnnamed', { mark: hiddenTarget.rowKey.slice(-4) }) : null;

    return fullSlice.rows[index]?.label ?? `#${String(index + 1)}`;
  }, [hiddenTarget, tableQuery.filters.length, manualOnly, fullSlice, longTable]);

  // ⚠ Client marks are separate from the slice: the server knows neither about unsaved
  // edits nor that a value was rounded on paste right here.
  const flags = useMemo<LocalCellFlags>(
    () => ({
      dirty: new Set(pending.keys()),
      rounded: new Set(rounded.map((cell) => cellKey(cell.rowKey, cell.columnCode))),
    }),
    [pending, rounded],
  );


  // ⛔ Q-30x (High): the same pattern as the required input columns above
  // — a marker BY CELL KEY that is ADDED on top of any state of
  // `cellStateOf`, rather than competing with it. Filled with REAL data from
  // the server response (`cellsOfSaveError`, `saveErrors.ts`), not a guess.
  const saveErrorByCell = useMemo(() => {
    const byCell = new Map<string, string>();
    for (const rejection of rejections.values()) {
      byCell.set(cellKey(rejection.edit.rowKey, rejection.edit.columnCode), rejection.message);
    }

    return byCell;
  }, [rejections]);

  // ⚠ The banner explains the REJECTED cells as long as they exist, even when the last batch
  // (of other cells) went through: "Saved" next to a red corner without a reason
  // would read as "everything saved". Row-level refusals (`ECR-CALC-0437`) do not
  // come here — they have their own, fuller banner (`requiredInputBlocked`).
  // fx-clear-required-cell: cleared required cells get ONE message of their own (row, column, «the saved value is kept»), not the
  // general count; the rest of the refusals keep their text next to it.
  const keptRequired = useMemo(() => clearedRequired(fullSlice, rejections), [fullSlice, rejections]);
  const otherReasons = useMemo(
    () => saveErrorReasons.filter((reason) => !isAmong(keptRequired, reason)),
    [saveErrorReasons, keptRequired],
  );
  const onlyKeptRequired = keptRequired.length > 0 && saveErrorReasons.length > 0 && otherReasons.length === 0;
  // The month was refused as one number and is divided by now: the refusal is over.
  const splitDone = splitRefusal !== null && splitRefusal.cells.length > 0 && !splitRefusal.cells.some((cell) => rejections.has(pendingCellKey(cell)));
  const saveError = splitDone ? null : lastSaveError;
  const saveErrorText = useMemo(() => {
    const kept = keptRequired.length === 0 ? [] : [requiredKeptText(fullSlice, keptRequired)];
    if (saveError !== null) return [...kept, ...(onlyKeptRequired ? [] : [saveError])].join(' ');

    const reasons = new Set(
      [...rejections.values()].filter((r) => r.scope === 'cell' && !isAmong(keptRequired, r.edit)).map((r) => r.message),
    );

    return kept.length + reasons.size === 0 ? null : [...kept, ...reasons].join(' ');
  }, [saveError, rejections, keptRequired, onlyKeptRequired, fullSlice]);
  /** Drops the clearing of these cells: the saved value was never removed and shows again. */
  const restoreRequired = useCallback(() => {
    for (const cell of keptRequired) discardPendingEdit(tableInstanceId, periodKey, cell);
    // A confirmed clearing also lives in the local basis, which would keep the cell empty on the screen.
    const keys = new Set(keptRequired.map((cell) => cellKey(cell.rowKey, cell.columnCode)));
    setOverrides((current) => new Map([...current].filter(([key]) => !keys.has(key))));
    if (onlyKeptRequired) {
      setSaveError(null);
      setSaveErrorReasons([]);
    }
  }, [keptRequired, onlyKeptRequired, tableInstanceId, periodKey]);

  // ⛔ Directive registry-lookup, PR A4: `ColumnDto.lookupRegistryDefId` is the
  // registry ID, and the entries endpoint is addressed by CODE
  // (`GET /api/v1/registries/{code}/entries`) — the same mismatch that
  // `ColumnEditor.tsx` (A3) already resolved. Resolution goes in two steps: the registry
  // list (ID → code) once for any number of `Lookup` columns,
  // then one entries request PER REGISTRY (not per column — several
  // columns may share the same registry, `gridColumns` above).
  // ✎ debts-1216 (#2): columns — from the whole slice, and before it from the first screen (the same columns): registry entries
  // are requested in parallel with the slice, not after it.
  const lookupSourceColumns = data?.columns;
  const lookupRegistryDefIds = useMemo(
    () => [
      ...new Set(
        (lookupSourceColumns ?? [])
          .filter((column) => column.dataType === 'Lookup' && column.lookupRegistryDefId !== null)
          .map((column) => column.lookupRegistryDefId as number),
      ),
    ],
    [lookupSourceColumns],
  );

  // ✎ Permits: a Lookup column may point to a permit type header (`PRM_<TYPE>`) — the ordinary registry list
  // hides it, so id → code is resolved through the Lookup targets (`includePermitHeaders`). Entries are read by the same
  // `GET …/entries?asOf=` at period end: the server returns only active permits valid on that date.
  const { query: lookupTargets, accessDocumentId } = useLookupTargetsSource(documentId);

  // ✎ perf-doc93: the Lookup targets list does not wait for the whole slice — its request goes with the first screen, in parallel with the slice
  // (HSE401, 6,430 rows: the list waited for the slice, and its arrival rebuilt the whole grid once more before the first cell).
  // `prefetchQuery` does not throw errors and gives no banner: the banner is still only in `registriesList`, when Lookup columns exist.
  // ✎ review #1079: only when the table HAS Lookup columns — known from the first screen (dynamic tables, ~0.6 s) earlier than the
  // whole slice; a table without Lookup does not ask for the list at all.
  const hasLookupColumns = (data?.columns ?? []).some(
    (column) => column.dataType === 'Lookup' && column.lookupRegistryDefId !== null,
  );
  useEffect(() => {
    if (!hasLookupColumns) {
      return;
    }

    const source = accessDocumentId === null ? lookupTargetsQuery() : documentLookupTargetsQuery(accessDocumentId);
    void queryClient.prefetchQuery({ ...source, staleTime: LookupEntriesStaleTimeMs });
  }, [queryClient, accessDocumentId, hasLookupColumns]);
  const registriesList = useQuery({
    ...lookupTargets,
    enabled: lookupRegistryDefIds.length > 0,
    // ✎ perf-doc93: the same freshness as the previous request — otherwise the grid would ask for the list a second time right after it.
    staleTime: LookupEntriesStaleTimeMs,

    // ⚠ The registry list changes rarely (an administrative action, not the
    // operator's work) — a longer `staleTime` than the `App.tsx` default (30 s) is
    // not needed here: the default is rarely re-requested within a single
    // session of working with the document anyway.
  });
  // ✎ perf-doc93: the list cache is also filled by the previous request (above) — before it is known whether there are Lookup columns; we read it
  // only as an array (a non-array response — empty, not a grid failure).
  const registryTargets = useMemo(
    () => (Array.isArray(registriesList.data) ? registriesList.data : []),
    [registriesList.data],
  );

  const lookupRegistryCodes = useMemo(() => {
    const byId = new Map(
      registryTargets.map((registry) => [registry.id, registry] as const),
    );
    return lookupRegistryDefIds
      .map((id) => {
        const registry = byId.get(id);
        return { id, code: registry?.code, isTemporal: registry?.isTemporal ?? false };
      })
      .filter(
        (entry): entry is { id: number; code: string; isTemporal: boolean } =>
          entry.code !== undefined,
      );
  }, [lookupRegistryDefIds, registryTargets]);

  /*
   * ⛔ Live-run defect: `GET …/entries` required `asOf` UNCONDITIONALLY, and
   * no cell Lookup picker of the grid sent it — the server (fix in
   * `GetRegistryEntriesHandler.cs`, the same PR) refused with `422` for
   * EVERY registry, including non-temporal ones. Now `asOf` goes only for a
   * TEMPORAL registry — and it is the PERIOD END date of the document
   * (`periodEnd` from the project calendar, D1-02), not "today": a cell
   * of a March document must offer entries valid in March (FR-8.5),
   * even if today is October.
   */
  const lookupAsOf = periodEnd;

  // ⛔ D1-06: a registry that is a PART of a composition with a temporal parent is itself non-temporal (`isTemporal: false`), but
  // the list of its entries depends on the date — the server requires `asOf` for it too (`422 asOfRequired`), while the client sent
  // it only for `isTemporal`, so the picker stayed empty. The composition chain is not described in the registry list, so
  // we learn from the refusal: remember the code and keep sending the period end date (as for a temporal one).
  const [, bumpAsOfRequired] = useState(0);

  const lookupEntriesQueries = useQueries({
    queries: lookupRegistryCodes.map(({ id, code, isTemporal }) => {
      const needsAsOf = isTemporal || asOfRequiredCodes.has(code);
      const asOf = needsAsOf ? lookupAsOf : null;

      // HSE401: all Lookup columns of a registry have one `level=X` filter - narrow the list on the server (`?level=`);
      // otherwise the list is shared, and each column narrows it itself (`entriesOfLevel`).
      const level = sharedLookupLevel(lookupSourceColumns ?? [], id);

      // ⛔ A temporal registry without a date is not requested at all: a request without
      // `asOf` is rejected by the server (`422`), and any "guessed" date would show
      // entries that the PATCH would then reject (D1-02). The calendar arrives in a moment.
      const enabled = !needsAsOf || asOf !== null;

      // ⚠ The base path is a SEPARATE template string, without `?asOf=` inside:
      // `EndpointCoverageTests.Кожна_адреса_яку_викликає_клієнт_існує_на_сервері`
      // takes ALL content BETWEEN a pair of quotes as an address — a query string in the
      // same literal would look to it like a separate non-existent route.
      const baseUrl = `/api/v1/registries/${encodeURIComponent(code)}/entries`;

      return {
        queryKey: [
          ...queryKeys.registries.entries(code),
          asOf,
          ...(level === null ? [] : [level]),
          // Role right on the project — a list for this document only, not a shared one.
          ...(accessDocumentId === null ? [] : ['access', accessDocumentId]),
        ],
        queryFn: async () => {
          try {
            const params = new URLSearchParams();
            if (asOf !== null) params.set('asOf', asOf);
            if (level !== null) params.set('level', level);
            if (accessDocumentId !== null) params.set('accessDocumentId', String(accessDocumentId));
            const query = params.toString();

            return await apiFetch<RegistryEntryDto[]>(query === '' ? baseUrl : `${baseUrl}?${query}`);
          } catch (error) {
            // D1-06: "asOf is required" for a registry we considered non-temporal — remember it and
            // rebuild the request now with the date (the query key changes together with it).
            if (asOf === null && isAsOfRequired(error) && !asOfRequiredCodes.has(code)) {
              asOfRequiredCodes.add(code);
              bumpAsOfRequired((value) => value + 1);
            }

            throw error;
          }
        },
        enabled,

        // ⚠ Perf: a registry has up to 50k entries, and it is changed by an administrator,
        // not the grid operator. The app default (`staleTime` 30 s + refetch on
        // focus) re-downloaded ALL Lookup registries on every return to the
        // tab. Bounded staleness (`LookupEntriesStaleTimeMs`), not
        // `Infinity`: focus refetch stays, but only for a stale cache —
        // a registry edit in another tab/by another user reaches the
        // grid within 5 minutes at most. An edit in this tab is delivered by
        // the invalidation of `queryKeys.registries.entries(code)` (entry editor/
        // import) regardless of `staleTime`. There is no registry revision in
        // `RegistryEntryDto`/`RegistryDefDto`, so it is not added to the key.
        staleTime: LookupEntriesStaleTimeMs,
      };
    }),

    // ⚠ Without `combine` `useQueries` returns a NEW array on every render — after it
    // a new `Map` below and a rebuild of the grid `columns` on every render.
    // `combine` (module-level, hence a stable function) + TanStack structural sharing
    // keep these arrays the same until the data changes.
    combine: combineLookupEntries,
  });

  const lookupEntriesByRegistryId = useMemo(() => {
    const map = new Map<number, readonly RegistryEntryDto[]>();
    lookupRegistryCodes.forEach(({ id }, index) => {
      const entries = lookupEntriesQueries.data[index];
      if (entries !== undefined) map.set(id, entries);
    });

    return map;
  }, [lookupRegistryCodes, lookupEntriesQueries.data]);

  // ✎ PS-P2: ids of closed entries that are absent from the list on the date —
  // their name is fetched separately, instead of a raw id in the cell.
  // ⛔ From the WHOLE table, not the filtered view: otherwise every filter gives a new list, and with it the row states for Issues
  // are worked out again (fx-table-filter-freeze-counts); the filter's own value list also names rows that are hidden now.
  const unlistedInRows = useMemo(() => {
    if (knownSlice === undefined) return [];

    return lookupRegistryCodes.flatMap(({ id, code }) => {
      const columnCodes = knownSlice.columns
        .filter((column) => column.dataType === 'Lookup' && column.lookupRegistryDefId === id)
        .map((column) => column.code);
      if (columnCodes.length === 0) return [];

      const ids = unlistedIdsOf(
        knownSlice.rows.flatMap((row) => columnCodes.map((columnCode) => row.cells[columnCode])),
        lookupEntriesByRegistryId.get(id),
      );

      return ids.length === 0 ? [] : [{ registryId: id, code, ids }];
    });
  }, [knownSlice, lookupRegistryCodes, lookupEntriesByRegistryId]);
  // ✎ Paging: a value chosen in the filter may stand in no row that is read (a kept filter): its name is asked for as well. ⛔ As text, and only
  // what the rows do not ask for: a filter that brings nothing new leaves the requests, and the row states with them, as they are.
  const unlistedChosen = useMemo(
    () => JSON.stringify(tableQuery.filters.flatMap((filter) => {
      const column = filter.vs === undefined ? undefined : fullSlice?.columns.find((candidate) => candidate.code === filter.col);
      const registry = column?.dataType === 'Lookup' ? lookupRegistryCodes.find(({ id }) => id === column.lookupRegistryDefId) : undefined;
      if (registry === undefined) return [];
      const asked = unlistedInRows.filter(({ registryId }) => registryId === registry.id).flatMap((request) => request.ids);
      const ids = unlistedIdsOf(filter.vs ?? [], lookupEntriesByRegistryId.get(registry.id)).filter((id) => !asked.includes(id));

      return ids.length === 0 ? [] : [{ registryId: registry.id, code: registry.code, ids }];
    })),
    [tableQuery.filters, fullSlice, lookupRegistryCodes, lookupEntriesByRegistryId, unlistedInRows],
  );
  const unlistedRequests = useMemo(() => [...unlistedInRows, ...(JSON.parse(unlistedChosen) as typeof unlistedInRows)], [unlistedInRows, unlistedChosen]);

  const unlistedDetailsByRegistryId = useUnlistedLookupDetails(unlistedRequests, accessDocumentId);
  const unlistedLabelsByRegistryId = useMemo(
    () => unlistedLabelsOf(unlistedDetailsByRegistryId),
    [unlistedDetailsByRegistryId],
  );

  // ✎ DOCUX (live pass 27.11): the formula bar and inspector show a registry cell THE SAME way as it shows itself
  // ("Diesel"), not the stored entry id ("Value: 7"). The same rule as the column `cellTemplate` below.
  const displayOf = useCallback(
    (columnCode: string, value: unknown): string | null => {
      const column = data?.columns.find((candidate) => candidate.code === columnCode);
      if (column === undefined || column.dataType !== 'Lookup' || column.lookupRegistryDefId === null) return null;

      return lookupCellDisplay(
        value,
        entriesOfLevel(lookupEntriesByRegistryId.get(column.lookupRegistryDefId) ?? [], column.lookupFilter),
        unlistedLabelsByRegistryId.get(column.lookupRegistryDefId),
      );
    },
    [data, lookupEntriesByRegistryId, unlistedLabelsByRegistryId],
  );

  // ✎ UAT 08.11 (F13-p209 P2-2): a row with a lost reference — WHICH value and why ("permit KZ…, valid
  // 01.03.2026 – …, does not cover January 2026"). The data is already on the client: the list on the date and the fetched closed entries.
  const documentPeriod = useDocumentPeriod(periodKey);
  const rowLookupProblems = useMemo(() => {
    if (knownSlice === undefined) return new Map<string, RowLookupProblem>();
    const permitRegistries = new Set(
      registryTargets.filter((registry) => isPermitTarget(registry)).map((registry) => registry.id),
    );

    return rowLookupProblemsOf(
      knownSlice,
      (registryId, id) => {
        const listed = entryIndexOf(lookupEntriesByRegistryId.get(registryId))?.get(id);
        if (listed !== undefined) return { label: listed.display || listed.code, validFrom: listed.validFrom, validTo: listed.validTo };
        const detail = unlistedDetailsByRegistryId.get(registryId)?.get(id);

        return detail === undefined
          ? undefined
          : { label: localized(detail.displayL10n) || detail.code, validFrom: detail.validFrom, validTo: detail.validTo };
      },
      (registryId) => permitRegistries.has(registryId),
      documentPeriod,
    );
  }, [knownSlice, registryTargets, lookupEntriesByRegistryId, unlistedDetailsByRegistryId, documentPeriod]);

  // ✎ UAT 08.11 (Water Report): rows with a lost reference and closed months — into the shared store, from which
  // Issues (item and explanation) and the save-status row read. The same slice as in the grid (`rowAttention.ts`).
  // ✎ F13-p210: validation warnings (a permit does not cover months with only computed values) — on the row itself,
  // from the validation result that Issues already reads (`DocumentPage` → `publishRowFindings`).
  const rowFindings = useRowFindings();
  const rowWarnings = useMemo(
    () => (knownSlice === undefined ? new Map<string, string>() : rowWarningsOf(knownSlice, tableDefId, rowFindings)),
    [knownSlice, tableDefId, rowFindings],
  );

  // ✎ 12.11 (person): the month of each monthly column — Issues names the closed months of the row by name.
  const columnMonths = useMonthColumnMonths(documentId, sheetDefId, periodKey, tableDefId, sheetCopyId);

  // ✎ B51 (3): registry entry name — for the name of a row without a label (dynamic table: "Type of equipment").
  const lookupLabel = useCallback(
    (registryId: number, id: number): string | undefined => {
      // By an index: this is asked for every row (sorting by a list column, names of closed rows), and a registry may have 50,000 entries.
      const listed = entryIndexOf(lookupEntriesByRegistryId.get(registryId))?.get(id);
      if (listed !== undefined) return listed.display || listed.code;
      const detail = unlistedDetailsByRegistryId.get(registryId)?.get(id);

      return detail === undefined ? undefined : localized(detail.displayL10n) || detail.code;
    },
    [lookupEntriesByRegistryId, unlistedDetailsByRegistryId],
  );

  useEffect(() => {
    if (known === undefined) return undefined;
    const attention = tableAttentionOf(known.slice, rowLookupProblems, rowWarnings, tableDefId, columnMonths, lookupLabel, documentPeriod);
    // A long table: a list of closed rows would be a list of the rows scrolled to - the one sentence about its columns instead.
    publishTableAttention(tableInstanceId, longTable ? { ...attention, lockedRows: [], lostTotal: known.total, lostUnread: known.unread === true } : attention);

    return () => publishTableAttention(tableInstanceId, null);
  }, [known, longTable, tableInstanceId, rowLookupProblems, rowWarnings, tableDefId, columnMonths, lookupLabel, documentPeriod]);

  /*
   * ⚠ `X-13`: registries that are STILL IN FLIGHT. The editor of such a column shows
   * "loading", not an empty list: an empty list is read by the operator as
   * "the registry was not filled" (comment above `lookupError` below).
   */
  const lookupPending = useMemo(() => {
    const pendingIds = new Set<number>();
    if (registriesList.isPending) {
      for (const id of lookupRegistryDefIds) pendingIds.add(id);
    }

    lookupRegistryCodes.forEach(({ id }, index) => {
      if (lookupEntriesQueries.isPending[index] === true) pendingIds.add(id);
    });

    return pendingIds;
  }, [lookupRegistryDefIds, lookupRegistryCodes, lookupEntriesQueries.isPending, registriesList.isPending]);

  /*
   * ⛔ `R-01`: units — for `Unit` columns. Before, a unit cell was
   * a text field into which `kg` could be typed but not saved: the server expects
   * an identifier. The request is the same as on the other screens (`['units']`), so
   * the cache is shared, and only where a `Unit` column really exists.
   */
  const hasUnitColumns = (data?.columns ?? []).some((column) => column.dataType === 'Unit');
  const units = useQuery({
    queryKey: queryKeys.units.all(),
    queryFn: () => apiFetch<UnitRef[]>('/api/v1/units'),
    enabled: hasUnitColumns,
    staleTime: 60 * 60 * 1000,
  });
  /** What list cells are copied and pasted by: their names, never the internal numbers. */
  const listNames = useMemo<ListNames>(
    () => ({ entries: lookupEntriesByRegistryId, units: units.data, unlisted: unlistedLabelsByRegistryId }),
    [lookupEntriesByRegistryId, units.data, unlistedLabelsByRegistryId],
  );


  /*
   * ⛔ A registry refusal is NOT the same as "registry still in flight" nor the same as
   * "column configured without a registry". The comment below (`gridColumns`) says
   * the right thing: the editor degrades to an empty list rather than crashing — and that
   * stays. But the third case — the server REFUSED — fell into the same
   * branch silently, and it is the one that costs the most.
   *
   * ⚠ Why it costs more than the rest of this class: this is the only place seen daily by the
   * OPERATOR, not the administrator. An empty list in a `Lookup` cell he reads
   * as "the registry was not filled" — and either stops filling and writes a
   * false complaint to the configurator, or (the cell having degraded to text)
   * types the value by hand, and a row that is not in the registry goes into the document.
   *
   * ⚠ A banner, not a toast: a toast disappears in a few seconds, while filling a sheet takes
   * hours. The cells stay operable — a registry refusal is
   * no reason to take the rest of the table from the operator.
   */
  const lookupError =
    registriesList.error ?? lookupEntriesQueries.error;

  const refetchLookups = (): void => {
    void registriesList.refetch();
    lookupEntriesQueries.refetch.forEach((refetch) => void refetch());
  };

  /**
   * Column totals — `UI-08`.
   *
   * ⛔ Also depends on `pending`: the sum must match what is VISIBLE, and
   * an unsaved edit is visible at once. `pending` changes on every
   * edit anyway (`flags` above depends on it), so this adds no extra
   * redraw — which is why the total does not live in a separate
   * state with its own update.
   *
   * ⚠ It also depends on `data`, and after `CL-01…03` `data` is not
   * re-requested on save — i.e. the render counter on `PATCH` does not
   * move this line.
   */
  // ⛔ `P2`: totals are computed from the DEFERRED `data` — the first grid paint (the first
  // visible cell) does not wait for the sum of 232 columns; the totals row is filled in
  // by the next render, before the first scroll.
  // ✎ integ-table-filter-sort Q1: the totals row covers ALL table rows (document values), not only the shown ones.
  const totalsData = useDeferredValue(baseView);
  // ✎ Paging: local sums are exact only over the whole table. Until every row is here the totals are the server's (own request after
  // the first screen, own edits added on top); ⛔ a sum of the loaded pages is never shown - a wrong number, not a partial one.
  // ✎ A filtered long table: the totals of ITS data rows, which the caption says (`totalsCaption`) — never the whole table's without a word.
  const filteredView = serverQuery.view !== null && (serverQuery.view.query.filters.length > 0 || serverQuery.view.manualToken !== null) ? serverQuery.view : null;
  const serverTotals = usePagedTotals(documentId, tableInstanceId, periodKey, paged.frame.data, hidden, filteredView);
  const totalsStatus = serverTotals === null ? 'local' : paged.complete && filteredView === null ? 'local' : serverTotals.status;
  // ✎ fx-total-ordinary-rows: the local sum goes in slices, so a long table does not hold the page; until its first one is ready the
  // server's totals stay (the last page has just come), never an empty line in between.
  const localTotals = useColumnTotals(totalsStatus === 'local' ? totalsData : undefined, { pending, overrides });
  const totals = useMemo<ReadonlyMap<string, ColumnTotal>>(() => {
    if (totalsStatus === 'local' && (localTotals.size > 0 || filteredView !== null || serverTotals?.status !== 'ready')) return localTotals;

    const loaded = filteredView === null ? fullSlice : paged.view;
    return (serverTotals?.status === 'ready' && loaded !== undefined ? serverTotals.view?.(loaded, pending, overrides) : undefined) ?? new Map();
  }, [totalsStatus, serverTotals, localTotals, filteredView, fullSlice, paged.view, pending, overrides]);

  // E06: sums by the units of the rows are named also where no column holds a unit; the same request as above. A long table: its rows may not be
  // here yet, the totals know it.
  const rowUnits = useMemo(() => baseView?.rows.some((row) => row.unitId != null) === true, [baseView]);
  const totalUnits = useMemo(() => [...totals.values()].some((total) => total.units !== undefined || total.unit !== undefined), [totals]);
  useQuery({
    queryKey: queryKeys.units.all(),
    queryFn: () => apiFetch<UnitRef[]>('/api/v1/units'),
    enabled: rowUnits || totalUnits,
    staleTime: 60 * 60 * 1000,
  });
  // The unit of a whole column needs no list: its symbol came with the table. With the list here, two units with one symbol are told apart.
  const unitName = useCallback(
    (unitId: number) =>
      (units.data === undefined ? baseView?.columns.find((column) => column.unitId === unitId)?.unitSymbol : null) ?? unitCellDisplay(unitId, units.data),
    [baseView, units.data],
  );

  // ⛔ `P2`: columns do NOT depend on the totals map directly. It is needed only by the totals cell
  // tooltip, and a new map (deferred computation, every edit) would rebuild
  // 232 column definitions and make RevoGrid process them again. We read the tooltip at the moment of
  // drawing from a `ref`; the totals cell itself is redrawn with a `pinnedTotals` change.
  // ✎ integ-table-filter-sort: a header click sorts, with Shift — adds the next level (slice columns only).
  const headerShift = useRef(false);
  const onHeaderSort = useCallback(
    (event: { detail?: { prop?: unknown } }) => {
      const prop = event.detail?.prop;
      if (typeof prop !== 'string' || fullSlice?.columns.some((column) => column.code === prop) !== true) return;
      changeQuery({ ...tableQuery, sort: nextSort(tableQuery.sort, prop, headerShift.current) });
    },
    [fullSlice, tableQuery, changeQuery],
  );
  const focusGrid = useCallback(() => {
    document.activeElement?.closest('[data-grid-toolbar], [data-tq-rows]')?.parentElement?.querySelector<HTMLElement>('revo-grid')?.focus();
  }, []);
  // Shown rows that no longer match the conditions after edits (only with active filters): the row mark and the
  // "Refresh" indicator. ✎ fx-table-filter-row-hatch: from `pending` itself, not a deferred copy — the mark lands in the
  // same render as the edit (the columns rebuild for `flags` anyway), and an unchanged set keeps its identity.
  const deferredPending = useDeferredValue(pending);
  // ✎ Paging: a long table — the rows of the server's view, kept per view whatever pages are loaded (`useServerQuery`).
  const { mark: markStaleRows } = serverQuery;
  useEffect(() => {
    if (paged.view !== undefined) markStaleRows(paged.view, { ...queryContextRef.current, pending: deferredPending });
  }, [paged.view, deferredPending, markStaleRows]);
  const staleRowsRef = useRef<ReadonlySet<string>>(NoStaleRows);
  const staleRows = useMemo(
    () => {
      if (longTable) return serverQuery.staleRows;
      // While a new query is worked out the shown rows are those of the previous one: nothing is «no longer matching».
      if (baseView === undefined || tableQuery.filters.length === 0 || view === undefined || queryEngine === null || queryView.busy) return NoStaleRows;
      // Just worked out with these very values.
      if (queryView.basis?.base === baseView && queryView.basis.context.pending === pending && queryView.basis.context.overrides === overrides) return NoStaleRows;

      return queryEngine.sameOrNext(
        staleRowsRef.current,
        queryEngine.nonMatchingKeys(baseView, view.rows.map((row) => row.rowKey), tableQuery, { ...queryContextRef.current, pending, overrides }),
      );
    },
    [longTable, serverQuery.staleRows, baseView, view, tableQuery, pending, overrides, queryEngine, queryView.busy, queryView.basis],
  );
  staleRowsRef.current = staleRows;
  const staleCount = staleRows.size;
  const staleRowsDescriptionId = `ecr-row-stale-${String(tableInstanceId)}`;
  const shownSum = useMemo(
    () =>
      view === undefined || queryView.result === null || queryView.busy
        ? null
        : { view, query: tableQuery, result: queryView.result, totals: longTable ? totals : null, overlay: { pending: deferredPending, overrides }, unitName },
    [unitName, longTable, totals, view, queryView.result, queryView.busy, tableQuery, deferredPending, overrides],
  );
  queryContextRef.current = {
    pending,
    overrides,
    // ✎ integ-table-filter-sort (review #1415): text sorts by the reader's UI alphabet (en / ru / kz).
    locale: language(),
    labelOf: (column, value) =>
      // ⛔ Never the identifier: as the cell shows it - the name, «…» while it is on its way, or that it is not available.
      column.dataType === 'Unit'
        ? unitCellDisplay(value, units.data)
        : column.lookupRegistryDefId === null
          ? value
          : (lookupLabel(column.lookupRegistryDefId, Number(value)) ?? unlistedLabelsByRegistryId.get(column.lookupRegistryDefId)?.get(Number(value)) ?? NameOnItsWay),
  };
  const totalsRef = useRef(totals);
  totalsRef.current = totals;
  const totalsNote = totalsStatus === 'loading' ? t('grid.totalsLoading') : totalsStatus === 'unavailable' ? t('grid.totalsUnavailable') : null;
  const filteredCount = filteredView === null ? null : t('grid.query.count', { shown: filteredView.result.matched, total: filteredView.result.total });
  const totalsCaption = totalsNote ?? (filteredCount === null ? t('grid.totalsRowLabel') : `${t('grid.totalsRowLabel')} · ${filteredCount}`);
  const totalsNoteRef = useRef(totalsNote);
  totalsNoteRef.current = totalsNote ?? filteredCount;
  const totalsView = useMemo<TotalsView>(
    () => ({ get: (code) => totalsRef.current.get(code), note: () => totalsNoteRef.current }),
    [],
  );

  // ✎ D-441: the column of month k of a `MonthsInColumns` table is marked with the sheet state for period k.
  const monthStatus = useMonthColumnStatuses(documentId, sheetDefId, periodKey, tableDefId, sheetCopyId);

  // ✎ D-6: the decision target over a month (published by the actions row): the target column is highlighted, the state mark of an available month is a button.
  const decisionView = useDecisionView(documentId, sheetDefId);
  const monthDecision = useMemo<MonthDecision | undefined>(
    () =>
      sheetDefId === undefined || decisionView.eligible.size === 0
        ? decisionView.targets.Submitted === null && decisionView.targets.Approved === null
          ? undefined
          : { view: decisionView, periodOf: columnMonths, choose: () => undefined }
        : {
            view: decisionView,
            periodOf: columnMonths,
            choose: (month, kind) => chooseMarkedMonth(documentId, sheetDefId, month, kind),
          },
    [decisionView, columnMonths, documentId, sheetDefId],
  );

  const shownOverrides = useMemo(() => {
    if (rejections.size === 0 && pending.size === 0) return overrides;

    const merged = new Map(overrides);
    // ⛔ X2-02: an unsaved edit is NEWER than the confirmed basis: the basis is set
    // only on confirming a single edit/drag, while paste and Undo/Redo
    // write to the store bypassing it. `if (!merged.has(key))` stood here, and after
    // "confirmed 5 → pasted 7" the screen showed 5 although 7 would go (column totals
    // — `gridTotals` — already preferred the edit, so the screen and the total diverged).
    for (const edit of pending.values()) {
      const key = cellKey(edit.rowKey, edit.columnCode);
      merged.set(key, edit.isEmpty || edit.value === null ? '' : edit.value);
    }
    for (const rejection of rejections.values()) {
      const key = cellKey(rejection.edit.rowKey, rejection.edit.columnCode);
      if (!merged.has(key)) merged.set(key, rejection.edit.value);
    }

    return merged;
  }, [overrides, rejections, pending]);

  // ⛔ PSS-18: the row model comes from a per-row cache (`gridRowModels.ts`): editing one cell rebuilds only its
  // row, not the 30,000 cells of a 500×60 table on every keypress.
  const [rowsCache] = useState(() => createGridRowsCache());
  const rows = useMemo(
    () => (data === undefined ? [] : rowsCache(data, shownOverrides)),
    [data, shownOverrides],
  );

  /*
   * ✎ DOCUX L2: "a value is needed here" — template `isRequired` columns, methodology inputs from the save response
   * (`ECR-CALC-0437`) and "Missing input" from the calculation issues list — from CURRENT values (`needsInput.ts`). The issues
   * list is read from the page cache (the same key), without its own grid request (`enabled: false`).
   */
  const issuesMonth = useQuery({
    queryKey: calculationIssuesKey(documentId, periodKey, sheetCopyId),
    queryFn: () => getCalculationIssues(documentId, periodKey, sheetCopyId),
    enabled: false,
  });
  const issuesYear = useQuery({
    queryKey: calculationIssuesYearKey(documentId, periodKey, sheetCopyId),
    queryFn: () => getCalculationIssues(documentId, periodKey, sheetCopyId, true),
    enabled: false,
  });
  // ✎ Contract doc-ux-server: the server list over all table rows — read by `SheetTables` (the same key), here — the cache.
  const requiredServer = useQuery({
    queryKey: requiredInputsKey(documentId, tableInstanceId),
    queryFn: () => getRequiredInputs(documentId, tableInstanceId),
    enabled: false,
  });
  const needsSources = useMemo<NeedsInputSources | null>(() => {
    if (data === undefined || readOnly) return null;
    const byCode = new Map(data.columns.map((column) => [column.code, column]));
    const ownCopy = (issue: { readonly sheetCopyId?: number | null }): boolean => (issue.sheetCopyId ?? null) === sheetCopyId;

    return {
      columns: data.columns,
      rows: data.rows,
      shown: rows,
      blocked: requiredInputBlocked,
      warnings: requiredInputWarnings,
      issues: [...(issuesMonth.data?.items ?? []), ...(issuesYear.data?.items ?? [])].filter(ownCopy),
      server: Array.isArray(requiredServer.data?.cells) ? requiredServer.data.cells : [],
      lockedColumns: new Set(monthStatus.keys()),
      editable: (rowKey, code) => {
        const column = byCode.get(code);
        if (column === undefined || !decide(data, rowKey, column).editable) return false;
        const state = cellStateOf(data, rowKey, column, flags, readOnly);
        return state !== 'calculated' && state !== 'readOnly';
      },
    };
  }, [data, readOnly, rows, requiredInputBlocked, requiredInputWarnings, issuesMonth.data, issuesYear.data, requiredServer.data, sheetCopyId, flags, monthStatus]);
  const needsCells = useMemo<readonly NeedsInputCell[]>(() => (needsSources === null ? [] : needsInputCells(needsSources)), [needsSources]);
  // ✎ integ-missing-inputs-optional: a neutral "Required" hint (info) - separate from requirements: not counted, does not block.
  const needsInfo = useMemo(() => (needsSources === null ? new Map<string, string>() : needsInputInfoMap(needsInputInfoCells(needsSources))), [needsSources]);
  // ✎ DOCUX L9: 2 px frame — after a submit attempt (all empty required) and on cells because of which the save was rejected.
  const emphasized = useNeedsInputEmphasis();
  const rejectedKeys = useMemo(
    () => new Set(requiredInputBlocked.map((cell) => cellKey(cell.rowKey, cell.columnCode))),
    [requiredInputBlocked],
  );
  const needsMaps = useMemo(() => {
    const keys = needsCells.map((cell) => cellKey(cell.rowKey, cell.columnCode));
    return { ...needsInputMaps(needsCells), info: needsInfo, strong: new Set(keys.filter((key) => emphasized || rejectedKeys.has(key))) };
  }, [needsCells, needsInfo, emphasized, rejectedKeys]);
  // ✎ DOCUX L7/L9 (instead of banner #24 "Cannot save: N required column(s) missing"): the messages row — "Not saved: N
  // required cells empty · Go to next (F8)"; removed as soon as these cells are filled.
  const blockedLive = needsCells.filter((cell) => rejectedKeys.has(cellKey(cell.rowKey, cell.columnCode))).length;
  const blockedHosted = useNoticeHost(
    `required-blocked:${String(tableInstanceId)}:${String(periodKey)}`,
    blockedLive === 0
      ? null
      : {
          priority: 4,
          render: () => (
            <NoticeRow
              tone="error"
              text={t('document.notices.notSavedRequired', { count: blockedLive })}
              testId="notice-required-blocked"
              actions={[{ label: t('document.notices.goToNext'), keys: 'F8', run: () => void stepNeedsInput(1), testId: 'notice-required-next' }]}
            />
          ),
        },
  );
  const needsByColumn = useMemo(() => needsInputByColumn(needsCells), [needsCells]);
  const labeledForNeeds = data !== undefined && hasRowLabels(data);
  useEffect(() => {
    publishNeedsInput({
      tableInstanceId,
      tableDefId,
      periodKey,
      order: tableInstanceId,
      labelOffset: labeledForNeeds ? 1 : 0,
      // ✎ DOCUX L9: the column month — so that "Submit: April" counts only its own empty cells.
      cells: needsCells.map((cell) => ({ ...cell, ownerPeriodKey: columnMonths.get(cell.columnCode)?.periodKey ?? (ownMonth ? periodKey : null) })),
    });
  }, [needsCells, tableInstanceId, tableDefId, periodKey, labeledForNeeds, columnMonths, ownMonth]);
  useEffect(() => () => clearNeedsInput(tableInstanceId, periodKey), [tableInstanceId, periodKey]);
  useEffect(() => installNeedsInputKeys(), []);
  const needsHeader = useMemo(
    () => ({
      counts: needsByColumn,
      goTo: (columnCode: string) => {
        const first = needsCells.find((cell) => cell.columnCode === columnCode);
        if (first !== undefined) requestCellNavigation({ tableDefId, tableInstanceId, rowKey: first.rowKey, columnCode });
      },
    }),
    [needsByColumn, needsCells, tableDefId, tableInstanceId],
  );

  // ✎ D-603: PI hint texts — a lazy module, only for a slice with bindings (grid chunk budget).
  const piText = usePiText(data?.sourceCells);

  // Only with active FILTERS: "k of n" is not needed when only sorting is applied.
  const groupCounts = useMemo(
    () => (tableQuery.filters.length === 0 || queryView.result === null ? undefined : queryView.result.groups),
    [tableQuery.filters.length, queryView.result],
  );
  const sortDirs = useMemo(
    () => new Map((serverQuery.failed ? [] : tableQuery.sort).map((item) => [item.col, item.dir === 'asc' ? ('ascending' as const) : ('descending' as const)])),
    [serverQuery.failed, tableQuery.sort],
  );
  const markStale = staleRows.size > 0 ? queryEngine?.withStaleRowMark : undefined;
  const marksKey = sheetCode === undefined || tableCode === undefined ? null : waitingTableKey(sheetCode, tableCode, sheetCopyId ?? null);
  const waitingCells = useWaitingCells(marksKey);
  const emptyYearCells = useEmptyYearCells(marksKey);
  const periodName = usePeriodName();
  const changedSince = useSinceSubmissionCells(tableCode);
  const plainColumns = useMemo(
    () =>
      data === undefined
        ? []
        : gridColumns(
            data,
            readOnly,
            flags,
            widths,
            needsMaps,
            saveErrorByCell,
            lookupEntriesByRegistryId,
            totalsView,
            lookupPending,
            units.data ?? null,
            navigatedCell,
            outOfWindow,
            unlistedLabelsByRegistryId,
            monthStatus,
            rowLookupProblems,
            rowWarnings,
            tableDefId,
            monthDecision,
            needsHeader,
            piText,
            sortDirs,
            groupCounts ?? NoGroupCounts,
            changedSince,
            waitingCells,
            emptyYearCells,
            periodName,
            textScale,
          ),
    [
      data,
      readOnly,
      flags,
      widths,
      needsMaps,
      needsHeader,
      saveErrorByCell,
      lookupEntriesByRegistryId,
      totalsView,
      lookupPending,
      units.data,
      navigatedCell,
      outOfWindow,
      unlistedLabelsByRegistryId,
      monthStatus,
      rowLookupProblems,
      rowWarnings,
      tableDefId,
      monthDecision,
      piText,
      sortDirs,
      groupCounts,
      waitingCells,
      emptyYearCells,
      changedSince,
      periodName,
      textScale,
    ],
  );
  const columns = useMemo(
    () => markStale?.(plainColumns, staleRows, staleRowsDescriptionId, rowKeyOf) ?? plainColumns,
    [plainColumns, markStale, staleRows, staleRowsDescriptionId],
  );

  // Group headers (up to 3 levels): the grid gets the `ColumnData` tree; the formula and status panels
  // stay on the flat `columns`. Without groups — the same array, a one-row header.
  // ✎ Freezing: the default rule depends on column TYPES and template widths, not on user widths
  // (dragging a border must not flip the freezing); the user's choice overrides the default.
  const frozenDefault = useMemo(
    () =>
      data === undefined
        ? 0
        : defaultFrozenCount(
            hasRowLabels(data),
            frozenProbesOf(data.columns, data.headerGroups, (column) => columnWidth(undefined, column.widthPx)),
            RowLabelColumnWidth,
          ),
    [data],
  );
  const frozenCount = resolveFrozenCount(frozenOverride, frozenDefault, columns.length);
  // ⛔ How many columns are frozen is read by the grid event listeners (set once in `gridContainerRef`):
  // the index in a RevoGrid event is counted from its own viewport (`selection.ts: globalColumnOf`).
  const pinnedStartRef = useRef(0);
  pinnedStartRef.current = frozenCount;
  // ✎ (j) permit changes mid-month: the permit history (only tables with a permit column ask for it) marks the permit
  // cell of a row with history and the month cells shared by two permits (`useGridPermitMarks`).
  const hasPermitColumn = useMemo(() => {
    const permitRegistries = new Set(
      registryTargets.filter((registry) => isPermitTarget(registry)).map((registry) => registry.id),
    );

    return (data?.columns ?? []).some(
      (column) => column.dataType === 'Lookup' && column.lookupRegistryDefId !== null && permitRegistries.has(column.lookupRegistryDefId),
    );
  }, [data?.columns, registryTargets]);
  const permitHistory = usePermitHistory(documentId, periodKey, hasPermitColumn && tableDefId !== undefined);
  const { marks: permitMarks, ready: permitMarksReady } = usePermitGridMarks(permitHistory.data, hasPermitColumn ? tableDefId : undefined, sheetCopyId);
  useEffect(() => {
    seenPartsRef.current = permitMarks?.withSeenParts ?? null;
  }, [permitMarks]);
  // ✎ B139 (B75): row locks of this table — one request per document and period (a shared key for all grids).
  const lockTable = useMemo(
    () => (sheetCode === undefined || tableCode === undefined ? null : { sheetCode, tableCode, sheetCopyId }),
    [sheetCode, tableCode, sheetCopyId],
  );
  const rowLocks = useRowLocks(documentId, periodKey, lockTable !== null);
  const tableLocks = useMemo(
    () => (lockTable === null ? [] : (rowLocks.data ?? []).filter((lock) => belongsTo(lock, lockTable))),
    [rowLocks.data, lockTable],
  );
  const locksByRow = useMemo(
    () => (lockTable === null ? new Map<string, never>() : activeLocksByRow(tableLocks, lockTable)),
    [tableLocks, lockTable],
  );
  const frozenColumns = useMemo(() => {
    const frozen = applyFrozenColumns(columns, frozenCount);
    const marked = data === undefined ? frozen : (permitMarks?.mark(frozen, data, rowKeyOf) ?? frozen);

    return withRowLockMarks(marked, locksByRow, rowKeyOf);
  }, [columns, frozenCount, data, permitMarks, locksByRow]);

  /** The cell under the open editor as it was when the editor opened (`seenBasis.ts`). */
  const openedCell = useRef<SeenCell | undefined>(undefined);

  // ✎ (j) j2: Enter/F2/double-click/typing on a month cell shared by two permits opens the split dialog, not the editor.
  // ⛔ Which cells are shared is known later than the cells themselves: an editor asked for before that waits (`useEditAfterMarks`).
  // A failed answer ends the wait: the marks may never come.
  const sharedCellsUnknown =
    tableDefId !== undefined &&
    (hasPermitColumn
      ? !permitMarksReady || (permitHistory.isPending && permitHistory.failureCount === 0)
      : lookupRegistryDefIds.length > 0 && registriesList.isPending && registriesList.failureCount === 0);
  const mayBeShared = useCallback(
    (prop: unknown) => data?.columns.some((column) => column.code === prop && isNumericColumn(column)) === true,
    [data?.columns],
  );
  const onBeforeEditStart = useEditAfterMarks(
    sharedCellsUnknown,
    mayBeShared,
    (start) => {
      // Here and not at the event: an editor that waited for the marks opens later and is compared with what the cell shows then.
      const cell = { rowKey: rowKeyOf(start.model), columnCode: String(start.prop ?? '') };
      openedCell.current =
        data === undefined
          ? undefined
          : seenCellOf(data, cell.rowKey, cell.columnCode, pendingSlice(tableInstanceId, periodKey).get(pendingCellKey(cell)));
      if (tableDefId === undefined) return false;
      const target = permitMarks?.splitTarget(start, { documentId, periodKey, tableInstanceId, tableDefId, sheetCopyId }, rowKeyOf);
      if (target === null || target === undefined) return false;
      requestCellSplit(target);

      return true;
    },
    rowKeyOf,
  );

  const gridColumnData = useMemo(
    () => withHeaderGroups(frozenColumns, data?.headerGroups, data?.columns ?? []),
    [frozenColumns, data?.headerGroups, data?.columns],
  );

  // Changing the freezing rebuilds the viewports, and the grid forgets its cursor. The chosen cells stay the same: they are counted over all columns.
  // ⛔ Dropped here before: the person's choice of frozen columns comes from the server after the table, and what was pasted into the cell clicked
  // meanwhile went into the first cell of the table, or nowhere without a word.
  const lastFrozenCount = useRef(frozenCount);
  useEffect(() => {
    if (lastFrozenCount.current === frozenCount) return;
    lastFrozenCount.current = frozenCount;
    const node = gridContainer.current;
    const chosen = selection.current;
    // The chosen cells stay chosen wherever the person is: the menu of the frozen columns is where the change comes from (fx-copy-after-freeze).
    // The grid keeps one selection per side and draws none across the edge of the frozen columns: a range that the new edge cuts is dropped
    // whole, not shrunk to one cell that would be copied without a word (fx-copy-range-after-freeze).
    if (node === null || chosen === null || (chosen.range.fromColumn < frozenCount && chosen.range.toColumn >= frozenCount)) {
      selection.current = null;
      totalsSelection.current = null;
      publishFocus(tableInstanceId, periodKey, null);
      publishSelection(tableInstanceId, periodKey, null);
      return;
    }
    const { anchor, range } = chosen;
    const kept = { anchor, range };
    selection.current = kept;
    totalsSelection.current = null;
    publishSelection(tableInstanceId, periodKey, range);
    const active = document.activeElement;
    const elsewhere = active !== null && active !== document.body && !node.contains(active);
    // Elsewhere: the page stays where the person is.
    const end = { x: range.toColumn, y: range.toRow };
    void revealGridCell(node, { x: anchor.columnIndex, y: anchor.rowIndex }, frozenCount, false, elsewhere, end).then((revealed) => {
      if (revealed && selection.current === kept) publishFocus(tableInstanceId, periodKey, anchor);
    });
  }, [frozenCount, tableInstanceId, periodKey]);

  // ⚠ `overrides` overrides the slice value only for cells confirmed
  // JUST NOW (`FR-2.16`, `#43`): the server does not know about them yet, and without this layer
  // the confirmed input would vanish from the screen until the first successful save.
  //
  // ⛔ `V-01`: and the REJECTED value also lies on top of the slice. Without it the very first
  // successful patch of another cell rebuilt the rows from the slice, and the cell with a
  // red corner showed the old saved number instead of `abc`, which the server
  // rejected — i.e. the marker explained a value that is not on the screen.
  //
  // ⛔ `G1-04`: and ALL unsaved store values, not only the rejected ones. Before,
  // here stood "only rejected — a rebuild on every edit is expensive", and the screen
  // showed not what would be saved: `source` replaces the RevoGrid model
  // entirely on every `data` change, so after the response to a save of a neighbouring
  // row or a recalculation the cell marked "unsaved" held the old
  // number; paste and Undo (they do not write to the grid model) were invisible until
  // success, and after "busy"/network — altogether; after returning to the sheet
  // unsaved disappeared from the screen. The person saw the old value and typed/pasted
  // a second time. The price is the same one already paid by `flags`/`columns`/`totals`: they
  // are all rebuilt on every `pending` change anyway.
  // ✎ DOCUX L2: `shownOverrides` and `rows` moved up — the "needed value" model reads current values before `columns`.


  /**
   * Pinned totals row — `UI-08`.
   *
   * ⛔ The library's `pinnedBottomSource`, not our own `<div>` under the grid.
   * The grid scrolls horizontally (up to 60 columns), and a row drawn next to it
   * would stay in place while the data moves aside — i.e. it would label
   * the sums with the wrong columns. RevoGrid 4.11 supports bottom pinning
   * (`pinnedBottomSource` in `@revolist/revogrid/dist/types/components.d.ts`),
   * and the row scrolls together with the columns.
   *
   * ⚠ An empty array until the slice exists: the library reads `undefined` as
   * "property not set" and on some paths fails on `.length`.
   */
  // ✎ Paging: a long table keeps its totals row from the first screen - loading or unavailable is said in the caption, the sums are
  // empty (never 0), so nothing moves when they come.
  const pinnedTotals = useMemo<GridTotalsRow[]>(
    () =>
      data === undefined || (totalsStatus === 'local' ? totals.size === 0 : !data.columns.some(showsTotal))
        ? []
        : totalsRows(data, totals, totalsCaption, hasRowLabels(data) ? RowLabelProp : null),
    [data, totals, totalsStatus, totalsCaption],
  );

  /** Lays the buffer out over the rows of `data` from `anchor` and rejects the whole batch if any are forbidden. */
  const pasteInto = useCallback(
    (data: TableSliceDto, text: string, anchor: { readonly rowIndex: number; readonly columnIndex: number }, copied: string) => {
      // The sheet was submitted, or the month closed, while the rows of the paste were being read.
      if (readOnly) {
        showWarning(t('grid.pasteReadOnly'));
        return;
      }

      // ⛔ `anchor.columnIndex` is a grid index (see `dataColumnIndexOf`):
      // on a table with row labels, without this correction the paste landed
      // one column to the right of where the operator actually clicked.
      const dataAnchor = {
        rowIndex: anchor.rowIndex,
        columnIndex: dataColumnIndexOf(anchor.columnIndex, data),
      };

      const apply = (piece: PastePiece): void => {
        const planned = piece.planPastedCells(data, text, dataAnchor, listNames, copied);
        if (planned.rejected.length > 0) {
          setRejected(planned.rejected);
          setRejectedClipped(planned.clipped);
          return;
        }

        // ✎ D-461: formula cells. Deleting where a formula computes anyway, and a new value in a manual cell whose formula
        // no longer allows a manual one — are not sent; new manual values — with one reason per paste.
        const overrideSplit = splitOverrideEdits(data, planned.edits);
        const edits = overrideSplit.kept;
        if (overrideSplit.restoreOnly.length > 0) showWarning(t('grid.formulaOverride.restoreOnly'));
        if (edits.length === 0) return;

        const needing = cellsNeedingConfirmation(data, edits);

        const commit = (): void => {
          // ⚠ The confirmation mark goes BEFORE `saveThroughStore`: it builds
          // the request at once, and the `confirmed` flag is read exactly at that moment.
          markConfirmed(tableInstanceId, periodKey, needing);

          // ⚠ Marks from the previous paste are cleared: otherwise after ten pastes
          // half the table would be marked, and the counter would stop meaning anything.
          setRounded(planned.rounded);
          setRoundedNoticeOpen(planned.rounded.length > 0);

          // ⚠ The whole paste is ONE history step: otherwise one Ctrl+V would eat the whole
          // depth, and Ctrl+Z would roll it back cell by cell.
          history.current.push(withOverrideHistory(data, tableInstanceId, periodKey, {
            label: t('grid.paste', { count: edits.length }),
            // ⚠ `G1-05`: "was" is what the person SAW: unsaved on top of the cache.
            // Otherwise Undo of a paste over an unsaved edit would restore
            // the saved value, not what was on the screen.
            edits: edits.map<CellEdit>((edit) => {
              const held = pendingSlice(tableInstanceId, periodKey).get(pendingCellKey(edit));

              return {
                rowKey: edit.rowKey,
                columnCode: edit.columnCode,
                before: held === undefined ? valueOf(data, edit.rowKey, edit.columnCode) : held.isEmpty ? null : held.value,
                after: edit.value,
              };
            }),
          }));

          touchHistory();
          saveThroughStore(edits);

          // ⛔ F6-03: what did not fit in the table is not pasted — and the person is told so.
          if (planned.clipped.rows > 0 || planned.clipped.columns > 0) {
            showWarning(t('grid.pasteClipped', { rows: planned.clipped.rows, columns: planned.clipped.columns }));
          }
        };

        // ⛔ `FR-2.16`: paste into `AllowWithConfirmation` cells bypassed the dialog of a
        // single edit (`onBeforeEdit` sees only input into a cell).
        // One dialog for the whole batch; "Cancel" — the batch is not applied AT ALL.
        const proceed = (): void => {
          if (needing.length > 0) {
            setBatchConfirm({ count: needing.length, apply: commit });
            return;
          }

          commit();
        };

        // ✎ D-461: the reason for a manual value first (one per paste); "Cancel" — the paste is not applied.
        if (overrideSplit.reasonCells.length > 0) {
          setOverrideRequest({
            count: overrideSplit.reasonCells.length,
            initialReason: '',
            kind: overrideKindOf(data, overrideSplit.reasonCells),
            apply: (reason) => {
              markOverrideReason(tableInstanceId, periodKey, overrideSplit.reasonCells, reason);
              proceed();
            },
          });
          return;
        }

        proceed();
      };

      // Loaded when the grid mounted - the paste runs in this event. Not loaded yet - as soon as it is, into the cell chosen now.
      const ready = pastePiece.now();
      if (ready !== null) apply(ready);
      else {
        void pastePiece.get().then((piece) => {
          if (piece === null) return;
          // The table was closed meanwhile: nothing is pasted unseen (its confirmations could not be shown).
          if (gridContainer.current === null) showWarning(t('grid.pasteNotLoaded'));
          // As the table is by now: it may have become read-only.
          else pasteIntoRef.current(data, text, anchor, copied);
        });
      }
    },
    [readOnly, saveThroughStore, touchHistory, listNames, tableInstanceId, periodKey],
  );
  const pasteIntoRef = useRef(pasteInto);
  pasteIntoRef.current = pasteInto;
  /** Pastes whose rows are being read (the status line says so). */
  const [pastesLoading, setPastesLoading] = useState(0);
  const shownOrder = serverQuery.view?.order ?? null;

  /** Ctrl+V. ✎ Paging: rows under the paste that are not loaded are read first; if they cannot be, the paste is refused with the reason. */
  const onPaste = useCallback(
    (event: React.ClipboardEvent<HTMLDivElement>) => {
      // AN-28/L8-03: a paste from an open editor's field belongs to the field, not the grid.
      if (data === undefined || readOnly || isInCellEditor(event.target)) return;

      const text = event.clipboardData.getData('text/plain');
      if (text.length === 0) return;
      const copied = event.clipboardData.getData(CopiedEntriesType);

      event.preventDefault();

      // ⛔ fx-paste-right-after-enter: an arrow from the last row leads into the total row, and the paste overwrote that last row.
      if (totalsSelection.current !== null) {
        showWarning(t('grid.pasteOnTotals'));
        return;
      }

      // ⛔ Audit 2026-09-16 §10.1: a hard anchor stood here
      // `{ rowIndex: 0, columnIndex: 0 }`. The operator clicked row 50, column
      // "C3", pasted a block from Excel — and the values landed from row 1, column 1,
      // silently overwriting other, already correct data; the paste
      // looked "successful". Now the anchor is the one the person really chose
      // (`selection.ts`), and the table corner remains only as the "nothing
      // selected" state: Ctrl+V right after loading must not fall into nowhere.
      const anchor = selection.current?.anchor ?? TableCornerAnchor;

      const first = anchor.rowIndex;
      // At most this many: a line break inside a quoted cell counts too (the buffer is parsed by `pastePlan`, loaded apart).
      const lines = text.replace(/[\r\n]+$/, '').split(/\r\n|\r|\n/).length;
      const last = Math.min(data.rows.length, first + lines) - 1;
      if (!data.rows.slice(first, last + 1).some((row) => row.rowKey === '')) {
        pasteInto(data, text, anchor, copied);
        return;
      }
      setPastesLoading((count) => count + 1);
      void import('./paging/loadRange')
        .then((module) => module.loadRange(queryClient, documentId, { tableInstanceId, periodKey }, data, shownOrder, first, last))
        // The rows as they are on the screen: the plan refuses the ones not loaded, with the reason.
        .catch(() => data)
        .then((rows) => {
          // The grid may have been left meanwhile: nothing is written into a table nobody sees, and the person is told.
          if (gridContainer.current === null) showWarning(t('grid.pasteTableClosed'));
          else pasteIntoRef.current(rows, text, anchor, copied);
        })
        .finally(() => setPastesLoading((count) => count - 1));
    },
    [data, readOnly, pasteInto, queryClient, documentId, tableInstanceId, periodKey, shownOrder],
  );

  /**
   * Captures an edit into `pending`/history and schedules autosave.
   *
   * ⛔ Shared by two edit sources: the keyboard (`onAfterEdit`, below) and a
   * confirmed `AllowWithConfirmation` cell (`onConfirmEdit`, `#43`).
   * A second copy of this logic would diverge from the first at the first change
   * of the history or debounce rule.
   */
  // AN-39/L8-15: whether the person typed anything in the current editor (see `editorTouched.ts`).
  const editorTouched = useRef<EditorTouched | null>(null);
  const untouchedEditor = (): boolean => editorTouched.current?.isTouched() === false;

  const applyEditedValue = useCallback(
    (signal: { columnCode: string; rowKey: string; raw: string; untouched?: boolean; seen?: SeenCell | undefined }, table?: TableSliceDto): CapturedEdit | null => {
      const data = table ?? view;
      if (data === undefined) return null;

      // ⛔ Paging: the pages were read again while the editor was open (somebody added a row), and this row is not back yet: it is read
      // and the value applied then. Before, the typed value vanished without a word.
      if (table === undefined && signal.rowKey !== '' && signal.untouched !== true && !rowIndexOf(data).has(signal.rowKey)) {
        void loadQueryModule().then((module) =>
          module.applyLate(queryClient, documentId, { tableInstanceId, periodKey }, signal, () => gridContainer.current !== null, (loaded) => {
            applyEditedValueRef.current(signal, loaded);
          }), showApiError);
        return null;
      }

      // ⛔ `G1-02`: returning to the saved value while another value of the cell is in flight —
      // is a new edit, not a cancellation (`captureOverInFlight`).
      const flying = inFlightEdit(tableInstanceId, periodKey, signal);
      const typed = captureEdit(data, signal) ?? captureOverInFlight(data, signal, flying);
      // ⛔ #1473: over a value the person never saw (the table was re-read under the editor) - on the one he did.
      const captured = typed === null ? null : onSeen(data, typed, signal.seen);
      if (typed !== null && captured === null) return null;
      if (typed === null && signal.untouched !== true) void loadQueryModule().then((module) => module.sayColumnGone(data, signal), showApiError);
      // ⚠ `X2-01`: the unsaved value of a cell is what the person currently sees.
      const held = pendingSlice(tableInstanceId, periodKey).get(pendingCellKey(signal));
      if (captured === null) {
        // ⛔ `V-01`: returning the saved value to a cell with an unsaved
        // (including rejected) edit is a cancellation of the edit, not "nothing".
        // ⛔ `X2-01`: and this is a history STEP `{shown → saved}` — without it
        // Ctrl+Z of the previous step saw the saved value instead of its `after` and
        // falsely said "changed after the step".
        if (held !== undefined && revertsToSaved(data, signal)) {
          const step = revertStep(data, signal, held);
          if (step !== null) {
            history.current.push(
              withOverrideHistory(
                data,
                tableInstanceId,
                periodKey,
                {
                  label: t('grid.edit', {
                    column: columnIndexOf(data).get(signal.columnCode)?.header ?? signal.columnCode,
                  }),
                  edits: [step],
                },
                true,
              ),
            );
            touchHistory();
          }

          discardPendingEdit(tableInstanceId, periodKey, signal);
        }

        return null;
      }

      // ⛔ `X2-01`: the step's "was" is what is shown (unsaved on top of the cache), as for
      // paste (`G1-05`); `captureEdit` sees only the cache. Re-entering the same
      // unsaved value does not write a step.
      const step = asShownStep(data, captured.step, held);
      if (step !== null) {
        history.current.push(
          withOverrideHistory(data, tableInstanceId, periodKey, {
            label: t('grid.edit', { column: captured.columnHeader }),
            edits: [step],
          }),
        );

        touchHistory();
      }

      // ⚠ `D14-12`: the edit goes into the DOCUMENT store at once, before
      // any sending. That is why it survives both grid unmounting
      // and sheet switching — the component is no longer the only place where
      // it exists.
      putPendingEdit(tableInstanceId, periodKey, overUnsaved(data, captured.pending, held, flying));

      // ⚠ Every edit RESTARTS the debounce (`B-35`, `#38`): saving happens
      // after 500 ms of quiet AFTER THE LAST edit, not after the first — otherwise
      // a quick series of Tab presses would send a separate request per cell.
      // There is one debouncer per document (`autosave.ts`), and it outlives this grid.
      scheduleAutosave();

      return captured;
    },
    [view, touchHistory, queryClient, documentId, tableInstanceId, periodKey],
  );
  const applyEditedValueRef = useRef(applyEditedValue);
  applyEditedValueRef.current = applyEditedValue;

  const readForRestore = useCallback(
    (first: number, last: number) =>
      data === undefined
        ? Promise.reject(new Error('The table is not open.'))
        : import('./paging/loadRange').then((module) => module.loadRange(queryClient, documentId, { tableInstanceId, periodKey }, data, shownOrder, first, last)),
    [data, queryClient, documentId, tableInstanceId, periodKey, shownOrder],
  );

  /*
   * ✎ D-603: "Bind to PI…" for ONE selected monthly cell without a binding — the `Integration.Manage` right
   * (as in the "PI" tab of the designer). The dialog is a lazy chunk (`GridBindingHost` → `useBindingModal`); after the write
   * the slice is re-read, and the "PI" mark appears on the cell.
   */
  // ⚠ The profile is only from the cache (`enabled: false`): the app shell already reads it; the grid sends no extra `GET /me`.
  const me = useQuery<MeDto>({ queryKey: MeQueryKey, enabled: false }).data;
  const canBindPi = Array.isArray(me?.permissions) && can(me, PiBindPermission);
  // Only who may bind loads what decides whether the selected cell can be bound (grid chunk budget).
  const [bindTarget, setBindTarget] = useState<typeof import('@/features/piBinding/gridBindingTarget') | null>(null);
  useEffect(() => {
    if (canBindPi) void import('@/features/piBinding/gridBindingTarget').then(setBindTarget, () => undefined);
  }, [canBindPi]);
  const [piBindRequest, setPiBindRequest] = useState<GridBindingRequest | null>(null);
  const piBindTarget = useMemo(
    () =>
      !canBindPi || view === undefined || bindTarget === null
        ? null
        : bindTarget.gridBindingTargetOf({
            slice: view,
            tableDefId,
            columnMonths,
            range: styleSelection,
            labelOffset: styleOffset,
            rowLabel: (rowKey) => rowDisplayName(view, rowKey),
          }),
    [canBindPi, bindTarget, view, tableDefId, columnMonths, styleSelection, styleOffset],
  );

  /**
   * Drag with the fill handle — by the same path as paste.
   *
   * ⚠ Cell rules are the same as for manual input (`captureEdit`: right,
   * read-only, type coercion, "nothing changed"); saving is as for
   * paste: ONE history step and ONE batch into the store (`saveThroughStore`,
   * `putPendingEdits`) — a one-by-one loop would bring back the quadratic cost
   * (`D16-02`).
   */
  const applyRangeEdit = useCallback(
    (
      detail: RangeEditDetail,
      confirmed = false,
      // ✎ D-461: formula cells that the batch skips (`splitOverrideEdits`), and whether the values grid did NOT draw
      // (`onBeforeRangeEdit` blocked the range) — then the values are laid over the slice here, as for a confirmed one.
      override: { skip: ReadonlySet<string>; blocked: boolean } | null = null,
      // Rows read for this edit that the grid has not drawn (`paging/loadRange`); not set - the shown ones.
      table: TableSliceDto | undefined = view,
    ) => {
      const data = table;
      if (data === undefined) return;

      const range = captureRange(data, detail, rowKeyOf);

      // ⛔ `G1-02`: as for manual input — returning to the saved value while another
      // value of the cell is in flight goes after it, and does not remove the edit.
      const captured =
        override === null
          ? [...range.captured]
          : range.captured.filter((edit) => !override.skip.has(cellKey(edit.pending.rowKey, edit.pending.columnCode)));
      const reverted: typeof range.reverted = [];
      for (const signal of range.reverted) {
        const over = captureOverInFlight(data, signal, inFlightEdit(tableInstanceId, periodKey, signal));
        if (over === null) reverted.push(signal);
        else captured.push(over);
      }

      if (confirmed || override?.blocked === true) {
        // ⛔ A confirmed drag (`FR-2.16`) was NOT drawn by the grid:
        // `onBeforeRangeEdit` blocked it before the dialog. So the values are laid
        // over the slice here — as for a confirmed single edit
        // (`onConfirmEdit`), — otherwise they would appear only after saving.
        if (confirmed) {
          markConfirmed(
            tableInstanceId,
            periodKey,
            cellsNeedingConfirmation(data, captured.map((edit) => edit.pending)),
          );
        }
        setOverrides((current) => {
          const next = new Map(current);
          for (const edit of captured) {
            next.set(cellKey(edit.pending.rowKey, edit.pending.columnCode), edit.pending.value);
          }

          return next;
        });
      }

      // ⛔ `V-01`: returning to the saved value in a cell with an unsaved
      // edit is a cancellation of that edit, as for manual input.
      // ⛔ `X2-01`: history steps are built BEFORE removing edits and `saveThroughStore`:
      // "was" is what is shown (unsaved on top of the cache), as for paste (`G1-05`), and
      // returning to the saved one is also a step `{shown → saved}`.
      const slice = pendingSlice(tableInstanceId, periodKey);
      const columns = columnIndexOf(data);
      const steps: CellEdit[] = [];
      const stepHeaders: string[] = [];
      for (const edit of captured) {
        const step = asShownStep(data, edit.step, slice.get(pendingCellKey(edit.step)));
        if (step === null) continue;
        steps.push(step);
        stepHeaders.push(edit.columnHeader);
      }
      const capturedSteps = steps.length;
      for (const signal of reverted) {
        const step = revertStep(data, signal, slice.get(pendingCellKey(signal)));
        if (step === null) continue;
        steps.push(step);
        stepHeaders.push(columns.get(signal.columnCode)?.header ?? signal.columnCode);
      }

      // ✎ D-461: the "manual / formula" state of steps — BEFORE removing edits (its "before" reads the unsaved from the store).
      const historySteps = [
        ...withOverrideHistory(data, tableInstanceId, periodKey, { edits: steps.slice(0, capturedSteps) }).edits,
        ...withOverrideHistory(data, tableInstanceId, periodKey, { edits: steps.slice(capturedSteps) }, true).edits,
      ];

      for (const signal of reverted) {
        if (slice.has(pendingCellKey(signal))) discardPendingEdit(tableInstanceId, periodKey, signal);
      }

      if (steps.length > 0) {
        // ⚠ There is no separate catalogue key for drag — the step label is
        // `grid.edit` with the column list (a new key = a seed row).
        history.current.push({
          label: t('grid.edit', { column: [...new Set(stepHeaders)].join(', ') }),
          edits: historySteps,
        });

        touchHistory();
      }

      if (captured.length === 0) return;

      saveThroughStore(captured.map((edit) => edit.pending));
    },
    [view, saveThroughStore, touchHistory, tableInstanceId, periodKey],
  );
  const applyRangeEditRef = useRef(applyRangeEdit);
  applyRangeEditRef.current = applyRangeEdit;

  /**
   * ✎ D-461: "Restore formula" of the toolbar (`RestoreFormulaButton`): one batch and ONE history step per click, as a paste; `table` - rows
   * read for it that the grid has not drawn.
   */
  const mayRestore = useRef(false);
  mayRestore.current = !readOnly;
  const restoreFormula = useCallback((cells: readonly { rowKey: string; columnCode: string }[], table?: TableSliceDto): boolean => {
    // Rows were read meanwhile: nothing is written into a table nobody sees or that was closed.
    if (gridContainer.current === null || !mayRestore.current) return false;
    const detail: RangeEditDetail = {
      data: Object.fromEntries(cells.map((cell, i) => [i, { [cell.columnCode]: null }])),
      models: Object.fromEntries(cells.map((cell, i) => [i, { __rowKey: cell.rowKey }])),
    };
    applyRangeEditRef.current(detail, false, { skip: new Set(), blocked: true }, table);

    return true;
  }, []);

  /**
   * Keyboard edit.
   *
   * ⛔ Without this handler the grid would show the typed value and **not save
   * it**: RevoGrid keeps the edit in its own model and knows neither about our
   * batch-PATCH nor about history. A defect with no sign of failure — the table
   * looks filled in until it is reopened.
   */
  const onAfterEdit = useCallback(
    (event: { detail: unknown }) => {
      if (data === undefined || readOnly) return;

      // ⛔ Drag with the fill handle arrives in the RANGE form
      // (`rangeEdit.ts`) — without `prop`/`val`. Before, it was drawn in the grid and did not
      // reach either the store or the PATCH.
      if (isRangeEdit(event.detail)) {
        applyRangeEdit(event.detail);
        return;
      }

      const detail = event.detail as
        | { prop?: string | number; model?: unknown; val?: unknown }
        | undefined;

      // L8-07: no value chosen (see `onBeforeEdit`) - we apply nothing.
      if (detail !== undefined && 'val' in detail && detail.val === undefined) return;

      const untouched = untouchedEditor();
      editorTouched.current?.reset();

      applyEditedValue({
        columnCode: detail?.prop === undefined ? '' : String(detail.prop),
        rowKey: rowKeyOf(detail?.model),
        raw: String(detail?.val ?? ''),
        untouched,
        seen: openedCell.current,
      });
    },
    [data, readOnly, applyEditedValue, applyRangeEdit],
  );

  /**
   * `beforeedit`: the confirmation gate for `AllowWithConfirmation` (`FR-2.16`,
   * `#43`).
   *
   * ⛔ The value is blocked SYNCHRONOUSLY — `event.preventDefault()` before
   * RevoGrid manages to apply it to the cell (the library's `onCellEdit`
   * reads `defaultPrevented` right after `emit`). Showing the modal and the operator's
   * click are ASYNCHRONOUS, and `beforeedit` is not: the only way to manage to
   * ask for confirmation is not to let the grid apply the value itself, and
   * to apply it ourselves, AFTER the answer, via `applyEditedValue`.
   *
   * ⚠ A cell without a confirmation requirement is not touched by the handler at all: an ordinary
   * edit goes on its own way, `afteredit` fires as usual.
   */
  const onBeforeEdit = useCallback(
    (event: { detail: unknown; preventDefault: () => void }) => {
      if (data === undefined) event.preventDefault();
      if (readOnly) {
        // The sheet was closed while the value was on its way (the keys wait for a field that is drawn late): not drawn, not saved, and it is said.
        event.preventDefault();
        // Opened and left without a change - nothing of the person's was refused.
        const changed = (event.detail as { val?: unknown } | undefined)?.val !== undefined && !untouchedEditor();
        editorTouched.current?.reset();
        if (changed) showWarning(t('grid.editTurnedReadOnly'));
        return;
      }
      if (data === undefined) return;

      const detail = event.detail as
        | { prop?: string | number; model?: unknown; val?: unknown }
        | undefined;

      // AN-39/L8-07 (Q10=A): an editor without `getValue` (list, registry, unit, Bool)
      // on a click-away (`applyOnClose`) returns `val === undefined` — no value chosen.
      // This is not "clear the cell" and not "write the default": the edit is cancelled, the grid
      // does not apply `undefined` to its model.
      if (detail !== undefined && 'val' in detail && detail.val === undefined) {
        event.preventDefault();
        return;
      }

      const columnCode = detail?.prop === undefined ? '' : String(detail.prop);
      const column = data.columns.find((candidate) => candidate.code === columnCode);
      if (column === undefined) return;

      const rowKey = rowKeyOf(detail?.model);
      const seen =
        openedCell.current?.rowKey === rowKey && openedCell.current.columnCode === columnCode
          ? openedCell.current
          : seenCellOf(data, rowKey, columnCode, pendingSlice(tableInstanceId, periodKey).get(pendingCellKey({ rowKey, columnCode })));

      // ✎ D-461: formula cell. Delete where a formula computes anyway — nothing (the grid must not show a blank);
      // a new value in a manual cell whose formula no longer allows a manual one — a refusal with an explanation; a new manual
      // value — only with a reason (dialog). Delete in a manual cell (restoring the formula) goes the usual way.
      const raw = String(detail?.val ?? '');
      // ✎ fx-doc-workflow-ux AC-2 (A-07): non-numeric in a numeric cell does not reach the server — the edit is not applied,
      // the person sees the reason (the cell keeps the saved value), not an eternal "Retry save".
      if (NumericTypes.has(column.dataType)) {
        const problem = numericInputProblem(raw);
        if (problem !== null) {
          event.preventDefault();
          showNumericProblem(problem, column.header);
          return;
        }
      }

      const intent = overrideIntentOf(data, rowKey, columnCode, coerce(raw, column.dataType));
      if (intent === 'noop') {
        event.preventDefault();
        return;
      }

      if (intent === 'restoreOnly') {
        event.preventDefault();
        showWarning(t('grid.formulaOverride.restoreOnly'));
        return;
      }

      if (intent === 'reason') {
        if (captureEdit(data, { columnCode, rowKey, raw, untouched: untouchedEditor() }) === null) return;

        event.preventDefault();
        const confirmHint = confirmationOf(data, rowKey, column);
        setOverrideRequest({
          count: 1,
          initialReason: reasonToEdit(manualCellOf(data, rowKey, columnCode)?.reason ?? ''),
          kind: overrideKindOf(data, [{ rowKey, columnCode }]),
          apply: (reason) => {
            markOverrideReason(tableInstanceId, periodKey, [{ rowKey, columnCode }], reason);

            // The cell is also `AllowWithConfirmation` (`FR-2.16`) — then the usual confirmation.
            if (confirmHint !== null) {
              setConfirmRequest({ rowKey, columnCode, value: detail?.val, hint: confirmHint, seen });
              return;
            }

            const captured = applyEditedValue({ rowKey, columnCode, raw, seen });
            if (captured !== null) {
              setOverrides((current) => new Map(current).set(cellKey(rowKey, columnCode), captured.pending.value));
            }
          },
        });
        return;
      }

      const hint = confirmationOf(data, rowKey, column);
      if (hint === null) return;

      // AN-39/L8-15: an unchanged value (including a shown default) is not an edit (`captureEdit`
      // returns null), so there is no confirmation modal either.
      const typed = captureEdit(data, { columnCode, rowKey, raw, untouched: untouchedEditor() });
      if (typed === null || onSeen(data, typed, seen) === null) return;

      event.preventDefault();
      setConfirmRequest({ rowKey, columnCode, value: detail?.val, hint, seen });
    },
    [data, readOnly, applyEditedValue, tableInstanceId, periodKey],
  );

  /** The operator confirmed an edit outside the access window (`FR-2.16`, `#43`). */
  const onConfirmEdit = useCallback(() => {
    if (confirmRequest === null) return;

    // ⛔ The server rejects an edit of such a cell without the `confirmed` flag
    // (`FR-2.16`); the mark goes BEFORE the capture, because autosave may build
    // the request at any time after it.
    markConfirmed(tableInstanceId, periodKey, [confirmRequest]);

    const captured = applyEditedValue({
      rowKey: confirmRequest.rowKey,
      columnCode: confirmRequest.columnCode,
      raw: String(confirmRequest.value ?? ''),
      seen: confirmRequest.seen,
    });

    // ⚠ The basis is set ONLY if the edit was really captured: a refusal of
    // `applyEditedValue` (the right was taken away between showing the dialog and the click) must not
    // draw a value the server will never receive.
    if (captured !== null) {
      setOverrides((current) => {
        const next = new Map(current);
        next.set(cellKey(confirmRequest.rowKey, confirmRequest.columnCode), captured.pending.value);

        return next;
      });
    }

    setConfirmRequest(null);
  }, [confirmRequest, applyEditedValue, tableInstanceId, periodKey]);

  /**
   * `beforerangeedit`: drag with the fill handle across
   * `AllowWithConfirmation` cells (`FR-2.16`).
   *
   * ⛔ The same technique as `onBeforeEdit`: RevoGrid applies the range
   * (`setRangeData`) right after this event, and the dialog is asynchronous. So
   * the range is blocked SYNCHRONOUSLY (`preventDefault`), and we apply it ourselves
   * after "Continue" (`applyRangeEdit(…, true)`). "Cancel" has nothing to
   * roll back: the value grid never drew it.
   *
   * ⚠ A drag without such cells is not touched by the handler — it goes the usual
   * way `afteredit` → `applyRangeEdit`.
   */
  const onBeforeRangeEdit = useCallback(
    (event: { detail: unknown; preventDefault: () => void }) => {
      if (data === undefined) event.preventDefault();
      if (data === undefined || !isRangeEdit(event.detail)) return;
      if (readOnly) {
        event.preventDefault();
        showWarning(t('grid.editTurnedReadOnly'));
        return;
      }

      const detail = event.detail;
      // Delete over several cells of the total row: they must not even look empty until the next drawing.
      if (Object.values(detail.models).some(isTotalsRow)) {
        event.preventDefault();
        return;
      }
      // ⛔ Paging: a fill or a clear that reaches rows not loaded yet would change the loaded ones and silently skip the rest — refused whole.
      if (Object.keys(detail.data).some((index) => rowKeyOf(detail.models[index]) === '')) {
        event.preventDefault();
        showWarning(t('grid.rowLoading'));
        return;
      }
      const { captured } = captureRange(data, detail, rowKeyOf);

      // ✎ D-461: formula cells in a range (drag, Delete on several cells).
      const split = splitOverrideEdits(
        data,
        captured.map((edit) => edit.pending),
      );
      const skipped = [...split.noop, ...split.restoreOnly];
      const touchesFormulas = skipped.length > 0 || split.reasonCells.length > 0;

      const needing = cellsNeedingConfirmation(data, split.kept);
      if (needing.length === 0 && !touchesFormulas) return;

      event.preventDefault();
      if (split.restoreOnly.length > 0) showWarning(t('grid.formulaOverride.restoreOnly'));

      const override = touchesFormulas
        ? { skip: new Set(skipped.map((edit) => cellKey(edit.rowKey, edit.columnCode))), blocked: true }
        : null;
      const proceed = (): void => {
        if (needing.length > 0) {
          setBatchConfirm({ count: needing.length, apply: () => applyRangeEdit(detail, true, override) });
          return;
        }

        applyRangeEdit(detail, false, override);
      };

      if (split.reasonCells.length > 0) {
        setOverrideRequest({
          count: split.reasonCells.length,
          initialReason: '',
          kind: overrideKindOf(data, split.reasonCells),
          apply: (reason) => {
            markOverrideReason(tableInstanceId, periodKey, split.reasonCells, reason);
            proceed();
          },
        });
        return;
      }

      proceed();
    },
    [data, readOnly, applyRangeEdit, tableInstanceId, periodKey],
  );

  const onConfirmBatch = useCallback(() => {
    const request = batchConfirm;
    setBatchConfirm(null);
    request?.apply();
  }, [batchConfirm]);

  /** The block a copy takes: the selected rows and columns, or the whole table when nothing is selected. */
  const selectedBlock = useCallback((data: TableSliceDto) => {
    // ⛔ `selection.current.range.from/toColumn` are indexes in the grid (see
    // `dataColumnIndexOf`): without the correction Ctrl+C on a table with row labels
    // copied a window shifted by one column, and beyond the selected
    // range could pick up an extra column.
    const range =
      selection.current === null
        ? null
        : clampSelection(
            {
              ...selection.current.range,
              fromColumn: dataColumnIndexOf(selection.current.range.fromColumn, data),
              toColumn: dataColumnIndexOf(selection.current.range.toColumn, data),
            },
            data.rows.length,
            data.columns.length,
          );
    const columns = range === null ? data.columns : data.columns.slice(range.fromColumn, range.toColumn + 1);

    return {
      first: range?.fromRow ?? 0,
      last: range?.toRow ?? data.rows.length - 1,
      columns,
      // ⛔ `cellText`, not `String(...)`: after `e470777a` a decimal arrives
      // as a string at the column scale, and `String()` would put
      // `5.0000000000` instead of `5` into the buffer — into EVERY cell of the sheet the operator
      // then pastes into Excel. The number is the same, the sheet is unreadable. A list column gives the name it shows (`copiedTextOf`).
      textOf: (rows: readonly TableSliceDto['rows'][number][], names: ListNames): string => {
        const texts = columns.map((column) => copiedTextOf(column, names));

        return toClipboard(rows.map((row) => columns.map((column, i) => texts[i]?.(row.cells[column.code]) ?? '')));
      },
    };
  }, []);

  /** ⛔ Paging: rows not loaded yet would be copied as empty cells, totals not counted yet as well; `why` - what is waited for. */
  const copyReach = useCallback((): LoadingPlace | null => {
    if (data === undefined) return null;
    if (totalsSelection.current !== null) return { place: 'totals', why: totalsNote === null ? null : t('grid.copyTotalsLoading') };
    const range = selection.current?.range;
    const rows = range === undefined ? data.rows : data.rows.slice(range.fromRow, range.toRow + 1);
    if (rows.some((row) => row.rowKey === '')) return { place: 'rows', why: t('grid.copyLoading') };

    return { place: 'rows', why: unnamedColumnOf(selectedBlock(data).columns, rows, listNames) === null ? null : t('grid.copyNamesLoading') };
  }, [data, totalsNote, selectedBlock, listNames]);

  /** The selected cells of the total row, as text; `null` - there is no total row. */
  const totalsText = useCallback(
    (chosen: TotalsSelection): string | null => {
      const [first, last] = chosen.rows ?? [0, 0];
      const sums = pinnedTotals.slice(first, last + 1);
      if (data === undefined || sums.length === 0) return null;
      const codes = [...(hasRowLabels(data) ? [RowLabelProp] : []), ...data.columns.map((column) => column.code)];

      return toClipboard(sums.map((row) => codes.slice(chosen.from, chosen.to + 1).map((code) => cellText(row[code]))));
    },
    [data, pinnedTotals],
  );

  /**
   * Ctrl+C: gives the SELECTION in a format Excel accepts.
   *
   * ⛔ Audit 2026-09-16 §10.1: `data.rows.map(...)` stood here — the whole table,
   * regardless of selection. Ctrl+C after selecting two cells put thousands
   * into the buffer, and what was pasted into Excel had nothing in common with what the person
   * had marked.
   *
   * ⚠ The selection is read from the `ref`, not asked from the grid: `getSelectedRange()`
   * of the root element returns a PROMISE, and after this handler finishes
   * `event.clipboardData` no longer accepts writes — waiting here is physically
   * impossible (`selection.ts`).
   *
   * ⚠ Nothing selected - nothing copied (fx-copy-after-freeze): the whole table went to the clipboard of a person who had a cell chosen.
   */
  // T4-08: the buffer text is separate from the event, because a deferred copy (after the commit window)
  // no longer has the event and writes via `navigator.clipboard`.
  const copyText = useCallback((): { readonly text: string; readonly entries: string | null } | null => {
    if (data === undefined) return null;
    // A copy that waited for the keys before it: the selection is another one than when it was pressed.
    if ((copyReach()?.why ?? null) !== null) return null;
    // fx-copy-after-freeze: nothing chosen - nothing copied, never the whole table without a word. Here: every way of copying asks for this text.
    if (selection.current === null && totalsSelection.current === null) return null;

    // The total row: its own numbers, not those of the cell selected in the table before.
    const onTotals = totalsSelection.current === null ? null : totalsText(totalsSelection.current);
    if (onTotals !== null) return { text: onTotals, entries: null };

    const { first, last, columns, textOf } = selectedBlock(data);
    const rows = data.rows.slice(first, last + 1);

    return { text: textOf(rows, listNames), entries: copiedEntries(columns, rows) };
  }, [data, totalsText, copyReach, selectedBlock, listNames]);

  const onCopy = useCallback(
    (event: { readonly clipboardData: Pick<DataTransfer, 'setData'> | null; readonly preventDefault: () => void }) => {
      const copied = copyText();
      if (copied === null || event.clipboardData === null) return;

      event.preventDefault();
      event.clipboardData.setData('text/plain', copied.text);
      if (copied.entries !== null) event.clipboardData.setData(CopiedEntriesType, copied.entries);
    },
    [copyText],
  );

  const applyHistory = useCallback(
    (edits: CellEdit[] | null, table?: TableSliceDto) => {
      // ⛔ F6-04: in read-only mode (submitted, closed period, narrow
      // screen) the step is not written — like the other write paths (`onPaste`, range
      // edits). Otherwise the screen showed an "undone" value in a submitted
      // sheet, and a batch rejected by the server hung "not saved" and blocked leaving.
      const data = table ?? view;
      if (edits === null || data === undefined || readOnly) return;

      const rowsByKey = rowIndexOf(data);
      const columnsByCode = columnIndexOf(data);
      const unsaved = pendingSlice(tableInstanceId, periodKey);

      // ⛔ `G1-05`: Undo/Redo undoes ITS OWN step, not what someone else has written
      // since (a colleague, an import, a recalculation after Recall). Before, the step went
      // blind with a fresh row version and without `before` — the L8-20 guard stayed silent, and
      // the server accepted a write over someone else's value. Now a cell in which
      // there is currently NOT the value the step was to leave there (`edit.before` — for
      // Undo it is its `after`, `UndoStack.undo` swaps them) is not touched,
      // and the person is told how many such cells. The safest option for data was chosen: someone else's
      // value is not silently overwritten; it can be overwritten by ordinary
      // input. "Shown" is the unsaved value from the store if there is one, otherwise the cache.
      // The FIRST change of each cell in application order is checked: a step with
      // two edits of one cell would otherwise run into the intermediate value.
      const decided = new Map<string, boolean>();
      const applicable: CellEdit[] = [];
      for (const edit of edits) {
        const key = cellKey(edit.rowKey, edit.columnCode);
        let ok = decided.get(key);
        if (ok === undefined) {
          const held = unsaved.get(pendingCellKey(edit));
          const shown =
            held === undefined
              ? valueOf(data, edit.rowKey, edit.columnCode, rowsByKey)
              : held.isEmpty
                ? null
                : held.value;
          // ✎ D-461: the step expects the cell to be computed by a FORMULA (`manualBefore === null`) — the number there could have changed
          // through recalculation, and that is not "someone else's edit": the state is compared (no manual value either in the slice or in
          // the unsaved), not the number.
          ok =
            edit.manualBefore === null
              ? (held === undefined
                  ? manualCellOf(data, edit.rowKey, edit.columnCode) === null
                  : held.isEmpty || held.value === null || held.value === undefined)
              : sameColumnValue(columnsByCode.get(edit.columnCode)?.dataType, shown, edit.before);
          decided.set(key, ok);
        }
        if (ok) applicable.push(edit);
      }

      const skipped = [...decided.values()].filter((ok) => !ok).length;
      if (skipped > 0) showWarning(t('grid.undoChangedSince', { count: skipped }));

      touchHistory();

      if (applicable.length === 0) return;

      // ✎ D-461: the "after" state — a manual value with THE SAME reason (a mark before the request: `buildRequest` reads it)
      // or the return of the formula (value `null`, no reason needed).
      for (const edit of applicable) {
        const write = historyWriteOf(edit);
        if (write.reason !== null) markOverrideReason(tableInstanceId, periodKey, [edit], write.reason);
      }

      saveThroughStore(
        applicable.map((edit) => ({
          rowKey: edit.rowKey,
          columnCode: edit.columnCode,
          value: historyWriteOf(edit).value,
          isEmpty: false,
          baseVersion: rowsByKey.get(edit.rowKey)?.rowVersion ?? null,
          shownVersion: data.templateVersionId,
          // ⚠ L8-20: the cache value at the moment of the step — `withKnownVersions` uses it
          // to recognise someone else's edit if the step waits for a retry.
          before: valueOf(data, edit.rowKey, edit.columnCode, rowsByKey),
          // ⛔ X2-03: a text column — compare verbatim (`G1-06`), as in `captureEdit`.
          ...(isTextColumnType(columnsByCode.get(edit.columnCode)?.dataType) ? { text: true } : {}),
        })),
      );
    },
    [view, readOnly, saveThroughStore, touchHistory, tableInstanceId, periodKey],
  );
  const applyHistoryRef = useRef(applyHistory);
  applyHistoryRef.current = applyHistory;
  const historyLoading = useRef(false);

  /**
   * Ctrl+Z / Ctrl+Y. ✎ Paging: rows of the step whose page has left the cache are read first - their value decides whether the step may
   * be applied. They cannot be read: the step goes back where it was, with the reason.
   */
  const stepHistory = useCallback(
    (direction: 'undo' | 'redo') => {
      // ⛔ F6-04: read-only - the step stays in the stack. A step still waiting for its rows - the next one waits too, or they would cross.
      if (readOnly || historyLoading.current) return;
      const edits = history.current[direction]();
      const loaded = view === undefined ? undefined : rowIndexOf(view);
      const missing = loaded === undefined ? [] : (edits ?? []).map((edit) => edit.rowKey).filter((rowKey) => !loaded.has(rowKey));
      if (missing.length === 0) {
        applyHistory(edits);
        return;
      }
      const undoStep = (): void => {
        history.current[direction === 'undo' ? 'redo' : 'undo']();
        touchHistory();
      };
      historyLoading.current = true;
      void loadQueryModule()
        .then(
          (module) =>
            module.stepLate(queryClient, documentId, { tableInstanceId, periodKey }, missing, () => gridContainer.current !== null, (loaded) => applyHistoryRef.current(edits, loaded), undoStep),
          (error: unknown) => {
            undoStep();
            showApiError(error);
          },
        )
        .finally(() => {
          historyLoading.current = false;
        });
    },
    [view, readOnly, applyHistory, touchHistory, queryClient, documentId, tableInstanceId, periodKey],
  );

  /** ✎ fx-doc-workflow-ux AC-2: "Discard" — all unsaved edits return to the saved value. */
  const discardUnsaved = useCallback(() => {
    for (const edit of [...pending.values()]) discardPendingEdit(tableInstanceId, periodKey, edit);
  }, [pending, tableInstanceId, periodKey]);

  // ✎ fx-doc-workflow-ux AC-2 (A-22): input into a read-only cell is not silent — a short explanation (once per cell).
  const readOnlyHinted = useRef<string | null>(null);
  const explainReadOnlyKey = useCallback(
    (event: React.KeyboardEvent<HTMLDivElement>) => {
      if (data === undefined || readOnly || event.key.length !== 1) return;
      if (isInCellEditor(event.target)) return;
      if (event.target instanceof Element && event.target.closest('input,textarea,select,[contenteditable="true"]') !== null) return;

      // The total row: the reason of the cell selected before would be a wrong one.
      if (totalsSelection.current !== null) return;
      const anchor = selection.current?.anchor;
      if (anchor === undefined) return;

      const row = data.rows[anchor.rowIndex];
      const column = data.columns[dataColumnIndexOf(anchor.columnIndex, data)];
      if (row === undefined || column === undefined) return;

      const decision = decide(data, row.rowKey, column);
      const place = `${row.rowKey}:${column.code}`;
      if (decision.editable) {
        readOnlyHinted.current = null;
        return;
      }

      if (readOnlyHinted.current === place) return;
      readOnlyHinted.current = place;
      showWarning(decision.hint);
    },
    [data, readOnly],
  );

  const onKeyDown = useCallback(
    (event: React.KeyboardEvent<HTMLDivElement>) => {
      const modifier = event.ctrlKey || event.metaKey;
      if (!modifier) {
        explainReadOnlyKey(event);
        return;
      }

      const shortcut = gridShortcut(event);

      if (shortcut === 'save') {
        event.preventDefault();
        saveAgain();
        return;
      }

      // AN-28/L8-03: undo/redo in an open editor - over the field text, not over the grid.
      // (Ctrl+S stays: save everything.)
      if (isInCellEditor(event.target)) return;

      if (shortcut === 'undo' || shortcut === 'redo') {
        event.preventDefault();
        stepHistory(shortcut);
      }
    },
    // ⛔ `V-15`: `stepHistory` in the dependencies is MANDATORY. Only
    // `[pending, save]` stood here, and the handler held the step function of the render in which it
    // was created — with the old `data`. Undo/redo save bypassing the store
    // (`pending` does not change), so the handler was not refreshed: Ctrl+Y took
    // a step from the stack but saved with stale row versions or did not save
    // at all (`data === undefined` of the first render) — while the buttons worked.
    [saveAgain, stepHistory, explainReadOnlyKey],
  );

  /**
   * A conflict that still concerns the unsaved (`B-09`).
   *
   * ⚠ A cell the person has already fixed another way (a new edit, a cancellation
   * to the saved) disappears from the panel: there is nothing more to resolve there. No
   * cells — no panel.
   */
  const shownConflict = useMemo<OpenConflict | null>(() => {
    if (openConflict === null) return null;

    const open = openConflict.conflicts.filter(
      (conflict) =>
        conflict.columnCode === '*'
          ? [...pending.values()].some((edit) => edit.rowKey === conflict.rowKey)
          : pending.has(pendingCellKey(conflict)),
    );

    return open.length === 0 ? null : { conflicts: open, more: openConflict.more };
  }, [openConflict, pending]);

  /**
   * "Keep mine": my values of the conflicting rows — once more, with the CURRENT version
   * named by the server (`conflicts[].currentVersion`).
   *
   * ⚠ After the response the slice is re-read: success raised the row version, but
   * the other cells' values of the same row written by someone else were never seen by the cache — without
   * the re-read the grid would show them stale.
   */
  const keepMine = useCallback(async (overTheirs: typeof editsOverTheirs) => {
    if (shownConflict === null) return;

    const { edits, versions } = overTheirs(pending.values(), shownConflict.conflicts);

    setOpenConflict(null);
    await save(edits, versions);
    void slice.refetch();
  }, [shownConflict, pending, save, slice]);

  /**
   * "Discard mine": my values of the conflicting cells are thrown away, the grid
   * shows the current ones.
   *
   * ⚠ ONLY the CONFLICTING cells: other unsaved edits of the same row are
   * not the subject of this decision, and they will go the usual way, with the version
   * brought by the re-read slice.
   */
  const discardMine = useCallback(() => {
    if (shownConflict === null) return;

    for (const conflict of shownConflict.conflicts) {
      if (conflict.columnCode === '*') {
        for (const edit of pending.values()) {
          if (edit.rowKey === conflict.rowKey) discardPendingEdit(tableInstanceId, periodKey, edit);
        }
      } else {
        discardPendingEdit(tableInstanceId, periodKey, conflict);
      }
    }

    setOpenConflict(null);
    // ✎ AC-2 (doc-flow-ui-polish): the conflict refusal set a "not saved" banner; the edit was discarded — the banner is no longer relevant.
    setSaveError(null);
    setSaveErrorReasons([]);
    void slice.refetch();
  }, [shownConflict, pending, tableInstanceId, periodKey, slice]);

  // ⚠ The emptiness rule is in the pure module `emptiness.ts`, not here: it
  // differs for a fixed and a dynamic table (`S-13`), and that is why it must be
  // verified separately from the grid, which is not rendered in jsdom.
  // ⛔ AC-0 22.12: judged by the LOADED slice, not by the filtered view: with a filter that matches nothing a fixed table
  // claimed «no rows for the selected period» and took the filter bar away — the filter could not be cleared, even by a reload.
  const sliceEmpty = useCallback(
    (shownSlice: TableSliceDto) => isSliceEmpty(fullSlice ?? shownSlice, allowsDynamicRows),
    [fullSlice, allowsDynamicRows],
  );
  /** The table has rows, but the filter shows none of them. */
  const noFilterMatch =
    !queryView.busy &&
    tableQuery.filters.length > 0 &&
    queryView.result !== null &&
    queryView.result.total > 0 &&
    (queryView.result.matched === 0 || data?.rows.length === 0);

  /** Whether it is specifically about columns — what is written in the empty state depends on this. */
  const noColumns = isMissingColumns(data);

  // ⛔ Q-30x (Critical): Enter normalization for keyboards without a modern
  // `KeyboardEvent.key` (`keyboardCompat.ts`) — the very cause of Finding 1.
  // A listener on the CONTAINER with `capture: true` fires BEFORE the RevoGrid
  // bubble handler on the editor `<input>`, so it fills in `key` before
  // the library manages to read it and silently do nothing.
  //
  // ⚠ A callback ref, not `useRef` + `useEffect([])`: the container is rendered
  // only in the child function of `AsyncBoundary`, AFTER the slice loads — an effect
  // with empty dependencies would fire once, before the node mounts, and never
  // again. A callback ref instead is called exactly when the node
  // appears or disappears, regardless of conditional rendering.
  //
  // ⛔ Audit §10.1: with the same callback ref we also subscribe to SELECTION events
  // (`selection.ts`). The reason is the same as above: the container exists only after
  // the slice loads, so an effect with empty dependencies would not see it
  // — and `focuscell`/`setrange` must be listened for on the node they
  // bubble up to from the `revo-grid` shadow tree.
  /**
   * Grid row height — `UI-03`.
   *
   * ⛔ A number, not CSS, and this is not a choice: RevoGrid virtualizes the view —
   * it counts how many rows fit and by how many pixels to shift the canvas.
   * A height set by style bypassing `rowSize` would shift what is drawn relative to
   * what the library considers visible: the cell under the cursor would turn out to be
   * not the one the input goes to.
   *
   * ⚠ The value is from the same `--ecr-row-height` variable read by all
   * tables (`tokens.css`), not a separate number: otherwise the document grid
   * would live in its own density, diverging from the rest of the screen on every layout
   * change.
   *
   * ⚠ `theme` stays `compact` REGARDLESS of density, and this is deliberate.
   * The RevoGrid "theme" is a skin (the `Nunito` font, an all-caps header, hardcoded
   * `#000`/`#f8f9fa` in `theme=default`), not density; changing it together with
   * the row height would mean changing the font and header colours — and falling
   * out of the contrast guard built exactly for `[theme=compact]`
   * (`gridCellContrast.test.ts`).
   */
  const rowSize = useRowHeight();

  // T4-02: the `paste` listener on `document` lives in a ref callback that is not
  // recreated on every edit — so it takes the current `onPaste` from a ref.
  const onPasteRef = useRef(onPaste);

  // ✎ integ-fx-grid-freshness AC-4: grid size for Home/End/PageDown (the listener is set once — it reads a ref).
  const keyNavExtent = useRef((): GridExtent | null => null);
  keyNavExtent.current = () => {
    const node = gridContainer.current;
    return data === undefined || node === null
      ? null
      : { rows: data.rows.length, columns: columns.length, pageRows: pageRowsOf(node, rowSize) };
  };

  /** No cell and no total is chosen: there is nothing to copy. */
  const nothingChosen = (): boolean => selection.current === null && totalsSelection.current === null;

  const gridListenersCleanup = useRef<(() => void)[]>([]);
  const gridContainer = useRef<HTMLDivElement | null>(null);
  // ⛔ fx-head-preview-raw-codes with paging: what is typed for a row that is still loading must not land when the row arrives («851» → «51»).
  useLoadingRowGuard(gridContainer, (kind) => {
    if (kind === 'copy' || kind === 'cut') {
      const reach = nothingChosen() ? null : copyReach();
      if (reach === null || copyPiece.now()?.isPutting() === true) return null;
      // ⛔ A cut is refused: it clears the cells right after the copy, and here the person has not seen the values, and the copy may still fail.
      // The total row is never cleared: there a cut is a copy.
      if (kind === 'cut' && reach.place === 'rows') return reach.why === null ? reach : { ...reach, why: t('grid.cutLoading') };

      return {
        ...reach,
        instead: () => {
          const node = gridContainer.current;
          if (node === null || !deferWhileCommitting(node, () => writeDeferredCopyRef.current())) startUnreadCopy();
        },
      };
    }
    const anchor = selection.current?.anchor;
    if (data === undefined || readOnly || totalsSelection.current !== null || anchor === undefined) return null;
    if (kind === 'fill') return { place: 'fill', why: t('grid.fillDownNotHere') };

    return {
      place: `${String(anchor.rowIndex)}:${String(anchor.columnIndex)}`,
      why: data.rows[anchor.rowIndex]?.rowKey === '' ? t('grid.rowLoading') : null,
    };
  }, showWarning);

  // ✎ Paging: the rows in view → the pages to read (prefetch, aborts, LRU - `pageLoader.ts`). ⛔ Nothing here waits: scrolling over
  // rows that are not loaded shows grey placeholders, filled when their page lands.
  const { onViewport } = paged;
  const onViewportScroll = useCallback(
    (event: CustomEvent<{ dimension?: unknown; coordinate?: unknown }>) => {
      if (event.detail.dimension !== 'rgRow' || typeof event.detail.coordinate !== 'number' || rowSize <= 0) return;
      const node = gridContainer.current;
      const visible = node === null ? 1 : pageRowsOf(node, rowSize) + 1;
      const first = Math.max(0, Math.floor(event.detail.coordinate / rowSize));
      const last = first + visible;
      onViewport(first, last);
    },
    [onViewport, rowSize],
  );

  onPasteRef.current = onPaste;

  // ✎ Paging: what a copy waits for (`paging/copyUnread.ts`): the rows of the block, read for it alone, or the totals on their way.
  const [copyWaits, setCopyWaits] = useState<string | null>(null);
  const totalsArrived = useRef<((ready: boolean) => void) | null>(null);
  const queryToken = serverQuery.view?.token;
  const nowRef = useRef({ queryToken, totalsText });
  nowRef.current = { queryToken, totalsText };
  useEffect(() => {
    if (totalsStatus === 'loading') return;
    totalsArrived.current?.(totalsStatus !== 'unavailable');
    totalsArrived.current = null;
  }, [totalsStatus, queryToken]);
  useEffect(() => () => copyPiece.now()?.leaveTable(gridContainer), [documentId, tableInstanceId, periodKey]);
  const startUnreadCopy = (): void => {
    const reach = copyReach();
    if (data === undefined || reach === null || reach.why === null) return;
    const onTotals = totalsSelection.current;
    const { first, last, columns, textOf } = selectedBlock(data);
    const start = (piece: NonNullable<ReturnType<typeof copyPiece.now>>): Promise<void> =>
      piece.copyUnread({
        owner: gridContainer,
        block: JSON.stringify([tableInstanceId, periodKey, queryToken, onTotals ?? [first, last, columns.map((column) => column.code)]]),
        busy: (on) => setCopyWaits(on ? reach.why : null),
        read: (signal) =>
          onTotals !== null
            ? new Promise((resolve, reject) => {
                if (totalsStatus !== 'loading') reject(new Error('No totals now.'));
                totalsArrived.current = (ready) => {
                  // Totals of another set of rows are not those the person was copying.
                  const text = ready && queryToken === nowRef.current.queryToken ? nowRef.current.totalsText(onTotals) : null;
                  if (text === null) reject(new Error('No totals.'));
                  else resolve({ text, rows: 1 });
                };
              })
            : (data.rows.slice(first, last + 1).some((row) => row.rowKey === '')
                ? piece.readRange(queryClient, documentId, { tableInstanceId, periodKey }, data, shownOrder, first, last, signal)
                : Promise.resolve(data.rows.slice(first, last + 1))
              ).then(async (rows) => {
                const names = await piece.namesForCopy(queryClient, columns, rows, lookupRegistryCodes, listNames, accessDocumentId);
                const unnamed = unnamedColumnOf(columns, rows, names);
                if (unnamed !== null) throw new piece.CopyRefused(t('grid.copyNamesMissing', { column: unnamed }));

                return { text: textOf(rows, names), rows: rows.length };
              }),
      });
    const piece = copyPiece.now();
    if (piece !== null) void start(piece);
    else void copyPiece.get().then((loaded) => (loaded === null ? undefined : start(loaded)));
  };

  // T4-08 (copy of L8-16 for Ctrl+C): Ctrl+C right after Enter copied the PREVIOUS selection -
  // focus and selection had not moved yet. In the commit window copying is deferred until its end
  // and writes the text of the NEW selection via `navigator.clipboard` (the event's `clipboardData` is then
  // unavailable). ⚠ Without the `isInCellEditor` check: the commit window is an editor that is
  // CLOSING, and there is nothing to copy from it.
  const copyTextRef = useRef(copyText);
  copyTextRef.current = copyText;
  const writeDeferredCopyRef = useRef((): void => undefined);
  writeDeferredCopyRef.current = (): void => {
    if (nothingChosen()) return;
    if ((copyReach()?.why ?? null) !== null) {
      startUnreadCopy();
      return;
    }
    const copied = copyTextRef.current();
    if (copied !== null) void navigator.clipboard?.writeText(copied.text).catch(() => undefined);
  };
  const onCopyGated = useCallback(
    (event: React.ClipboardEvent<HTMLDivElement>) => {
      const container = gridContainer.current;
      const deferred =
        container !== null && deferWhileCommitting(container, () => writeDeferredCopyRef.current());

      if (deferred) {
        event.preventDefault();
        return;
      }
      // Text chosen in a field (the search of a filter, an open cell) is its own copy, not one of the table.
      if (isTextField(event.target)) return;

      onCopy(event);
    },
    [onCopy],
  );
  const onCopyRef = useRef(onCopy);
  onCopyRef.current = onCopy;
  const gridContainerRef = useCallback(
    (node: HTMLDivElement | null) => {
      for (const cleanup of gridListenersCleanup.current) cleanup();
      gridListenersCleanup.current = [];
      gridContainer.current = node;

      if (node === null) return;

      gridListenersCleanup.current = [
        installEnterKeyCompat(node),
        // A2: F2 opens the editor of the current cell by the same path as Enter.
        installF2Edit(node),
        // ⛔ T3-01: fast input (scanner, macro) must not glue values together —
        // keys after Enter/Tab are queued until the focus move finishes.
        installKeyCommitGate(node, (why) => {
          showWarning(t(why === 'click' ? 'grid.typedBeforeClickLost' : 'grid.typedLate'), `grid.typed.${why}`);
        }),
        // ⛔ fx-paste-right-after-enter: Ctrl+V while the grid is still busy with the keys before it - after them, into the cell they lead to.
        installPasteQueue(
          node,
          (_, getData) =>
            onPasteRef.current({ target: node, clipboardData: { getData }, preventDefault: () => undefined } as unknown as React.ClipboardEvent<HTMLDivElement>),
          (why) => showWarning(t(why === 'nowhere' ? 'grid.pasteNowhere' : why === 'field' ? 'grid.pasteNotHere' : 'grid.pasteTableClosed')),
        ),
        // ⛔ T5-02: Ctrl+C in the commit window, when `copy` flies to `<body>`.
        installCopyDefer(node, () => writeDeferredCopyRef.current()),
        // Group headers: the group label is centred over the visible part of the cell when scrolling.
        attachLater(loadStickyGroupLabels(), (module) => module.attachStickyGroupLabels(node)),
        // Full text of a truncated header, group or cell: delegated listeners on the root, one tooltip.
        // ✎ doc-header-1366-4 (PSS-20 budget): the tooltip is needed only on hover - the module loads separately right after mounting.
        attachLater(import('./afterDrawn'), (module) => module.installAfterDrawn(node)),
        (() => {
          const tracker = trackEditorTouched(node);
          editorTouched.current = tracker;

          // ⛔ F6-02: a typed but not committed value exists only in the field of
          // the open editor — it is not in the store, so `registerUnloadFlush`
          // (which looks at the store) does not know about it, and the beacon has nothing to carry.
          // Closing the tab or F5 lost it silently. The only honest protection is
          // the browser's native prompt, and only when the person really typed something
          // (`editorTouched`): an editor opened without input does not ask.
          // The session is closed (logout, change in another tab) — no prompt, as in
          // `useDocumentPending`: there is nothing left to save.
          const onUnload = (event: BeforeUnloadEvent): void => {
            const typed = hasWaitingKeys(node) || (tracker.isTouched() && node.querySelector('.edit-input-wrapper') !== null);
            if (isSessionClosed() || !typed) return;

            event.preventDefault();
            event.returnValue = '';
          };
          window.addEventListener('beforeunload', onUnload);

          return () => {
            window.removeEventListener('beforeunload', onUnload);
            tracker.dispose();
            if (editorTouched.current === tracker) editorTouched.current = null;
          };
        })(),
        blockNativePaste(node),
        blockNativeCopy(node, (event) => { if (!isTextField(event.target)) onCopyRef.current(event); }),
        blockTypedShortcuts(node),
        // ⛔ T4-02: Ctrl+V after closing the editor, when focus is on `<body>`.
        // Only an armed grid and only with a real selection (without the (0,0) corner).
        installBodyPasteRedirect(
          node,
          (event) => onPasteRef.current(event as unknown as React.ClipboardEvent<HTMLDivElement>),
          () => selection.current !== null,
        ),
        trackSelection(node, (next) => {
          selection.current = next;
          // ✎ UI-23: the status row under the grid reads the selection from the store.
          publishSelection(tableInstanceId, periodKey, next.range);
        }, () => pinnedStartRef.current, (columns) => {
          totalsSelection.current = columns;
          // ⛔ The buttons read the stores: with the cell of before in them «Restore formula», the colours or «Delete row» acted on a row that is
          // no longer selected. Now they are off, with their reason.
          if (columns === null) return;
          publishSelection(tableInstanceId, periodKey, null);
          publishFocus(tableInstanceId, periodKey, null);
        }),

        // ⛔ `UI-08`: focus is published to the STORE, not to component state.
        // State here would cost a rebuild of the whole column description (`gridColumns`,
        // up to 60 closures) on every arrow key; the store wakes exactly
        // `GridFormulaBar` (`focusStore.ts`).
        trackFocusedCell(node, (cell) => {
          publishFocus(tableInstanceId, periodKey, cell);
        }, () => pinnedStartRef.current),
        // ✎ integ-fx-grid-freshness AC-4 (tester A-15): Home/End/Ctrl+Home/Ctrl+End/PageUp/PageDown — within the grid.
        installGridKeyNav(node, {
          extent: () => keyNavExtent.current(),
          pinnedStart: () => pinnedStartRef.current,
          go: (cell) => {
            const range = { fromRow: cell.rowIndex, toRow: cell.rowIndex, fromColumn: cell.columnIndex, toColumn: cell.columnIndex };
            selection.current = { anchor: cell, range };
            totalsSelection.current = null;
            publishSelection(tableInstanceId, periodKey, range);
            void revealGridCell(node, { x: cell.columnIndex, y: cell.rowIndex }, pinnedStartRef.current, false).then((revealed) => {
              if (revealed) publishFocus(tableInstanceId, periodKey, cell);
            });
          },
        }),
      ];
    },
    [tableInstanceId, periodKey],
  );

  // ⛔ integ-fx-grid-freshness AC-3 (tester A-03: "100" saved as "10"): new slice rows do not reach RevoGrid in the middle of typing.
  const gridContainerOf = useCallback(() => gridContainer.current, []);
  const sourceRows = useHeldWhileEditing(rows, gridContainerOf);
  // ⛔ F381: the grid finds the edited cell by its place, so columns read anew under an open editor would put the number into a neighbour.
  const shownColumns = useHeldWhileEditing(gridColumnData, gridContainerOf);
  // The new rows are on the screen (they are held while an editor is open): what stood under the last editor is history.
  useEffect(() => {
    if (!editorOpenIn(gridContainer.current)) openedCell.current = undefined;
  }, [sourceRows]);
  // The calculation chip keeps «previous results shown» until these rows are the new ones.
  useReportDrawnTable({
    documentId, tableInstanceId, periodKey, hidden, readAt: paged.readAt, drawn: sourceRows === rows, failed: slice.error !== null && !slice.isFetching,
  });

  /*
   * ⛔ `FR-5.6`: navigation from a validation remark to a cell. Waits for the SLICE, not
   * just mounting: before it arrives there are neither rows to find the `rowKey`, nor
   * the `revo-grid` itself (it is rendered inside `AsyncBoundary`).
   *
   * ⚠ The row is not in the slice (a deleted dynamic row, a remark of an older
   * validation) — navigation ends with what has already been done: `SheetTables`
   * scrolled to the table. Inventing a "nearest" row is worse than honestly
   * staying on the table.
   */
  const revealing = useRef('');
  useEffect(() => {
    const request = navigateTo ?? replayTarget;
    if (request === null || request.rowKey === null || data === undefined) return;
    // ✎ integ-table-filter-sort: while the lazy filter engine loads the grid shows the UNFILTERED slice — wait for the view.
    if (longTable ? !serverQuery.current : !isEmptyQuery(tableQuery) && (queryEngine === null || queryView.busy)) return;

    const node = gridContainer.current;
    if (node === null) return;

    const labeled = hasRowLabels(data);
    // ✎ Paging: in a server view the place of every row is known, also of one not loaded yet; in the table's order - when it was asked.
    const known = serverOrder === undefined ? (request.position ?? -1) : serverOrder.indexOf(request.rowKey);
    const found = known < 0 ? null : cellCoordinateOf({ ...data, rows: [{ ...(data.rows[known] ?? data.rows[0]), rowKey: request.rowKey } as TableSliceDto['rows'][number]] }, labeled, request.rowKey, request.columnCode);
    const coordinate = found === null ? cellCoordinateOf(data, labeled, request.rowKey, request.columnCode) : { ...found, y: known };
    const done = (): void => {
      completeCellNavigation(request.seq);
      setReplayTarget((current) => (current?.seq === request.seq ? null : current));
    };

    if (coordinate === null) {
      const { rowKey } = request;
      const behindFilter = hiddenByFilter(rowKey);
      setHiddenTarget(behindFilter ? request : null);
      done();
      // The row is on a page not read yet, or gone: the server says which.
      if (!behindFilter) {
        void locateRow(rowKey, longTable && request.position === undefined).then((position) => { if (position !== null) goTo({ ...request, position }); }, showApiError);
      }
      return;
    }
    setHiddenTarget(null);

    // The request stays until the grid is at the cell; rows that come meanwhile run this again: a second jump only if the cell has moved.
    const goal = `${String(request.seq)}:${String(coordinate.x)}:${String(coordinate.y)}`;
    if (revealing.current === goal) return;
    revealing.current = goal;

    const column = data.columns[dataColumnIndexOf(coordinate.x, data)];
    // ✎ Review M4 (4): `FirstRowKey` — the highlight key by the real row navigated to.
    const rowKey = data.rows[coordinate.y]?.rowKey || request.rowKey;
    if (column !== undefined) {
      setNavigated({ key: cellKey(rowKey, column.code), seq: request.seq });
    }

    // F49: the cell gone to is the chosen one, as after a key (`go`): Ctrl+C gave the cells chosen before the jump, or nothing.
    const cell = { rowIndex: coordinate.y, columnIndex: coordinate.x };
    const range = { fromRow: coordinate.y, toRow: coordinate.y, fromColumn: coordinate.x, toColumn: coordinate.x };
    selection.current = { anchor: cell, range };
    totalsSelection.current = null;
    publishSelection(tableInstanceId, periodKey, range);
    void revealGridCell(node, coordinate, pinnedStartRef.current, request.keepPage !== true, request.keepPage === true)
      .then((revealed) => {
        // ⛔ A programmatic `setCellsFocus` does NOT send the `focuscell` DOM event (only the human cursor sends it), so without this
        // the formula bar and inspector (History "This cell", Info) would not see the cell navigated to from
        // a remark or from the sheet log, although the highlight and focus are on it.
        if (revealed) publishFocus(tableInstanceId, periodKey, cell);
      })
      .finally(done);
  }, [navigateTo, replayTarget, data, tableInstanceId, periodKey, tableQuery, queryEngine, queryView.busy, hiddenByFilter, longTable, serverQuery.current, serverOrder, goTo, locateRow]);

  // fx-month-link-selects-month: a month chosen in the strip - its column comes into view; focus, selection and rows stay as they are.
  const monthToShow = useMonthColumnToShow(documentId);
  // ⛔ The wish may be older than the table, its rows or the months of its columns: it counts as done only when a column has been shown.
  const openedOnMonth = useRef(false);
  const shownMonthSeq = useRef(monthToShow?.done === true ? monthToShow.seq : 0);
  useEffect(() => {
    if (monthToShow === null || monthToShow.seq === shownMonthSeq.current || data === undefined || gridContainer.current === null) return;
    const column = data.columns.find((candidate) => columnMonths.get(candidate.code)?.periodKey === monthToShow.periodKey);
    const at = column === undefined ? null : cellCoordinateOf(data, hasRowLabels(data), FirstRowKey, column.code);
    if (at === null) return;
    shownMonthSeq.current = monthToShow.seq;
    openedOnMonth.current = true;
    monthColumnShown(monthToShow.seq);
    void showGridColumn(gridContainer.current, at.x, pinnedStartRef.current);
  }, [monthToShow, data, columnMonths]);

  // F338: the wish above is carried out by the tables that are there; one opened later starts on the month of the page too. Decided once, with
  // its first rows and months: after that only the person moves the table. A jump to a cell, a wish on its way or a chosen cell go first.
  useEffect(() => {
    if (openedOnMonth.current || data === undefined || columnMonths.size === 0 || gridContainer.current === null) return;
    openedOnMonth.current = true;
    const month = chosenMonthOf(documentId);
    if (month === null || navigateTo !== null || selection.current !== null || monthToShow?.done === false) return;
    const column = data.columns.find((candidate) => columnMonths.get(candidate.code)?.periodKey === month);
    const at = column === undefined ? null : cellCoordinateOf(data, hasRowLabels(data), FirstRowKey, column.code);
    if (at !== null) void showGridColumn(gridContainer.current, at.x, pinnedStartRef.current);
  }, [documentId, data, columnMonths, navigateTo, monthToShow]);

  // ⚠ The timer is separate from the navigation: the request finishes right after focus, and
  // cleaning up the navigation effect would extinguish the highlight before it is seen.
  useEffect(() => {
    if (navigated === null) return;

    const timer = setTimeout(() => setNavigated(null), NavigationHighlightMs);

    return () => clearTimeout(timer);
  }, [navigated]);

  // ✎ D-461: the manual cell the ‹ › steps of the «View» menu stand on (`GridViewMenu`); the jump is the one of a remark (`goTo`).
  const manualCursor = useRef<ManualCell | null>(null);

  // ⚠ `FR-14.26`: the spinner on the button — only after 100 ms of the action, not from the first frame.
  const saveLoading = usePendingLoading(isPending);
  const addRowLoading = usePendingLoading(addRow.isPending);
  // ✎ D9: the grant does not allow editing any input cell — "Add row" is disabled with a reason.
  // ✎ AC-5 item 4: narrow window — rare row actions in "⋯" (the button order does not change).
  // ✎ fx-grid-toolbar-gap: with an open inspector/Discussion (1181–1800 px) the work area is ~560 px — row actions go into "⋯" too,
  // and the panel stays ONE row (previously the height of two rows was reserved: an empty ~32 px strip above the hint).
  const narrowMedia = useMediaQuery(NarrowToolbarQuery, false, { getInitialValueInEffect: false }) === true;
  const midWidth = useMediaQuery(PanelNarrowQuery, false, { getInitialValueInEffect: false }) === true;
  const sidePanelOpen = useSidePanelOpen();
  const narrowByWindow = narrowMedia || (midWidth && sidePanelOpen);
  // Longer languages: the window is wide enough, the words are not short enough — measured on the toolbar itself.
  const toolbarRef = useRef<HTMLDivElement>(null);
  const tightToolbar = useToolbarFit(toolbarRef, !narrowByWindow && data !== undefined, language());
  const narrowToolbar = narrowByWindow || tightToolbar;
  const [moreOpened, setMoreOpened] = useState(false);
  const addRowDenial = useMemo(() => (data === undefined ? null : addRowDenialOf(data)), [data]);

  /*
   * ✎ DOCUX L7: grid messages — in the page messages row (one row above the grids) and in full — in the inspector Status
   * tab. A save failure and a conflict stop the next action — `blocking` (always visible in the row) + cell marks.
   * Without a row (grid outside a document page) — the blocks are in place, as before.
   */
  const openStatus = useOpenStatus();
  const tableKey = `${String(tableInstanceId)}:${String(periodKey)}`;
  const saveErrorBlock = saveErrorText !== null ? (
    <Suspense fallback={null}>
      <SaveErrorAlert
        text={saveErrorText}
        data={data}
        splitRefusal={saveError !== null ? splitRefusal : null}
        splitTarget={tableDefId === undefined ? null : { documentId, periodKey, tableInstanceId, tableDefId, sheetCopyId }}
        reasons={saveError !== null ? otherReasons : NoReasons}
        restore={keptRequired.length === 0 ? null : { label: restoreLabel(keptRequired.length), run: restoreRequired }}
      />
    </Suspense>
  ) : null;
  const saveErrorHosted = useNoticeHost(
    `save-error:${tableKey}`,
    saveErrorBlock === null
      ? null
      : {
          priority: 2,
          blocking: true,
          render: () => (
            <NoticeRow
              tone="error"
              text={`${t('grid.saveError')}: ${saveErrorText ?? ''}`}
              testId="notice-save-error"
              actions={[
                ...(keptRequired.length > 0 ? [{ label: restoreLabel(keptRequired.length), run: restoreRequired }] : []),
                ...(pending.size > 0 ? [{ label: t('grid.retrySave', { count: pending.size }), run: saveAgain }] : []),
                ...(pending.size > 0 ? [{ label: t('grid.discardUnsaved', { count: pending.size }), run: discardUnsaved }] : []),
                { label: t('document.notices.details'), run: openStatus },
              ]}
            />
          ),
          renderFull: () => saveErrorBlock,
        },
  );
  const roundedBlock = rounded.length > 0 && roundedNoticeOpen ? (
    <Suspense fallback={null}>
      <RoundedNotice count={rounded.length} onClose={() => setRoundedNoticeOpen(false)} onShow={() => setShowRounded(true)} />
    </Suspense>
  ) : null;
  const roundedHosted = useNoticeHost(
    `rounded:${tableKey}`,
    roundedBlock === null
      ? null
      : {
          priority: 8,
          render: () => (
            <NoticeRow
              tone="info"
              text={t('grid.roundedTitle', { count: rounded.length })}
              testId="notice-rounded"
              actions={[{ label: t('grid.roundedShow'), run: () => setShowRounded(true) }]}
              onDismiss={() => setRoundedNoticeOpen(false)}
            />
          ),
        },
  );
  const conflictBlock = shownConflict !== null && data !== undefined ? (
        // ⛔ "Overwrite silently" is not an option: the person sees their own and the other
        // value side by side, whose edit and when — and decides themselves (`B-09`).
        <Suspense fallback={null}>
        <ConflictPanel
          conflict={shownConflict}
          // ✎ integ-table-filter-sort AC-D: label and "Row N" by the DOCUMENT rows, not the filtered/sorted view —
          // a conflicting row may be hidden, and its number must not change with the sort.
          rowLabel={(rowKey) => {
            const row = (fullSlice ?? data).rows.find((candidate) => candidate.rowKey === rowKey);

            return row === undefined ? rowKey : rowLabelOf(row);
          }}
          rowOrdinal={(rowKey) => {
            const index = (fullSlice ?? data).rows.findIndex((candidate) => candidate.rowKey === rowKey);

            return index < 0 ? null : index + 1;
          }}
          columnHeader={(code) => data.columns.find((column) => column.code === code)?.header ?? code}
          columnOf={(code) => {
            const column = data.columns.find((candidate) => candidate.code === code);

            return column === undefined ? undefined : { column, labelOf: lookupLabel, units: units.data };
          }}
          busy={isPending}
          onKeepMine={(overTheirs) => void keepMine(overTheirs)}
          onDiscardMine={discardMine}
        />
        </Suspense>
  ) : null;
  const conflictHosted = useNoticeHost(
    `conflict:${tableKey}`,
    conflictBlock === null
      ? null
      : {
          priority: 3,
          blocking: true,
          render: () => (
            <NoticeRow
              tone="error"
              text={t('document.notices.conflict')}
              testId="notice-conflict"
              actions={[{ label: t('document.notices.review'), run: openStatus, testId: 'notice-conflict-review' }]}
            />
          ),
          renderFull: () => conflictBlock,
        },
  );
  const patchBlock = (
    <Suspense fallback={null}>
      {patchNotices.length > 0 && <PatchNoticesAlert notices={patchNotices} onDismiss={() => setPatchNotices([])} />}
    </Suspense>
  );
  const patchHosted = useNoticeHost(
    `patch-notices:${tableKey}`,
    patchNotices.length === 0
      ? null
      : {
          priority: 8,
          render: () => (
            <NoticeRow
              tone={patchNotices.some((notice) => notice.severity === 'Warning') ? 'warning' : 'info'}
              text={t('grid.patchNoticesTitle', { count: patchNotices.length })}
              testId="notice-patch"
              actions={[{ label: t('document.notices.details'), run: openStatus }]}
              onDismiss={() => setPatchNotices([])}
            />
          ),
          renderFull: () => patchBlock,
        },
  );

  return (
    /*
     * ⛔ Four states here too (`FR-14.21`). Before, the slice had two: "loading" and
     * "failed", and a table with no rows at all was drawn like an ordinary empty
     * grid — i.e. "no data" instead of "the template has no rows for this
     * period". This is the most expensive screen of the system, and exactly here the difference
     * costs the most.
     */
    <AsyncBoundary<TableSliceDto>
      isPending={slice.isPending}
      // AN-39 / L8-11: a failure of a BACKGROUND slice re-request (data already present) does not replace the grid with
      // an error - that would unmount the editor, Undo and the conflict panel; it goes as a banner.
      error={data === undefined ? slice.error : null}
      data={data}
      isEmpty={sliceEmpty}
      emptyTitle={noColumns ? t('grid.emptyTable') : t('grid.emptyFixedTable')}
      emptyHint={noColumns ? t('grid.emptyTableHint') : t('grid.emptyFixedTableHint')}
      skeleton="table"
      onRetry={() => void slice.refetch()}
    >
      {() => (
    <Stack gap="xs" onPaste={onPaste} onCopy={onCopyGated} onKeyDown={onKeyDown}>
      {/*
       * ⛔ The first thing visible: the registry did not load. Before, there was
       * NOTHING here — the dropdown in the cell just became empty, and the operator
       * read it as "the registry was not filled".
       */}
      {lookupError !== null && <ErrorAlert error={lookupError} onRetry={refetchLookups} />}
      {slice.error !== null && <ErrorAlert error={slice.error} onRetry={() => void slice.refetch()} />}

      {/*
       * ✎ integ-ux-inspector-textsize-required AC-5 (person 29.11, panel 9.07: "buttons jump horizontally, now left, now
       * right"): statuses ("Saved", "Recalculating…", "N required cells empty ‹ ›") stood BETWEEN the buttons, and a text change
       * shifted "Add row / Delete row / Lock rows". Now — two zones with a constant order: editing on the left (Undo, Redo,
       * colour, freezing; conditional buttons — at the end of the zone), row actions on the right; statuses — a separate status row under
       * the panel (constant height: the grid does not jump either).
       */}
      <div ref={toolbarRef} className="ecr-grid-toolbar" data-grid-toolbar="">
      <Group gap="xs" className="ecr-grid-toolbar-zone" data-grid-toolbar-zone="edit">
        <Fragment key={`edit-${String(historyRevision)}`}>
        {/* ✎ AC-5 (doc-flow-ui-polish): the button is disabled — a short explanation why (the sheet is read-only / nothing to undo). */}
        <Button
          variant="default"
          disabled={readOnly || !history.current.canUndo}
          className="ecr-tb-short"
          aria-label={t('grid.undo')}
          title={readOnly ? t('grid.undoRedo.readOnly') : t(history.current.canUndo ? 'grid.undo' : 'grid.undo.empty')}
          onClick={() => stepHistory('undo')}
        >
          <HistoryButtonFace>{t('grid.undo')}</HistoryButtonFace>
        </Button>
        <Button
          variant="default"
          disabled={readOnly || !history.current.canRedo}
          className="ecr-tb-short"
          aria-label={t('grid.redo')}
          title={readOnly ? t('grid.undoRedo.readOnly') : t(history.current.canRedo ? 'grid.redo' : 'grid.redo.empty')}
          onClick={() => stepHistory('redo')}
        >
          <HistoryButtonFace redo>{t('grid.redo')}</HistoryButtonFace>
        </Button>
        <Suspense fallback={<CellColorMenuPlaceholder scope={styleScope} />}>
          <GridCellColour
            table={{ documentId, tableInstanceId, periodKey }}
            view={view}
            order={shownOrder}
            readOnly={readOnly}
            selection={styleSelection}
            labelOffset={styleOffset}
            scope={styleScope}
            onScopeChange={setStyleScope}
          />
        </Suspense>
        {/* ✎ AC-5 item 3: rare actions and filters (column freezing, "manual values only", reset widths) — in the
            "View ▾" menu: the panel is short, and their appearing/disappearing does not shift the buttons. */}
        <Popover position="bottom-start" shadow="md" withinPortal>
          <Popover.Target>
            <Button variant="default" rightSection={<span aria-hidden="true">▾</span>} data-grid-view-menu="">
              {t('grid.toolbar.view')}
            </Button>
          </Popover.Target>
          <Popover.Dropdown data-grid-view-dropdown="">
            <Suspense fallback={null}>
              <GridViewMenu
                columns={columns}
                titlesOf={baseView}
                months={columnMonths}
                frozenOverride={frozenOverride}
                onFrozenChange={setFrozenOverride}
                manualFilter={fullSlice?.formulaOverride !== null && fullSlice?.formulaOverride !== undefined}
                filteringManual={longTable ? manualOnly : filteringManual}
                manualOnly={manualOnly}
                slice={longTable ? null : fullSlice}
                table={{ documentId, tableInstanceId, periodKey }}
                onToggleManual={() => (longTable ? serverQuery.filterManual : setManualOnly)(!manualOnly)}
                manualCursor={manualCursor}
                onGoTo={(cell) => goTo({ tableDefId: tableDefId ?? 0, ...cell })}
                canResetWidths={Object.keys(widths).length > 0}
                onResetWidths={resetColumnWidths}
              />
            </Suspense>
          </Popover.Dropdown>
        </Popover>
        </Fragment>
        {/* ✎ 22.12 (owner 11.12: no empty bands in the document): «+ Filter» stands here, not in a row of its own. It is outside the
            keyed parts: they are rebuilt after every edit, which would close the open filter editor. */}
        {baseView !== undefined && (
          <Suspense
            fallback={
              <Button variant="default" className="ecr-tq-add" data-disabled tabIndex={-1} aria-hidden="true">
                <FilterButtonFace />
              </Button>
            }
          >
            <TableQueryBar
              slice={baseView}
              query={tableQuery}
              onChange={changeQuery}
              failed={serverQuery.failed}
              loadDistinct={longTable ? serverQuery.distinct : undefined}
              shown={queryView.result?.matched ?? 0}
              total={queryView.result?.total ?? 0}
              staleCount={staleCount}
              busy={queryView.busy}
              onCancel={cancelQuery}
              onRefresh={queryView.refresh}
              onEscape={focusGrid}
              context={queryContextRef.current}
              hiddenRow={hiddenRowText}
              onShowHiddenRow={showHiddenRow}
              onDismissHiddenRow={dismissHiddenRow}
              noMatch={noFilterMatch}
              rowsRef={filterRowsRef}
              early={earlyFilter}
              months={columnMonths}
            />
          </Suspense>
        )}
      </Group>
      <Group gap="xs" className="ecr-grid-toolbar-zone ecr-grid-toolbar-zone--rows" data-grid-toolbar-zone="rows" key={`rows-${String(historyRevision)}`}>
        {/* ⛔ The button exists only where rows are added by the user, and disappears on
            reaching the ceiling. Shown in a `Fixed` table, it would promise what
            the server will reject: the row composition there is set by the template, and an "extra"
            row would break both formulas with ranges and the reconciliation with the reference. */}
        {allowsDynamicRows && !rowsReadOnly && (
          <Button
            variant="default"
            loading={addRowLoading}
            disabled={
              addRowDenial !== null || (maxDynamicRows !== null && (fullSlice?.rows.length ?? 0) >= maxDynamicRows)
            }
            // ✎ D9: the reason — as the button tooltip (a disabled button has no `title` text of its own).
            title={addRowDenial?.hint}
            aria-describedby={addRowDenial === null ? undefined : 'ecr-add-row-denial'}
            data-add-row-denied={addRowDenial?.reason}
            onClick={() => {
              if (addRow.isPending) return;
              addRow.mutate(shownVersion);
            }}
          >
            {t('grid.addRow')}
          </Button>
        )}

        {(() => {
          /* ✎ AC-5 item 4: narrow window — "Delete row" and "Lock rows" hide in "⋯" (the same order); the components stay
             mounted while the menu is open (it closes only by the "⋯" button): a click in the "Delete row" confirmation dialog must not
             close it and unmount it together with the dialog. There are no hidden `role=dialog` in the DOM (paste Ctrl+V outside the grid, Esc). */
          const canDelete = allowsDynamicRows && !rowsReadOnly;
          const rowActionProps = { documentId, periodKey, canDelete, lockTable, locks: tableLocks };
          const rowActions = data !== undefined && (canDelete || lockTable !== null) && (
            <Suspense fallback={<GridRowActionsPlaceholder {...rowActionProps} />}>
              <GridRowActions {...rowActionProps} tableInstanceId={tableInstanceId} slice={data} order={shownOrder} documentRows={fullSlice?.rows} onDeleted={() => void slice.refetch()} />
            </Suspense>
          );
          if (!narrowToolbar || rowActions === false) return rowActions;
          return (
            <Popover position="bottom-end" shadow="md" withinPortal opened={moreOpened} onChange={setMoreOpened} closeOnClickOutside={false}>
              <Popover.Target>
                <ActionIcon variant="default" aria-label={t('grid.toolbar.more')} title={t('grid.toolbar.more')} aria-expanded={moreOpened} onClick={() => setMoreOpened((value) => !value)} data-grid-more-menu="">
                  ⋯
                </ActionIcon>
              </Popover.Target>
              <Popover.Dropdown data-grid-more-dropdown="">
                <Stack gap="xs" align="flex-start">
                  {rowActions}
                </Stack>
              </Popover.Dropdown>
            </Popover>
          );
        })()}
        {addRowDenial !== null && (
          <span id="ecr-add-row-denial" hidden>
            {addRowDenial.hint}
          </span>
        )}
      </Group>
      </div>


      {!saveErrorHosted && saveErrorBlock}

      {!roundedHosted && roundedBlock}

      {!conflictHosted && conflictBlock}

      {/* ⛔ Directive "required methodology input columns": Block — the batch is REJECTED (ECR-CALC-0437),
          cells stay dirty, the list is expanded. Warn (the write PASSED) — a button in the toolbar row above
          (`RequiredInputsSummary`, ✎ 25.11: does not push the grid during input). */}
      {/* ✎ DOCUX L7: Block (write rejected) — in the messages row above the grid (`required-blocked`), cells — with a 2 px frame. */}
      {!blockedHosted && (
        <Suspense fallback={null}>
          <RequiredInputsBlockedAlert cells={requiredInputBlocked} columns={data?.columns ?? []} rows={data?.rows ?? []} />
        </Suspense>
      )}

      {!patchHosted && patchBlock}

      {/* ⛔ `UI-08`: the formula bar ABOVE the grid — where it is in Excel and
          where the eye looks for "what is in the cell I am standing on". Under the grid it
          would be covered by the pinned totals row. */}
      {/* ✎ fx-live-b64-meds AC-3: the hint and the status row — in ONE row (status on the right), without a separate 28 px strip between the hint and the column headers. */}
      {/* The rows of the table filter (chips, «no match»): nothing without a filter; with one, their height is kept from the first
          paint, so a filter restored from the session does not move the grid when its lazy module arrives. */}
      <div ref={filterRowsRef} className="ecr-tq-rows" data-tq-rows="" {...(isEmptyQuery(tableQuery) ? {} : { 'data-reserved': '' })} />
      {staleRows.size > 0 && (
        <VisuallyHidden id={staleRowsDescriptionId} data-row-stale-description="">
          {t('grid.query.rowStale')}
        </VisuallyHidden>
      )}
      <div className="ecr-grid-hintrow">
      {data !== undefined && (
        <GridFormulaBar
          tableInstanceId={tableInstanceId}
          periodKey={periodKey}
          slice={data}
          columns={columns}
          rows={rows}
          labelProp={RowLabelProp}
          pending={pending}
          columnMonths={columnMonths}
          ownMonth={ownMonth}
          displayOf={displayOf}
          changedSince={changedSince}
        />
      )}

      {/* ✎ fx-grid-toolbar-gap: the status row — UNDER the "Select a cell…" hint (constant height, buttons and grid do not move), not between the panel and the hint: there it left an empty ~60 px strip. */}
      {/* ⛔ 22.12: everything that comes and goes while a person works stands HERE, not in the toolbar: statuses, «Retry save», «Discard»,
          «Restore formula», «Bind row». In the toolbar such a button wrapped it to a second line and the table jumped by 32 px exactly
          when a save had failed. This line never wraps: long texts end with an ellipsis and have a `title`. */}
      <Group gap="xs" wrap="nowrap" className="ecr-grid-statusline" data-grid-statusline="">
        {/*
         * ⚠ A visible indicator (`B-35`, `#38`): the operator must see whether
         * the edit reached the server, not guess from silence. `idle` is not
         * shown: an empty place in the toolbar does not draw
         * attention where nothing is happening.
         *
         * ⛔ "Saved" and "saving" are NEUTRAL text, not a new colour
         * token: both status colours of the theme (`statusError`,
         * `statusWarning`) passed the contrast sweep under this app's
         * `primaryShade` (`theme.ts`), and an unverified third colour right here
         * would give a contrast of ~2.2–2.8:1 — what already once broke the a11y gate
         * (`W4.2`) for untouched Mantine colours.
         */}
        {pastesLoading > 0 && (
          <Text size="xs" c="dimmed" role="status" data-paste-loading="" title={t('grid.pasteLoading')}>
            {t('grid.pasteLoading')}
          </Text>
        )}
        {copyWaits !== null && (
          <Text size="xs" c="dimmed" role="status" data-copy-loading="" title={copyWaits}>
            {copyWaits}
          </Text>
        )}
        {(saveStatus === 'saving' || saveStatus === 'saved') && !busyWaiting && (
          <Text size="xs" c="dimmed" role="status" aria-live="polite" data-save-status={saveStatus} title={t(saveStatus === 'saving' ? 'grid.saving' : 'grid.saved')}>
            {t(saveStatus === 'saving' ? 'grid.saving' : 'grid.saved')}
          </Text>
        )}
        {/* ✎ 25.11: unfilled required columns (Warn) — one button here, the list in a popup. */}
        {/* ✎ DOCUX L2: "N required cells empty ‹ ›" — counts cells (template, methodologies, calculation issues); F8 / Shift+F8. */}
        {needsCells.length > 0 && (
          <Suspense fallback={null}>
            <NeedsInputCounter
              cells={needsCells}
              tableDefId={tableDefId}
              tableInstanceId={tableInstanceId}
              periodKey={periodKey}
              columnHeader={(code) => data?.columns.find((column) => column.code === code)?.header ?? code}
              rowLabel={(rowKey) => (data === undefined ? rowKey : rowDisplayName(data, rowKey))}
            />
          </Suspense>
        )}
        {/* ⚠ AN-123: neutral, like "saving", — not a failure colour. */}
        {busyWaiting && (
          <Text size="xs" c="dimmed" role="status" aria-live="polite" data-save-status="waiting" title={t('grid.saveWaitingBusy')}>
            {t('grid.saveWaitingBusy')}
          </Text>
        )}
        {/*
         * ⛔ `U-17`. The key `grid.saveError` stood here — THE SAME one as in the
         * banner title below. On screen this printed the same failure
         * twice side by side: "NOT SAVED — SEE THE ERROR ABOVE" in
         * large red, and right UNDER that label a frame "Not saved —
         * see the error above" and the reason itself. I.e. the first label
         * sent "above" to what is actually below.
         *
         * ⚠ The mark stays — but as a MARK, not as a second
         * message: two words, its own key, no "see above". What exactly
         * went wrong is said by exactly one place — the banner with the server text.
         * Removing the mark altogether would be worse: the button row would lose the
         * only permanent trace of the failure (the banner may be scrolled away), and with
         * it the `role="alert"` on which `DocumentGrid.a11y-status` stands.
         */}
        {/* ✎ fx-discard-chip: the chip — only while there are unsaved cells; after "Discard mine" `saveStatus` stays `error`, but there are no edits. */}
        {(((saveStatus === 'error' || failedSave) && !busyWaiting) || rejections.size > 0) && pending.size > 0 && (
          <Badge color="statusError" variant="light" role="alert" data-save-status="error" title={t('grid.saveFailedMark')}>
            {t('grid.saveFailedMark')}
          </Badge>
        )}

        {/*
         * ⛔ `BE-05`: the recalculation status row. Before the job identifier was in
         * the `PATCH` response, the client could only guess with a timer when
         * the computed columns would update — i.e. it showed nothing, and
         * the operator did not know whether recalculation was still going or had already failed.
         *
         * ⚠ A separate indicator, not an extension of `saveStatus`: "saved" and
         * "recalculated" are different facts and different moments. It was written already when
         * recalculation was only queued; merging them into one label
         * would mean either saying "done" too early or holding "saving"
         * on an edit that is long in the database.
         *
         * ⚠ `unknown` (the state could not be read) is deliberately silent — the same
         * choice as in `ExportButton`: the cause is the right to read the job,
         * not the recalculation, and showing an error would blame it for what
         * it did not do.
         */}
        {recalc.outcome === 'running' && (
          <Text size="xs" c="dimmed" role="status" aria-live="polite" data-recalc-status="running" title={t('grid.recalculating')}>
            {t('grid.recalculating')}
          </Text>
        )}
        {/* Never over an old number: not while it is being re-read, not when the re-read failed (the error with «Retry» stands above), not
            while new rows wait for the cell editor to close (`sourceRows`). */}
        <RecalculatedLine
          documentId={documentId}
          periodKey={periodKey}
          jobId={recalc.outcome === 'succeeded' ? recalculationJobId : null}
          formulasAt={recalc.finishedAt}
          reading={slice.isFetching || paged.outdated}
          problem={slice.error !== null ? 'notRead' : sourceRows === rows ? null : 'held'}
        />
        {recalc.outcome === 'failed' && (
          <Badge color="statusWarning" variant="light" role="alert" data-recalc-status="failed" title={t('grid.recalcFailed')}>
            {t('grid.recalcFailed')}
          </Badge>
        )}
        {/* ✎ D-461: restore the formula in the selected manual cells (Delete does the same). */}
        {view !== undefined && styleSelection !== null && !readOnly && (
          <Suspense fallback={null}>
            <RestoreFormulaButton view={view} readOnly={readOnly} range={styleSelection} labelOffset={styleOffset} readRows={readForRestore} onRestore={restoreFormula} />
          </Suspense>
        )}
        {piBindTarget !== null && (
          <Button
            variant="default"
            onClick={() => setPiBindRequest((previous) => ({ target: piBindTarget, seq: (previous?.seq ?? 0) + 1 }))}
            data-pi-bind-cell=""
          >
            {t('piBinding.bindRow')}
          </Button>
        )}
        {piBindRequest !== null && (
          <Suspense fallback={null}>
            <GridBindingHost request={piBindRequest} onSaved={() => void refetchSlice()} />
          </Suspense>
        )}
        {/*
         * ⛔ `U-16`. The MAIN panel button stood here — "Save (N)", always
         * visible and almost always disabled — and it contradicted the work
         * model. The model is AUTOSAVE (`autosave.ts`, a per-document
         * debounce): a correct edit after Enter arrives by itself, `pending`
         * becomes empty, and the button stays "Save (0)" disabled. Its counter
         * appeared exactly when the server REJECTED an edit — i.e. the label
         * promised "this many changes await saving", and showed "this many changes
         * failed to save".
         *
         * ⛔ The chosen model: autosave stays the ONLY way to
         * save, and the button stops pretending that it does the saving. It
         * appears ONLY when there is something to do by hand — when the last
         * save was rejected and edits are still not accepted — and names what
         * it really does: "Retry save (N)".
         *
         * ⚠ Exactly `saveStatus === 'error'`, not just `pending.size > 0`:
         * between pressing Enter and the debounce firing, edits also lie in
         * `pending`, and a "retry" button in that window would mean "repeat
         * what has not been tried yet". That window is covered by the "saving"
         * indicator next to it, not by the button.
         *
         * ⚠ Save behaviour is NOT changed: autosave is deliberate, and
         * no call of it was removed here — only the label and the
         * visibility of the button changed.
         */}
        {/*
         * ⚠ `V-01`: and also when the last batch went through but rejected cells
         * remain: autosave no longer carries them, so a retry is only by hand.
         */}
        {(((saveStatus === 'error' || failedSave) && !busyWaiting) || rejections.size > 0) && pending.size > 0 && (
          <Button
            loading={saveLoading}
            onClick={() => {
              if (isPending) return;
              saveAgain();
            }}
            title={t('grid.retrySave', { count: pending.size })}
            data-testid="grid-retry-save"
          >
            {t('grid.retrySave', { count: pending.size })}
          </Button>
        )}
        {/* ✎ fx-doc-workflow-ux AC-2 (A-07): a rejected edit cannot be retried — it can only be returned to the saved value. */}
        {(((saveStatus === 'error' || failedSave) && !busyWaiting) || rejections.size > 0) && pending.size > 0 && (
          <Button variant="default" onClick={discardUnsaved} title={t('grid.discardUnsaved', { count: pending.size })} data-testid="grid-discard-unsaved">
            {t('grid.discardUnsaved', { count: pending.size })}
          </Button>
        )}


      </Group>
      </div>

      {/* ✎ integ-sheet-open-table AC-4: a table with no rows says so in words (not an empty field) and offers "Add row". */}
      {allowsDynamicRows && !noFilterMatch && data !== undefined && data.rows.length === 0 && (
        <Group gap="xs" className="ecr-grid-no-rows" data-grid-no-rows="">
          <Text size="sm" c="dimmed">
            {t('grid.noRowsYet')}
          </Text>
          {!rowsReadOnly && (
            <>
              <Text size="sm" c="dimmed" aria-hidden="true">
                ·
              </Text>
              <Button
                variant="subtle"
                size="xs"
                loading={addRowLoading}
                disabled={addRowDenial !== null || (maxDynamicRows !== null && maxDynamicRows <= 0)}
                title={addRowDenial?.hint}
                data-grid-no-rows-add=""
                onClick={() => {
                  if (addRow.isPending) return;
                  addRow.mutate(shownVersion);
                }}
              >
                {t('grid.addRow')}
              </Button>
            </>
          )}
        </Group>
      )}

      {/* ✎ DOCUX L2: the word "Required" in an empty required cell — in the interface language, via a CSS variable (`content: var(…)`). */}
      <div
        ref={gridContainerRef}
        className={sheetLockClass(sheetState)}
        onKeyDownCapture={(event) => {
          const target = event.target as HTMLElement;
          if (data === undefined || !hasRowLabels(data) || target.closest?.('[data-rowlabel-grip]') == null) return;
          const direction = event.key === 'ArrowRight' ? 1 : event.key === 'ArrowLeft' ? -1 : 0;
          if (direction === 0) return;
          event.preventDefault();
          event.stopPropagation();
          const grid = event.currentTarget.querySelector('revo-grid');
          saveColumnWidths({ [RowLabelProp]: stepRowLabelWidth(rowLabelWidth(widths, textScale), direction, grid?.clientWidth ?? 0) });
        }}
        onDoubleClickCapture={(event) => {
          const target = event.target as HTMLElement;
          if (data === undefined || !hasRowLabels(data)) return;
          // Double-click on the border of the first column (RevoGrid's own border or the handle) - fit to the longest name.
          const onEdge = target.closest?.('[data-rowlabel-grip]') != null || (target.classList?.contains('resizable') && target.closest('.rgHeaderCell')?.getAttribute('aria-colindex') === '1');
          if (!onEdge) return;
          event.preventDefault();
          event.stopPropagation();
          const sample = event.currentTarget.querySelector('.ecr-row-label');
          const context = document.createElement('canvas').getContext('2d');
          if (context === null) return;
          context.font = sample === null ? '13px sans-serif' : getComputedStyle(sample).font;
          let longest = 0;
          for (const model of sourceRows) longest = Math.max(longest, context.measureText(String((model as Record<string, unknown>)[RowLabelProp] ?? '')).width);
          saveColumnWidths({ [RowLabelProp]: fitRowLabelWidth(longest, event.currentTarget.querySelector('revo-grid')?.clientWidth ?? 0) });
        }}
        // ✎ AC-A12b: RevoGrid swallows mousedown, so focus stayed on a button outside the grid (the "required cells" counter after
        // Escape), and Enter after clicking a cell opened the list instead of the editor. A click on the grid removes focus from an element outside it.
        onPointerDownCapture={(event) => {
          headerShift.current = event.shiftKey;
          const active = document.activeElement;
          if (active instanceof HTMLElement && active !== document.body && !event.currentTarget.contains(active)) {
            active.blur();
          }
          // The counter list (Mantine Popover) closes on mousedown on the document, which the grid does not let through, and Escape
          // does not always close it: a click on the grid closes the open list with the same button (aria-expanded) as the user.
          document.querySelector<HTMLElement>('[data-needs-input-count][aria-expanded="true"]')?.click();
        }}
        style={{ display: 'contents', ['--ecr-required-label' as string]: JSON.stringify(t('grid.needsInput.label')) }}
      >
        <RevoGrid
          {...RevoGridDefaults}
          theme="compact"
          rowSize={rowSize}
          range
          resize
          columns={shownColumns}
          source={sourceRows}
          pinnedBottomSource={pinnedTotals}
          readonly={readOnly}
          // ⛔ T4-03: a click on another cell/button closes the editor WITHOUT Enter -
          // without this the typed value silently vanished. Esc, as before, cancels
          // (`cancelChanges`); Enter/Tab commit, as before.
          applyOnClose
          plugins={GridPlugins}
          onBeforeeditstart={onBeforeEditStart}
          onBeforeedit={onBeforeEdit}
          onBeforerangeedit={onBeforeRangeEdit}
          onAfteredit={onAfterEdit}
          onAftercolumnresize={onColumnResize}
          onViewportscroll={onViewportScroll}
          onHeaderclick={onHeaderSort}
          style={{ height: GridHeight }}
        />
      </div>

      {/* ✎ UI-23: the status row under the grid — Count/Sum/Average of the selection. */}
      {data !== undefined && (
        <GridStatusBar
          tableInstanceId={tableInstanceId}
          periodKey={periodKey}
          slice={data}
          columns={columns}
          rows={rows}
          pending={pending}
          shownSum={shownSum}
          totals={longTable ? totals : null}
          totalsNote={totalsNote}
          unitName={unitName}
        />
      )}

      {/* Rare grid dialogs — a lazy module (`GridDialogs.tsx`): mounted from the first opening onward. */}
      {dialogsMounted && (
        <Suspense fallback={null}>
          <GridDialogs
            data={data}
            rounded={rounded}
            showRounded={showRounded}
            onCloseRounded={() => setShowRounded(false)}
            rejected={rejected}
            rejectedClipped={rejectedClipped}
            onCloseRejected={() => setRejected([])}
            confirmHint={confirmRequest?.hint ?? null}
            onCancelConfirm={() => setConfirmRequest(null)}
            onConfirmEdit={onConfirmEdit}
            batchCount={batchConfirm?.count ?? null}
            onCancelBatch={() => setBatchConfirm(null)}
            onConfirmBatch={onConfirmBatch}
          />
        </Suspense>
      )}

      {/* ✎ D-461: the reason for a manual value instead of a formula; closing without "Save" — the value is not applied. */}
      {overrideRequest !== null && (
        <Suspense fallback={null}>
          <FormulaOverrideReasonDialog
            count={overrideRequest.count}
            initialReason={overrideRequest.initialReason}
            kind={overrideRequest.kind}
            onCancel={() => setOverrideRequest(null)}
            onSave={(reason) => {
              const request = overrideRequest;
              setOverrideRequest(null);
              request.apply(reason);
            }}
          />
        </Suspense>
      )}
    </Stack>
      )}
    </AsyncBoundary>
  );
}

/** Shortcuts RevoGrid carries out itself; by the place of the key, as it does. */
const GridShortcuts: ReadonlySet<string> = new Set(['KeyA', 'KeyC', 'KeyV', 'KeyX']);

/** ⛔ RevoGrid takes the letter of any other shortcut as typed: Ctrl+F or Ctrl+D opened the cell with «f» or «d» instead of its value. */
function blockTypedShortcuts(node: HTMLElement): () => void {
  const block = (event: Event): void => {
    const { original: key } = (event as CustomEvent<{ readonly original: KeyboardEvent }>).detail;
    if ((key.ctrlKey || key.metaKey) && !key.getModifierState('AltGraph') && key.key.length === 1 && !GridShortcuts.has(key.code)) event.preventDefault();
  };
  node.addEventListener('beforekeydown', block);

  return () => node.removeEventListener('beforekeydown', block);
}

/** ✎ D-6: decision target over a month for the monthly column headers (see `workflow/decisionTarget.ts`). */
export interface MonthDecision {
  readonly view: DecisionView;
  /** Column code → the column's month (period). */
  readonly periodOf: ReadonlyMap<string, { readonly periodKey: number }>;
  /** The state mark of an available month was pressed: make it the decision target. */
  readonly choose: (periodKey: number, kind: 'Submitted' | 'Approved') => void;
}

/**
 * Grid columns from the slice description.
 *
 * ⚠ The cell state is computed by the shared function `cellStateOf`, not by this callback: five
 * states laid out across the places of use would diverge on the very second screen,
 * and they could be verified only through the DOM of a web component.
 */
export function gridColumns(
  slice: TableSliceDto,
  readOnly: boolean,
  flags: LocalCellFlags,
  widths: Record<string, number>,
  requiredInput: {
    blocked: ReadonlyMap<string, string>;
    warning: ReadonlyMap<string, string>;
    /** ✎ integ-missing-inputs-optional: a neutral "Required" hint (not a requirement). */
    info?: ReadonlyMap<string, string>;
    /** ✎ DOCUX L9: reinforced frame (submit attempt / rejected save). */
    strong?: ReadonlySet<string>;
  },
  saveErrorByCell: ReadonlyMap<string, string> = new Map(),

  // ⛔ Directive registry-lookup, PR A4: the entries list PER REGISTRY
  // (`ColumnDto.lookupRegistryDefId`), not per column — several `Lookup` columns
  // of one table can refer to the same registry, and duplicating the request
  // would mean falling into the same trap that the batch
  // `StatesBatchAsync` (`Q-325`, comment above) already fixed — one request for each
  // of them instead of one per registry.
  lookupEntriesByRegistryId: ReadonlyMap<number, readonly RegistryEntryDto[]> = new Map(),

  // ⛔ `UI-08`: totals are needed by the column ITSELF, not only the model row —
  // the number of filled cells goes as a tooltip on the totals cell. A sum without
  // "how many values made it up" reads as a total over ALL rows of the column,
  // however many of them were empty.
  totals: TotalsView = new Map<string, ColumnTotal>(),

  // ⚠ `X-13`: registries still in flight — the editor shows "loading".
  lookupPending: ReadonlySet<number> = new Set(),

  // ⛔ `R-01`: the unit list for `Unit` columns; `null` — not arrived yet.
  units: readonly UnitRef[] | null = null,

  // ⛔ `FR-5.6`: the cell just navigated to from a validation remark
  // (`cellNavigation.ts`); `null` — nothing to highlight.
  navigatedCell: string | null = null,

  // ⛔ `FR-2.16`, `D-239`: cells written under `Warn` outside the access window.
  outOfWindow: ReadonlySet<string> = new Set(),

  // ✎ PS-P2: labels of closed registry entries (`registryId → id → label`);
  // display only — they are not in the picker list.
  unlistedLabelsByRegistryId: ReadonlyMap<number, ReadonlyMap<number, string>> = new Map(),

  // ✎ D-441: monthly column code → sheet state for its period (`Submitted`/`Approved`); the rest without a mark.
  monthStatus: ReadonlyMap<string, MarkedMonthStatus> = new Map(),

  // ✎ UAT 08.11 (F13-p209 P2-2): row with a lost reference → WHICH value is invalid and its validity.
  rowLookupProblems: ReadonlyMap<string, RowLookupProblem> = new Map(),

  // ✎ F13-p210: row → validation warning (server text), and the table the findings lead to.
  rowWarnings: ReadonlyMap<string, string> = new Map(),
  tableDefId?: number,

  // ✎ D-6: decision target over a month (the target column is highlighted, the state mark of an available month is a button).
  monthDecision?: MonthDecision,

  // ✎ DOCUX L2: how many empty required cells are in the column (the counter next to the asterisk) and navigation to the first.
  needsHeader?: { readonly counts: ReadonlyMap<string, number>; readonly goTo: (columnCode: string) => void },

  // ✎ D-603: lazy PI texts module (`usePiText`); `null` — not loaded yet (the mark exists, the tooltip is generic).
  piText: PiText | null = loadedPiText(),

  // ✎ integ-table-filter-sort: column → sort direction of the view (header `aria-sort`); other columns have no attribute.
  sortDirs: ReadonlyMap<string, 'ascending' | 'descending'> = new Map(),

  // ✎ integ-table-filter-sort AC-1: group row → "k of n" shown rows (only with an active filter).
  groupCounts: ReadonlyMap<string, { readonly shown: number; readonly total: number }> = new Map(),

  // Cells of a submitted month whose value isn't the submitted one any more (`sinceSubmissionMarks`).
  changedSince?: SinceSubmissionCells,
  // Cells whose source has another value than the approved one (`waitingMarks`).
  waitingCells: ReadonlySet<string> = new Set(),
  // Cell → why it has no number of the year (`waitingMarks`).
  emptyYearCells: ReadonlyMap<string, string> = new Map(),
  // Names of the periods of the document: a key is a month, a quarter or a year.
  periodName: PeriodName = periodNameOf,
  // How much larger the text of the page is (A+ / A++): the widths that nobody has set grow with it.
  textScale = 1,
): ColumnRegular[] {
  // ⚠ The type is declared EXPLICITLY, not inferred from `map`. Without it the lambdas
  // inside (`readonly`, `cellProperties`, `cellTemplate`) lose the
  // contextual type that the function's return type itself used to give them — and
  // `model` becomes `any`. The same value, but silently without checks.
  const ends = headerEnds(slice.columns.map((column) => column.header));
  const dataColumns: ColumnRegular[] = slice.columns.map((column) => {
    // ⛔ Requiredness — ON THE GRID, BEFORE a save attempt, not only at the moment
    // of a rejected PATCH. Two independent axes merge into one signal
    // (`ColumnDto.IsRequiredByMethodology` deliberately documents this as "another
    // axis, the same screen" — `02-contracts.md`): ordinary structural
    // requiredness (`IsRequired`) and a required input of the current methodology
    // — the operator does not care WHERE the requirement comes from, only "fill this in
    // before submitting".
    const isRequired = column.isRequired || column.isRequiredByMethodology;
    // ✎ DOCUX L2 (BUG-13): "This column is required." — only for a template column; one required for SOME of the rows (methodology)
    // says exactly that.
    const requiredHint = column.isRequired
      ? t('grid.columnRequiredHint')
      : column.isRequiredByMethodology
        ? t('grid.columnRequiredSomeRows')
        : null;
    // A column added after a month was approved says so in its head, next to what it requires.
    const late = lateColumnMark(column, periodName);
    const headHint = [requiredHint, late?.hint].filter((part) => part !== null && part !== undefined).join(' ');
    const needsCount = needsHeader?.counts.get(column.code) ?? 0;
    const monthState = monthStatus.get(column.code) ?? null;
    const endsAt = ends.get(column.header);
    // ✎ D-6: the column's period and whether it is a decision target / can be made one.
    const monthPeriod = monthDecision?.periodOf.get(column.code)?.periodKey ?? null;
    // ✎ D-6 (item 7): the "Approve/Reject" target (submitted month) and the "Return for edits" target (approved) are different targets with their own
    // look; the mark is pressed (`aria-pressed`) when its month is the target of ITS kind.
    const targetKind: 'Submitted' | 'Approved' | null =
      monthPeriod === null || monthDecision === undefined
        ? null
        : monthPeriod === monthDecision.view.targets.Submitted
          ? 'Submitted'
          : monthPeriod === monthDecision.view.targets.Approved
            ? 'Approved'
            : null;
    const decisionTarget = targetKind !== null;
    const decisionKind = monthPeriod === null ? undefined : monthDecision?.view.eligible.get(monthPeriod);

    /*
     * ⛔ `U-05`: number alignment is decided by the COLUMN TYPE from the server
     * (`ColumnDto.dataType`), not by how the value looks. A guess by appearance
     * ("looks like a number — align right") would swing from row to row:
     * an empty cell, `'н/д'` that `coerce` leaves as text until the `ECR-CELL-0422`
     * response, and a number in the same column would go in different directions.
     *
     * ⚠ The same predicate as for display (`isNumericColumn`), not a second
     * list of types next to it: a column that is DRAWN as a number and a column that
     * is aligned as a number are one column, and they have
     * no right to diverge.
     */
    const isNumeric = isNumericColumn(column);
    // `P2`: value format — with per-column memoization (twice per cell + every scroll).
    const display = cellDisplayMemo(column);
    const size = columnWidth(
      widths[column.code],
      column.widthPx,
      column.header,
      Math.max(wholeNumberMinWidth(column, slice.rows.length), headerWordMinWidth(column.header, headerMarksWidth(isRequired, !readOnly && needsHeader !== undefined))),
      textScale,
    );
    const numericClass = isNumeric ? 'ecr-cell-numeric' : null;

    const headerStyled = headerStyleProps(slice.headerStyle);
    const headerProperties =
      headHint === '' && !isNumeric && headerStyled === null && !decisionTarget && !sortDirs.has(column.code)
        ? null
        : {
            // ✎ fx-issues-counters-1215: `aria-required` — only for a template column (the whole column is required); a methodology column
            // says "for some of the rows" via the tooltip, without a "whole column required" attribute for the screen reader.
            ...(headHint === '' ? {} : column.isRequired ? { title: headHint, 'aria-required': 'true' } : { title: headHint }),
            ...(isNumeric || headerStyled !== null || decisionTarget
              ? {
                  class: [
                    isNumeric ? 'ecr-header-numeric' : null,
                    headerStyled?.class ?? null,
                    targetKind === 'Submitted' ? 'ecr-header-decision-target' : null,
                    targetKind === 'Approved' ? 'ecr-header-return-target' : null,
                  ]
                    .filter((c) => c !== null)
                    .join(' '),
                }
              : {}),
            ...(sortDirs.has(column.code) ? { 'aria-sort': sortDirs.get(column.code) } : {}),
            ...(targetKind === null ? {} : { 'data-decision-target': targetKind === 'Submitted' ? 'decide' : 'return' }),
            ...(headerStyled === null ? {} : { style: headerStyled.style }),
          };

    // ⛔ Directive registry-lookup, PR A4: the list is by the `lookupRegistryDefId`
    // of THIS column. `null`/absent from the map (the request is still loading, or the
    // column is configured without a registry) — the editor and display degrade to an
    // empty list rather than crash: the cell stays a text
    // input for a second of loading, not an error on screen.
    const lookupEntries =
      column.dataType === 'Lookup' && column.lookupRegistryDefId !== null
        ? entriesOfLevel(lookupEntriesByRegistryId.get(column.lookupRegistryDefId) ?? [], column.lookupFilter)
        : null;

    // ⚠ For the EDITOR "still in flight" and "empty" are different states (`X-13`); for display both give the soft «…», never the identifier.
    const lookupEditorEntries =
      lookupEntries !== null &&
      column.lookupRegistryDefId !== null &&
      lookupPending.has(column.lookupRegistryDefId) &&
      !lookupEntriesByRegistryId.has(column.lookupRegistryDefId)
        ? null
        : lookupEntries;

    return {
      prop: column.code,

      // ⛔ The unit is IN THE HEADER, not in a tooltip. The operator looks at
      // numbers, not tooltips, and "12" without a unit is either 12 kilograms
      // or 12 tonnes. A thousandfold difference, and the regulator notices it.
      //
      // ⚠ The field always arrived empty: both server handlers returned
      // `UnitSymbol: null` (`A7-47`). Now it is resolved from the registry.
      //
      // ⚠ The asterisk is ADDED to the already built header (with or without
      // a unit), not replacing it: both signals must stay visible
      // at once.
      name:
        (column.unitSymbol === null ? column.header : `${column.header}, ${column.unitSymbol}`) +
        (isRequired ? ' *' : ''),

      // ✎ UI-24 (mockup: "Fuel gas / 10³ m³"): the unit is a SECOND muted
      // line under the name, not after a comma. `name` stays the full text
      // ("Name, unit *") — it is read by sorting, tooltips and tests;
      // the template only lays the same markup out into two lines, and the comma for
      // the screen reader stays hidden, so "Name, unit" is announced.
      // ✎ D-441: the monthly column period state ("Submitted"/"Approved") — in the name row, after it; the screen reader
      // hears "Name, Submitted".
      // ✎ F412: a name alone has the same markup. As bare text it stood on ONE line and was cut («Runnin…»), while the width of the column
      // (`headerWordMinWidth`) is that of its longest word and counts on the second line.
      // ✎ DOCUX L2 (§4.3): the asterisk is a separate "value needed" colour sign (`aria-hidden`: the requirement is told to the screen reader by
      // the header's `aria-required` and the tooltip), next to it — the number of empty required cells of the column (a button — to the first).
      columnTemplate: (h) =>
        h('span', { class: 'ecr-header-two-line' }, [
          monthState === null
            ? h('span', { class: 'ecr-header-name', title: column.header, 'data-truncation-clamp': '' }, requiredHeaderParts(h, column.header, isRequired, needsCount, column.code, needsHeader, endsAt))
            : h('span', { class: 'ecr-header-name' }, [
                h('span', { title: column.header }, requiredHeaderParts(h, column.header, isRequired, needsCount, column.code, needsHeader, endsAt)),
                h('span', { class: 'ecr-header-sr' }, ', '),
                decisionKind === undefined || monthPeriod === null || monthDecision === undefined
                  ? h(
                      'span',
                      {
                        class: `ecr-header-month-status ecr-header-month-status--${monthState.toLowerCase()}`,
                        'data-month-status': monthState,
                      },
                      monthState === 'Approved' ? t('status.sheet.Approved') : t('status.sheet.Submitted'),
                    )
                  : // ✎ D-6: a real button — Enter/Space trigger it; the click does not reach the grid header (sorting, focus).
                    h(
                      'button',
                      {
                        type: 'button',
                        class: `ecr-header-month-status ecr-header-month-status--${monthState.toLowerCase()} ecr-header-month-status--action`,
                        'data-month-status': monthState,
                        // ⛔ WCAG 2.5.3: the accessible name starts with the visible text of the mark ("Submitted — …").
                        'aria-label':
                          decisionKind === 'Approved'
                            ? t('grid.monthMakeReturn', {
                                status: t('status.sheet.Approved'),
                                period: formatPeriodKey(monthPeriod) || String(monthPeriod),
                              })
                            : t('grid.monthMakeDecision', {
                                status: t('status.sheet.Submitted'),
                                period: formatPeriodKey(monthPeriod) || String(monthPeriod),
                              }),
                        'aria-pressed': targetKind === decisionKind ? 'true' : 'false',
                        onClick: (event: Event) => {
                          event.stopPropagation();
                          monthDecision.choose(monthPeriod, decisionKind);
                        },
                        onKeyDown: (event: Event) => event.stopPropagation(),
                        onMouseDown: (event: Event) => event.stopPropagation(),
                      },
                      monthState === 'Approved' ? t('status.sheet.Approved') : t('status.sheet.Submitted'),
                    ),
              ]),
          ...(column.unitSymbol === null
            ? []
            : [
                h('span', { class: 'ecr-header-sr' }, ', '),
                h('span', { class: 'ecr-header-unit' }, column.unitSymbol),
              ]),
          ...(late === null
            ? []
            : [h('span', { class: 'ecr-header-sr' }, ', '), h('span', { class: 'ecr-header-late', 'data-late-column': column.code }, late.text)]),
        ]),

      // Saved width of this column for this user (FR-14.29, D-201).
      size,

      // ⚠ The asterisk in the header is a SIGN, not an explanation: a screen reader and
      // mouse hover must hear/see the FULL text of the requirement, not just the
      // symbol (the same principle as `hint` in `cellProperties` below).
      //
      // ⛔ `U-05`: the header of a numeric column is aligned RIGHT together with
      // its data. Over the left edge of the numbers a header reads as a label of
      // the neighbouring column, and that is how each of the 91 tables looked.
      ...(headerProperties === null ? {} : { columnProperties: () => headerProperties }),

      // ⛔ Directive registry-lookup, PR A4: a `Lookup` column is edited with a
      // dropdown of registry entries (`LookupCellEditor.ts`), not the ordinary
      // RevoGrid text input, and shows `entry.Display`, not the raw
      // `ValueRegistryEntryId`, while the cell is NOT being edited.
      ...(lookupEntries === null
        ? {}
        : {
            editor: createLookupCellEditor(lookupEditorEntries),
            cellTemplate: (_h, props: { value?: unknown }) =>
              lookupCellDisplay(
                props.value,
                lookupEntries,
                column.lookupRegistryDefId === null
                  ? undefined
                  : unlistedLabelsByRegistryId.get(column.lookupRegistryDefId),
              ),
          }),

      /*
       * ⛔ Decimal display (`e470777a`). Before, a numeric cell was drawn
       * with whatever RevoGrid itself did with the model value — and this worked
       * exactly as long as `decimal` was a JSON number: `JSON.parse` silently
       * removed trailing zeros, so `5.0000000000` arrived as `5`. Now
       * the value arrives as a STRING and is drawn as is: the operator sees
       * `5.0000000000` in every cell where they entered `5`.
       *
       * ⚠ The format is `shared/format` and no rule of its own: `en` →
       * `1,234.5`, `ru`/`kk` → `1 234,5`. And no `Number(...)` on the path:
       * the sixteenth digit must reach the screen, and `double` does not hold it.
       *
       * ⚠ DISPLAY only. The RevoGrid editor takes the value from the row model, not from
       * the template, so the field keeps the raw record — and Ctrl+C gives
       * the same (`cellText`, above), because Excel would read digit
       * grouping as text.
       *
       * ⚠ A `Lookup` column does not get here: its template is already set above, and
       * the field order guarantees this — their `dataType` differs.
       */
      ...(lookupEntries !== null || !isNumericColumn(column)
        ? {}
        : {
            cellTemplate: (_h, props: { value?: unknown; model?: unknown }) => {
              // E06: a column whose rows have different units has a total for each, so the total itself says its unit.
              const unit = isTotalsRow(props.model) ? unitOfTotal(totalOfModel(totals.get(column.code), props.model)) : null;

              return unit === null ? display(props.value) : `${display(props.value)} ${unitCellDisplay(unit, units)}`;
            },
          }),

      // ⛔ `V-07`: a boolean cell is a "yes / no / empty" list, not
      // a text field in which `maybe` silently became `false`.
      ...(column.dataType === 'Bool'
        ? {
            editor: createBoolCellEditor(),
            cellTemplate: (_h, props: { value?: unknown }) => boolCellDisplay(props.value),
          }
        : {}),

      // ⚠ A date — in the product format, without the midnight hour of the store (`cellDisplay`).
      // ⛔ `R-02`: and a date field with a calendar, not text in the store format.
      ...(column.dataType === 'Date'
        ? {
            editor: createDateCellEditor(),
            cellTemplate: (_h, props: { value?: unknown }) => display(props.value),
          }
        : {}),

      // ⛔ `R-01`: a unit is a list of units, not a number in a text
      // field, and the cell shows the name (`kg`), not the identifier.
      ...(column.dataType === 'Unit'
        ? {
            editor: createUnitCellEditor(units),
            cellTemplate: (_h, props: { value?: unknown }) => unitCellDisplay(props.value, units),
          }
        : {}),

      // ⚠ The right is read from the decision, not from the column type: a grey cell and
      // "cannot be pasted here" must follow one rule.
      //
      // ⛔ `UI-08`: the totals row is ALWAYS read-only, and it is checked
      // FIRST. This is not "just in case": its `__rowKey` is absent
      // from the slice, and `decide()` on an unknown row of an ordinary column honestly
      // returns "allowed" (there is no entry in `cellPermissions` — hence permission). Without
      // this check RevoGrid would open an editor on a sum, and `captureEdit`
      // would silently throw away the input — an edit that looks done and goes
      // nowhere.
      readonly: ({ model }) =>
        isTotalsRow(model) || readOnly || !decide(slice, rowKeyOf(model), column).editable,

      cellProperties: ({ model }) => {
        // ⛔ `UI-08`: a total is not a document cell. No states
        // (`cellStateOf` computes them for a row that is not in the slice), no
        // error markers, no permission hints: all of this would concern
        // a row the user did not enter.
        if (isTotalsRow(model)) {
          const total = totalOfModel(totals.get(column.code), model);
          // ✎ UAT-p3 №2: the totals cell is read-only VISIBLY (a lock, like the others; no hatching since UAT 08.11), and with the reason as
          // text: before, with no total in the column (an empty cell next to "Total") there was neither a sign nor a
          // tooltip, and the set silently did nothing.
          // ✎ Paging: server totals on their way or unavailable - the empty cell says so.
          const readOnlyHint = totals.note?.() ?? t('grid.totalsReadOnlyHint');

          // ⚠ `U-05`: the total is aligned by the same rule as the
          // column. A sum under a column aligned differently from itself
          // reads as a foreign row.
          const tight = totalIsTight(total === undefined ? '' : String(display(total.sum)), size / textScale) ? ` ${TightTotalClass}` : '';
          const totalsClass = `${cellStateClass('readOnly')}${numericClass === null ? '' : ` ${numericClass}`}${tight}`;
          // grid-total-mixed-units: no unit is known, neither of the column nor of these rows: the sum may add tonnes to cubic metres.
          const unitHint = column.unitSymbol === null && unitOfTotal(total) === null ? `${t('grid.totalsNoUnitHint')} ` : '';
          const switchedOff = isTotalableColumn(column) && !showsTotal(column);
          const totalsTitle = switchedOff
            ? t('grid.totalSwitchedOff')
            : total === undefined ? readOnlyHint : `${t('grid.totalsCellHint', { count: total.count })} ${unitHint}${readOnlyHint}`;

          // ⚠ Conditional spreads — the same object shape as in the cell branch below (otherwise TS does not reduce the
          // union of return types to `CellProps` under `exactOptionalPropertyTypes`).
          return {
            'data-grid-totals': 'cell',
            ...(totalsClass === '' ? {} : { class: totalsClass, 'data-cell-state': 'readOnly' as const }),
            ...(totalsTitle === '' ? {} : { title: totalsTitle }),
          };
        }

        const rowKey = rowKeyOf(model);
        // ✎ Paging: a row that is not loaded yet - grey, not editable (`decide`), no states or markers of its own.
        if (rowKey === '') return { class: PlaceholderCellClass, title: t('grid.rowLoading') };
        const state = cellStateOf(slice, rowKey, column, flags, readOnly);
        const key = cellKey(rowKey, column.code);

        // ⛔ Directive "required methodology input columns": the marker
        // is ADDED to the state class and does not replace it — Block and Warn do not
        // take part in the `cellStateOf` priority (`FR-14.18` counts only
        // the five measured states; reworking that palette for two new ones is
        // a separate task, not this one).
        // ✎ DOCUX L2 (§4.2): the word "Required" in the empty cell itself + an inner frame of the level colour (`cell-states.css`,
        // `ecr-cell-needs-input--block|--warn`); the old 10 px "!" is removed. The model already keeps only empty editable cells.
        const requiredInputMessage = requiredInput.blocked.get(key) ?? requiredInput.warning.get(key) ?? requiredInput.info?.get(key);
        const needsLevel = requiredInput.blocked.has(key)
          ? 'block'
          : requiredInput.warning.has(key)
            ? 'warn'
            : requiredInput.info?.has(key) === true
              ? 'info'
              : null;
        const requiredInputClass =
          needsLevel === null
            ? null
            : `ecr-cell-needs-input ecr-cell-needs-input--${needsLevel}${requiredInput.strong?.has(key) === true ? ' ecr-cell-needs-input--strong' : ''}`;

        // ⛔ Q-30x (High): the same marker pattern as the required input
        // columns above — ADDED to the state class, not competing with it for
        // `cellStateOf` priority. Unlike Block/Warn, there is always EXACTLY
        // one reason per cell here (the last server response), so the
        // marker is one, without a blocked/warning variant.
        const saveErrorMessage = saveErrorByCell.get(key) ?? null;
        const saveErrorClass = saveErrorMessage === null ? null : 'ecr-cell-save-error';

        // ⛔ `FR-5.6`: the navigation-target highlight is another marker ON TOP of the state,
        // not a replacement: a cell with a save error stays so after
        // navigating to it.
        const navigationClass = navigatedCell === key ? 'ecr-cell-nav-target' : null;

        // ⛔ `FR-2.16`: the "edit outside the window" icon is also a marker ON TOP of the state.
        // The reason is duplicated as text in `title`, not only by the sign.
        const isOutOfWindow = outOfWindow.has(key);
        const outOfWindowClass = isOutOfWindow ? 'ecr-cell-out-of-window' : null;
        const outOfWindowHint = isOutOfWindow ? t('grid.outOfWindowHint') : null;

        // ✎ D-461: a manual value instead of a formula — a marker ON TOP of the state (the `✎` sign and a top line, `cell-states.css`);
        // reason, author and time — as text in `title`, not only by shape.
        const manual = manualCellOf(slice, rowKey, column.code);
        const manualClass = manual === null ? null : 'ecr-cell-formula-manual';

        // ✎ D-603: a cell from PI — a "PI" mark on top of the state (`cell-states.css`, `ecr-cell-pi`); PI value, aggregation,
        // interval and time — as text in `title`. A manual value instead of PI — the same manual mark, but with the words "instead of PI".
        // ⚡ O(1): a slice dictionary by key; a table without bindings (`sourceCells = null`) — one comparison.
        const piSource = piSourceOf(slice, rowKey, column.code);
        const isPi = piSource !== null || isPiManual(manual);
        const piClass = isPi ? 'ecr-cell-pi' : null;
        const piHint = piSource === null || piText === null ? null : piText.piSourceHint(piSource);
        const manualHint =
          manual === null ? null : isPi && piText !== null ? piText.piManualHint(manual) : manualCellHint(manual);

        // ✎ C-1 (D-475): formula error / "not updated because of an error" — a marker ON TOP of the state (left line,
        // `cell-states.css`); reason and time — as text in `title`, not only by shape.
        const calcError = calcErrorOf(slice, rowKey, column.code);
        // A row added after the first month of the year was approved has no number: the same line, and the words say which month holds it.
        const emptyYearHint = calcError === null ? (emptyYearCells.get(waitingCellKey(rowKey, column.code)) ?? null) : null;
        // F13: a row its approved month does not have. The number stays, the sums of that month leave it out, and the words say why.
        const lateRow = rowIndexOf(slice).get(rowKey);
        const notCountedHint = lateRow === undefined || isCounted(lateRow, column) ? null : t('grid.rowAfterApproval');
        const calcErrorClass =
          (calcError === null && notCountedHint !== null) || emptyYearHint !== null || calcError?.kind === 'Blocked' ? 'ecr-cell-calc-stale' : calcError === null ? null : 'ecr-cell-calc-error';
        const calcErrorHintText = calcError === null ? (emptyYearHint ?? notCountedHint) : calcErrorHint(calcError, periodName);

        // The source has another value than the approved one: a corner on top of the state, the words in `title`.
        const sourceWaits = waitingCells.size > 0 && waitingCells.has(waitingCellKey(rowKey, column.code));
        const sourceWaitsClass = sourceWaits ? 'ecr-cell-source-waits' : null;
        // A frame on top of the state; the submitted value in words, in the format of the column.
        const changed = changedSince?.get(sinceSubmissionCellKey(rowKey, column.code));
        const changedHint = changed?.hint((value) =>
          lookupEntries === null
            ? display(value)
            : lookupCellDisplay(
                value,
                lookupEntries,
                column.lookupRegistryDefId === null ? undefined : unlistedLabelsByRegistryId.get(column.lookupRegistryDefId),
              ),
        );

        // ⛔ Directive registry-lookup / cell-style, PR B2: the template
        // author's styling is a LAYER UNDER any state (`cellStateOf` above),
        // not a replacement: it is computed ALWAYS, regardless of whether
        // any of the other markers fired — otherwise a bold column without a style
        // would be painted only once the cell is made `dirty`.
        //
        // ⛔ `FR-2.7`: the result of the conditional formatting rules (computed by the server,
        // `slice.cellFormats`) — a layer ON TOP of the author's style, by the same path
        // (`conditionalAppearance.ts`).
        const conditional = cellFormatOf(slice, key);

        // ⛔ L4: the colour the person set themselves (toolbar "Fill" / "Text
        // colour") — a layer UNDER conditional formatting (Audit decision 12.10, as
        // in Excel: a rule overrides the manual fill). Order: column < row
        // < user < conditional format < state.
        const userFormat = userStyleOf(slice, key);
        const baseStyle = withRowStyle(column.style, rowIndexOf(slice).get(rowKey)?.style);
        const afterUser = userFormat === null ? baseStyle : withUserStyle(baseStyle, userFormat);
        const style = conditional === null ? afterUser : withCellFormat(afterUser, conditional);
        // ⛔ P1 (Land): the person's own text colour — without a contrast check (withExplicitTextColour).
        const appearance = withExplicitTextColour(cellAppearanceOf(style), userFormat?.foregroundHex, conditional?.foregroundHex);

        // ⛔ `X-10`: the author's colour and fill — via variables and classes read by
        // `cellEditors.css`, not as an inline colour (comment of `cellAppearanceOf`).
        const appearanceClass = cellAppearanceClassOf(style);

        /*
         * ⛔ `U-05`: the full value must be ACCESSIBLE even when it is
         * wider than the cell. Measured in the browser: `scrollWidth 176px` versus
         * `clientWidth 140px` — and RevoGrid hides the tail with three dots, so the
         * operator sees not the whole number and KNOWS about it only from the ellipsis.
         * It does not cure the column width (a number can be of any length), so
         * there are two carriers: the formula bar above the grid (`GridFormulaBar`, the full
         * canonical value for the cell under the cursor) and the tooltip here — for
         * someone who just moves the mouse.
         *
         * ⛔ There is ONE tooltip per element, so it does not compete with the reason
         * for a prohibition or a save error: the same `title`, and two texts in
         * one `title` would mean only one of them is visible. So the value
         * goes into the tooltip EXACTLY when there is nothing else to say (the branch
         * below computes `hint` and overrides this tooltip if it is non-empty).
         */
        const fullValueHint =
          numericClass === null ? null : display((model as GridRow)[column.code]);

        if (
          state === null &&
          requiredInputClass === null &&
          saveErrorClass === null &&
          navigationClass === null &&
          outOfWindowClass === null &&
          manualClass === null &&
          piClass === null &&
          calcErrorClass === null &&
          sourceWaitsClass === null &&
          changed === undefined &&
          appearance === undefined
        ) {
          return numericClass === null
            ? {}
            : {
                class: numericClass,
                ...(fullValueHint === null || fullValueHint.length === 0
                  ? {}
                  : { title: fullValueHint }),
              };
        }

        const decision = decide(slice, rowKey, column);

        // ⛔ Audit of Stage 3, lane "Documents core": `decision.hint` is empty
        // EXACTLY when the reason is not a business rule of the cell but the SUBMISSION
        // state (`readOnly` prop, above) — the server considers the cell
        // allowed, the grid is locked ENTIRELY from outside. Without this fallback
        // a hatched cell would have `cursor: not-allowed` but no
        // TEXT — the same defect, half-fixed.
        const submittedHint = readOnly && decision.editable ? t('grid.submittedReadOnlyHint') : null;

        // ✎ D-461: the cell is computed by a formula, but it can be replaced by a manual value — say so in words.
        const overridableHint =
          state === 'calculated' && decision.editable && !readOnly
            ? isPi
              ? t('grid.pi.overridableHint')
              : t('grid.formulaOverride.overridableHint')
            : null;

        // The state is available as TEXT too, not only as colour/shape: the reason for a prohibition
        // or an unfilled input is already on the server — a screen reader must hear it.
        // ✎ UAT 08.11: the red row state — also as text in the cell, not only colour and "!".
        const orphanedHint = state === 'orphaned' ? t('grid.rowAttention.orphaned') : null;

        const hint = [
          calcErrorHintText,
          sourceWaits ? t('issues.waiting.cellHint') : null,
          changedHint,
          orphanedHint,
          manualHint,
          piHint,
          decision.hint,
          overridableHint,
          submittedHint,
          requiredInputMessage,
          saveErrorMessage,
          outOfWindowHint,
        ]
          .filter((part) => !!part)
          .join(' ');

        return {
          // ⚠ The base `ecr-cell` is always present, even when `state === null`:
          // `position: relative` and the room reserved for a marker depend on it
          // (`cell-states.css`), and the required-input marker is its own marker.
          class: [
            state === null ? 'ecr-cell' : cellStateClass(state),
            requiredInputClass,
            saveErrorClass,
            navigationClass,
            outOfWindowClass,
            manualClass,
            piClass,
            calcErrorClass,
            sourceWaitsClass,
            changed === undefined ? null : 'ecr-cell-since-submission',
            numericClass,
            appearanceClass,
          ]
            .filter((part): part is string => part !== null)
            .join(' '),

          // ⚠ The attribute is separate from the class: the test reads exactly it and thus proves
          // the distinction of states without depending on any colour (`FR-14.18`).
          ...(state === null ? {} : { 'data-cell-state': state }),
          // ✎ DOCUX L2: the requirement — for the screen reader too (`aria-required`/`aria-invalid`), not only colour and a word.
          ...(needsLevel === null ? {} : needsLevel === 'info' ? { 'data-needs-input': 'info' } : { 'data-needs-input': needsLevel, 'aria-required': 'true', 'aria-invalid': 'true' }),
          ...(isOutOfWindow ? { 'data-out-of-window': 'true' } : {}),
          ...(manual === null ? {} : { 'data-formula-manual': 'true' }),
          ...(calcError === null ? {} : { 'data-calc-error': calcError.kind }),
          ...(changed && { 'data-since-submission': 'true' }),

          // ⚠ That a rule painted the cell — as an attribute, not only colour: the test
          // and a person with developer tools see the reason for the highlight.
          ...(conditional === null ? {} : { 'data-conditional-format': 'true' }),
          ...(userFormat === null ? {} : { 'data-user-style': 'true' }),
          ...(userFormat?.backgroundHex == null ? {} : { 'data-user-fill': 'true' }),
          ...(userFormat?.foregroundHex == null ? {} : { 'data-user-text': 'true' }),

          // ⚠ The STATE hint takes precedence over the VALUE hint, and this is
          // a choice, not an accident: there is one `title` per element, and "the server
          // rejected this edit" is more important than repeating the visible number.
          // The full value of such a cell stays available in the formula bar.
          // CL-24 (B-10): the state does NOT displace the value — both in one `title` (state first). Before, a number
          // truncated with "…" in a cell with a state/hint was left with no tooltip at all.
          ...(hint.length === 0
            ? fullValueHint === null || fullValueHint.length === 0
              ? {}
              : { title: fullValueHint }
            : { title: fullValueHint === null || fullValueHint.length === 0 ? hint : `${hint} (${fullValueHint})` }),

          // ⚠ Colour and fill here are VARIABLES (`--ecr-cell-*`), not inline `color`/
          // `backgroundColor`: a fill is applied only by a cell without a state, and
          // the colour — to the current theme (`cellEditors.css`, `X-10`).
          ...(appearance === undefined ? {} : { style: appearance }),
        };
      },
    };
  });

  // ⛔ The defect this closes: the row label is COMPUTED AND LOCALIZED by the server
  // (`GetTableSliceHandler`: `Label: r.Def?.LabelL10n.Get(language)`), put into
  // the contract (`TableSliceDto.Label`) — and the document grid never read it
  // EVEN ONCE. For a fixed-row form this means a table in which
  // the rows differ in nothing: the operator sees a column of numbers and does not know
  // which is emissions and which is fuel consumption. The label was shown only by
  // the administrative template-version screen, i.e. one the operator does not
  // visit.
  //
  // ⚠ The column is FIRST and read-only. First — because the label identifies
  // the row, and the place of an identifier is where the eye starts reading;
  // read-only — because this is not document data but a structure description: it can be edited
  // exactly where it is defined, in the template version.
  return hasRowLabels(slice)
    ? [
        {
          prop: RowLabelProp,
          name: t('grid.rowLabelHeader'),
          readonly: true,
          size: rowLabelWidth(widths, textScale),
          // ✎ doc-header-1366-4 (AC-4): a focusable column-border "handle": ←/→ ±16 px, double-click - fit to the longest name
          // (handlers — on the grid container, `rowLabelResizeHandlers`); mouse - RevoGrid's own border on the right.
          columnTemplate: (createElement) =>
            createElement('span', { class: 'ecr-rowlabel-head' }, [
              createElement('span', {}, t('grid.rowLabelHeader')),
              createElement('span', {
                class: 'ecr-rowlabel-grip',
                role: 'separator',
                tabindex: '0',
                'aria-orientation': 'vertical',
                'aria-label': t('grid.rowLabelHeader'),
                'aria-valuenow': String(rowLabelWidth(widths, textScale)),
                'aria-valuemin': '30',
                'data-rowlabel-grip': '',
              }),
            ]),

          // ⚠ There is no empty cell here: `rowLabelOf` always gives either
          // a label or a technical key. `title` — so a long label can
          // be read in full without stretching the column.
          cellTemplate: (createElement, cell) => {
            const groupCount = groupCounts.get(rowKeyOf(cell.model));
            const label =
              String(cell.model[RowLabelProp] ?? '') +
              (groupCount === undefined ? '' : ` (${t('grid.query.groupCount', { shown: groupCount.shown, total: groupCount.total })})`);

            // ✎ UAT 08.11 (Water Report, "Sea Water Intake"): a red row with a "!" sign had a reason only
            // by colour. Now — in words next to the label, and "!" is a button that opens Issues on this item.
            const rowKey = isTotalsRow(cell.model) ? null : rowKeyOf(cell.model);
            // ⚠ First a cheap check by the row map (`CL-03`): the template is called for every visible row.
            const orphanedReason =
              rowKey === null || rowIndexOf(slice).get(rowKey)?.isOrphaned !== true ? null : rowAttentionReason(slice, rowKey, rowLookupProblems.get(rowKey));
            const warning = rowKey === null ? undefined : rowWarnings.get(rowKey);
            if (rowKey === null || (orphanedReason === null && warning === undefined)) {
              return createElement('span', { class: 'ecr-row-label', title: label }, label);
            }

            // ✎ F13-p210: warning only (not an error) — yellow state and a "⚠" sign (shape, not only colour); "⚠" leads to
            // the validation item in Issues. Blocks nothing.
            if (orphanedReason === null && warning !== undefined) {
              const focusKey =
                tableDefId === undefined ? `${String(slice.tableInstanceId)}:${rowKey}` : rowWarningFocusKey(tableDefId, rowKey);

              return createElement(
                'span',
                {
                  class: 'ecr-row-label ecr-row-label--attention ecr-row-label--warning',
                  title: `${label} — ${warning}`,
                  'data-row-warning': rowKey,
                },
                [
                  createElement(
                    'button',
                    {
                      type: 'button',
                      class: 'ecr-row-attention-btn ecr-row-attention-btn--warning',
                      'aria-label': t('grid.rowAttention.open', { row: label }),
                      title: t('grid.rowAttention.open', { row: label }),
                      'data-row-attention-open': focusKey,
                      onClick: (event: Event) => {
                        event.stopPropagation();
                        requestAttentionFocus(focusKey);
                      },
                    },
                    '⚠',
                  ),
                  createElement('span', { class: 'ecr-row-label-text' }, label),
                  createElement('span', { class: 'ecr-row-attention-reason' }, warning),
                ],
              );
            }

            const reason = warning === undefined ? (orphanedReason ?? '') : `${orphanedReason ?? ''} ${warning}`;
            const itemKey = `${String(slice.tableInstanceId)}:${rowKey}`;

            return createElement(
              'span',
              { class: 'ecr-row-label ecr-row-label--attention', title: `${label} — ${reason}`, 'data-row-attention': rowKey },
              [
              createElement(
                'button',
                {
                  type: 'button',
                  class: 'ecr-row-attention-btn',
                  'aria-label': t('grid.rowAttention.open', { row: label }),
                  title: t('grid.rowAttention.open', { row: label }),
                  'data-row-attention-open': itemKey,
                  onClick: (event: Event) => {
                    event.stopPropagation();
                    requestAttentionFocus(itemKey);
                  },
                },
                '!',
              ),
              createElement('span', { class: 'ecr-row-label-text' }, label),
              createElement('span', { class: 'ecr-row-attention-reason' }, reason),
              ],
            );
          },
        },
        ...dataColumns,
      ]
    : dataColumns;
}

/**
 * Removes from the map the entries of the named rows — and only them (audit §10.2).
 *
 * ⛔ Not `new Map()`. The success of ONE patch says nothing about edits it did not
 * concern: they are either still in flight in another request, or not sent at all yet.
 * Throwing them out means losing what the operator typed without a trace — and that is exactly what
 * was happening here.
 *
 * ⚠ A new map is returned only if something really changed: otherwise every
 * successful patch would give React a new object, and with it a new `flags` and
 * a recomputation of all grid columns on 500×60 cells.
 *
 * @param rowOf How to get the row from a map entry: `overrides` holds it in
 * the key (`cellKey`).
 *
 * ⚠ Exactly one use is left — `overrides`. The same rule for
 * unsaved edits now lives in the document store
 * (`pendingStore.discardPendingRows`), and it is STRICTER there: it also checks the
 * snapshot of what was sent, i.e. it does not touch an edit made after the patch.
 */
function discardRows<V>(
  current: Map<string, V>,
  rowKeys: ReadonlySet<string>,
  rowOf: (key: string, value: V) => string,
): Map<string, V> {
  const next = new Map<string, V>();

  for (const [key, value] of current) {
    if (!rowKeys.has(rowOf(key, value))) next.set(key, value);
  }

  return next.size === current.size ? current : next;
}

/**
 * ✎ DOCUX L2: the column name in the header — with a separate asterisk (`ecr-header-required`, the "value needed" colour) and, when
 * the column has empty required cells, their count — a button leading to the first (the click does not reach sorting).
 */
function requiredHeaderParts(
  h: Parameters<NonNullable<ColumnRegular['columnTemplate']>>[0],
  header: string,
  isRequired: boolean,
  count: number,
  columnCode: string,
  needsHeader: { readonly goTo: (columnCode: string) => void } | undefined,
  /** Where the end that tells the header from its neighbours starts (`headerEnds`). */
  endsAt: number | undefined,
): ReturnType<Parameters<NonNullable<ColumnRegular['columnTemplate']>>[0]>[] {
  const name =
    endsAt === undefined
      ? h('span', {}, header)
      : h('span', { class: 'ecr-header-ends' }, [
          h('span', { class: 'ecr-header-start' }, header.slice(0, endsAt)),
          h('span', { class: 'ecr-header-end' }, header.slice(endsAt)),
        ]);
  if (!isRequired) return [name];

  return [
    name,
    h('span', { class: 'ecr-header-required', 'aria-hidden': 'true' }, ' *'),
    ...(count === 0 || needsHeader === undefined
      ? []
      : [
          h(
            'button',
            {
              type: 'button',
              class: 'ecr-header-required-count',
              'aria-label': t('grid.needsInput.columnCount', { count }),
              title: t('grid.needsInput.columnCount', { count }),
              'data-needs-input-column': columnCode,
              onClick: (event: Event) => {
                event.stopPropagation();
                needsHeader.goTo(columnCode);
              },
              onKeyDown: (event: Event) => event.stopPropagation(),
              onMouseDown: (event: Event) => event.stopPropagation(),
            },
            String(count),
          ),
        ]),
  ];
}

/**
 * Row key from the model returned by the grid.
 *
 * ⚠ RevoGrid types a row as an arbitrary dictionary: it does not know our
 * service field. The cast is localized in one place — otherwise `as` would live
 * in every column callback and stop reading as a type boundary.
 */
function rowKeyOf(model: unknown): string {
  return (model as GridRow | undefined)?.__rowKey ?? '';
}

/** Columns for the other screens; exported for reuse. */
export type { ColumnDto };


/**
 * Suppresses RevoGrid's NATIVE paste (`beforepasteapply` is cancelled).
 *
 * ⛔ Paste went by two paths at once: our `onPaste` (rejects the batch entirely
 * if there are read-only cells) and the library's native paste — a `paste` listener on
 * `document`, it does not check `defaultPrevented` — which through `afteredit` →
 * `applyRangeEdit` saved the writable cells. The operator saw "Nothing from
 * this paste was saved", while the neighbouring cell had been saved (P2, 2026-10-01).
 * `onPaste` is the only paste path.
 *
 * ⚠ A listener on the container, not an `onBeforepaste*` prop: the react-datagrid
 * wrapper does not subscribe to an event whose name matches a DOM event (`onbeforepaste`,
 * `isCoveredByReact`), and `onBeforepasteapply` is absent from the `<RevoGrid>` types.
 * The event is `bubbles` + `composed`, so the container sees it.
 */
function blockNativePaste(node: HTMLElement): () => void {
  const block = (event: Event): void => event.preventDefault();
  node.addEventListener('beforepasteapply', block);

  return () => node.removeEventListener('beforepasteapply', block);
}

/**
 * Suppresses RevoGrid's NATIVE copy (`beforecopy` is cancelled).
 *
 * ⛔ Its `copy` listener on `document` doesn't check `defaultPrevented` either and put the row model over the text of `onCopy`: internal numbers
 * for the names of a list column, `5.0000000000` for `5`. A cut reaches only the library (it copies, then clears the cells), and so does a copy
 * whose event does not pass our wrapper: both get our text here.
 *
 * ⚠ The browser has a DOM event of the same name, without `detail`.
 */
function blockNativeCopy(node: HTMLElement, copy: (event: ClipboardEvent) => void): () => void {
  const block = (event: Event): void => {
    const original = (event as CustomEvent<{ readonly event?: unknown } | undefined>).detail?.event;
    if (!(original instanceof Event)) return;
    event.preventDefault();
    if (!original.defaultPrevented) copy(original as ClipboardEvent);
  };
  node.addEventListener('beforecopy', block);

  return () => node.removeEventListener('beforecopy', block);
}

/** A field with a text of its own. */
const isTextField = (target: EventTarget | null): boolean =>
  target instanceof Element && target.closest('input,textarea,select,[contenteditable="true"]') !== null;

/**
 * `memo`: `SheetTables` is redrawn on every sheet state change (table selection, mounting of neighbours), and
 * there are dozens of mounted grids on a sheet, and each without `memo` would rebuild its columns. Props are primitives
 * and `navigateTo` from state, so a shallow comparison is enough here; the grid's own subscriptions work as before.
 * `DocumentGridView` is exported for tests that need exactly a full re-render of the grid.
 */
export const DocumentGrid = memo(DocumentGridView);
