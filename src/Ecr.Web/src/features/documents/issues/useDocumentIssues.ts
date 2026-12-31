import { useEffect, useMemo, useRef } from 'react';
import { useQueries, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import type { SliceFrame } from '@/features/grid/paging/pageFetch';
import { loadedSliceOf, rowPositionIn } from '@/features/grid/paging/pagedRows';
import { rowIndexOf } from '@/features/grid/rowIndex';
import {
  calculationIssuesKey,
  calculationIssuesYearKey,
  getCalculationIssues,
  type CalculationIssues,
} from '@/features/calculationIssues/api';
import { refreshCalcIssues } from '@/features/calculationIssues/refreshIssues';
import { isLockedByWorkflow, useLockedMonths } from '@/features/calculationIssues/useLockedMonths';
import { calcStatusQuery } from '../calcStatus/useDocumentCalcStatus';
import { namedJobs, type DocumentCalcStatus } from '../calcStatus/calcStatusModel';
import { useNeedsInputTables } from '@/features/grid/needsInputState';
import { invalidateSlicesForPeriods } from '@/features/grid/sliceCache';
import { noteRunEndRead, noteRunStarted, settleAlreadyRead } from '@/features/grid/sliceReadMarks';
import { rowLabelsOf, useTableAttention } from '@/features/grid/rowAttentionStore';
import { rowKeyText } from '@/features/grid/rowKeyText';
import { t } from '@/shared/i18n';
import type { MonthUnmatchedRows } from '../useUnmatchedRows';
import { splitIssuesByMonth } from '../yearIssuesByMonth';
import { periodOfTable, type PageTable } from '../tablesByMonth';
import {
  buildDocumentIssues,
  calcFreshnessOf,
  calcSavedCellKey,
  editedCellKey,
  type DocumentIssues,
  type IssueNames,
} from './documentIssuesModel';
import { clearCalcSavedCells, lastSavedSeq, useCalcSavedCells, useSavedCells } from './savedEdits';
import { approvedMonthIssues } from './approvedMonthIssues';
import { distinctNotes, registryNoteIssues } from './registryNoteIssues';
import { gateOf } from './documentIssueGates';
import { emptyYearCellsOf } from './emptyYearCells';
import { usePeriodName } from '../documentPeriod';
import { distinctWaiting, waitingMarksOf } from './waitingIssues';
import { publishWaitingMarks } from '@/features/grid/waitingMarks';
import { lockedMonthKey } from '@/features/calculationIssues/lockedMonths';
import { getRetiredFieldReads, retiredFieldReadsKey } from '../retiredReads/api';
import { compositionIssues, distinctCompositions } from '../compositions/compositionIssues';
import { retiredReadIssues } from '../retiredReads/retiredReadIssues';
import { copyFieldsOf, sheetTabKey } from '../sheetCopies/sheetCopyTypes';

export interface DocumentIssuesArgs {
  readonly documentId: number;
  readonly periodKey: number;
  readonly yearLayout: boolean;
  readonly tables: readonly DocumentTableDto[];
  readonly messages: readonly ValidationFindingDto[] | null;
  /** Page calculation issues: originals and the open copy (`issuePanels`). */
  readonly calc: readonly MonthUnmatchedRows[];
  /** The open sheet copy (its issues are already in `calc`). */
  readonly activeCopyId: number | null;
  /**
   * ✎ integ-issues-stale-header AC-0: silent document check — after a recalculation ends, if the displayed check said
   * "still recalculating" (the `recalcPending` gate): otherwise "Recalculating… issues will update" stayed until a manual check.
   */
  readonly revalidate?: (() => void) | null;
  /** Sheet states of the page month (`DocumentSummary.sheetStates`): which sheets are submitted. Not set — unknown. */
  readonly sheetStates?: Readonly<Record<string, string>> | undefined;
}

/**
 * ✎ D-584: ONE document issues model for the button, the badge and the Issues list (`buildDocumentIssues`) — from live sources.
 *
 * ⚠ Sheet copies other than the open one: the page reads calculation issues only for the originals and the open copy, so the rest of the copies
 * are read here (the same query and key as when opening a copy — the cache is shared). The check does not cover copies (they are
 * checked on their own submission), so there are no other sources for them.
 */
export function useDocumentIssues({
  documentId,
  periodKey,
  yearLayout,
  tables,
  messages,
  calc,
  activeCopyId,
  revalidate = null,
  sheetStates,
}: DocumentIssuesArgs): DocumentIssues {
  const queryClient = useQueryClient();
  const periodName = usePeriodName();
  const waitsForRecalc = useMemo(() => (messages ?? []).some((finding) => gateOf(finding) === 'recalcPending'), [messages]);
  const calcStatus = useRefreshAfterRecalculation(queryClient, documentId, periodKey, waitsForRecalc ? revalidate : null);
  const needsInput = useNeedsInputTables();
  const attention = useTableAttention();
  const saved = useSavedCells(documentId);
  const savedSinceRun = useCalcSavedCells(documentId);
  const calcSaved = useMemo(
    () => new Set(savedSinceRun.cells.map((cell) => calcSavedCellKey(cell.tableInstanceId, cell.rowKey, cell.columnCode))),
    [savedSinceRun],
  );
  const calcState = calcFreshnessOf(calcStatus, savedSinceRun.cells.length);
  const lockedMonths = useLockedMonths(documentId, periodKey, yearLayout, tables);

  const submittedTables = useMemo(() => submittedTablesOf(yearLayout ? undefined : sheetStates, tables), [yearLayout, sheetStates, tables]);

  const copyIds = useMemo(
    () =>
      [...new Set(tables.map((table) => table.sheetCopyId ?? null))].filter(
        (id): id is number => id !== null && id !== activeCopyId,
      ),
    [tables, activeCopyId],
  );
  const copies = useQueries({
    queries: copyIds.map((copyId) => ({
      queryKey: yearLayout ? calculationIssuesYearKey(documentId, periodKey, copyId) : calculationIssuesKey(documentId, periodKey, copyId),
      queryFn: () => getCalculationIssues(documentId, periodKey, copyId, yearLayout),
      retry: false,
    })),
    combine: dataOfResults,
  });

  const allCalc = useMemo(() => {
    const extra = copyIds.flatMap((copyId, index) => copyMonths(periodKey, copyId, copies[index] ?? null, yearLayout));
    return extra.length === 0 ? calc : [...calc, ...extra];
  }, [calc, copies, copyIds, periodKey, yearLayout]);

  // The lists of the page (originals and the open copy) are already read by it: here only their cache.
  const original = useCachedIssues(documentId, periodKey, null, yearLayout);
  const activeCopy = useCachedIssues(documentId, periodKey, activeCopyId, yearLayout);
  const waiting = useMemo(
    () => distinctWaiting([original, activeCopy, ...copies].map((data) => data?.waitingValues)),
    [original, activeCopy, copies],
  );
  const compositions = useMemo(
    () => compositionIssues(distinctCompositions([original, activeCopy, ...copies]), yearLayout, periodName),
    [original, activeCopy, copies, yearLayout, periodName],
  );

  const edited = useMemo(() => {
    const keys = new Set<string>();
    for (const cell of saved.cells) {
      const table = tables.find((candidate) => candidate.tableInstanceId === cell.tableInstanceId);
      if (table === undefined) continue;
      keys.add(editedCellKey(table.tableDefId, cell.rowKey, cell.columnCode));
      keys.add(editedCellKey(table.tableDefId, cell.rowKey, null));
    }
    return keys;
  }, [saved, tables]);

  // One request for the panel; nothing to show unless a field that the month reads was retired.
  const retiredReads = useQuery({
    queryKey: retiredFieldReadsKey(documentId, periodKey, yearLayout),
    queryFn: () => getRetiredFieldReads(documentId, periodKey, yearLayout),
    retry: false,
  }).data;
  const retired = useMemo(() => retiredReadIssues(retiredReads, yearLayout, periodName), [retiredReads, yearLayout, periodName]);

  // Read by the header already: nothing is asked here.
  const approvedMonths = useMemo(() => approvedMonthIssues(calcStatus, periodName), [calcStatus, periodName]);

  const registryNotes = useMemo(
    () => registryNoteIssues(distinctNotes([original, activeCopy, ...copies]), tables, yearLayout, periodName),
    [original, activeCopy, copies, tables, yearLayout, periodName],
  );

  const issues = useMemo(
    () =>
      buildDocumentIssues({
        tables,
        periodKey,
        yearLayout,
        messages,
        calc: allCalc,
        needsInput,
        attention,
        edited,
        names: namesFrom(queryClient, periodKey, rowLabelsOf(attention), tables),
        calcSaved,
        lockedMonths,
        submittedTables,
        waiting,
        retired,
        compositions,
        approvedMonths,
        registryNotes,
        periodName,
        // ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-4): freshness goes into the model — while a recalculation is running, "stale" with a manual
        // "Recalculate" is not shown.
        calcState,
      }),
    // `needsInput` also changes when the grid has read a slice — the row names from the slice cache are then already there.
    [tables, periodKey, yearLayout, messages, allCalc, needsInput, attention, edited, queryClient, calcSaved, calcState, lockedMonths, submittedTables, waiting, retired, compositions, approvedMonths, registryNotes],
  );

  // The same list marks the cells and the months; a document without such values publishes nothing.
  const marks = useMemo(
    () => ({ ...waitingMarksOf(issues.items), empty: emptyYearCellsOf(allCalc.flatMap((month) => month.rows.issues), tables) }),
    [issues.items, allCalc, tables],
  );
  useEffect(() => publishWaitingMarks(marks), [marks]);
  useEffect(() => () => publishWaitingMarks(null), []);

  // ✎ fx-issues-counters-1215: sheets whose page month is SUBMITTED or APPROVED (`lockedMonths`) — the empty "This sheet"
  // explains why empty inputs are not counted (the person saw empty "*" next to "Nothing to fix").
  const lockedSheets = useMemo(() => {
    const keys = new Set<string>();
    if (lockedMonths.size === 0) return keys;
    for (const table of tables) {
      if (lockedMonths.has(lockedMonthKey(table.tableDefId, periodKey))) keys.add(sheetTabKey(table.sheetCode, copyFieldsOf(table).sheetCopyId));
    }
    return keys;
  }, [lockedMonths, tables, periodKey]);

  return useMemo(() => ({ ...issues, lockedSheets }), [issues, lockedSheets]);
}

/**
 * ✎ D-584 (live pass 28.11): the auto-recalculation after an edit finished ("Recalculated 8:31 PM"), the server already returned
 * row 1 as "input missing", and Issues until reload showed it under "no rule matched". Now the same
 * signal as in the calculation chip (`calc-status`: no tasks left, new `calculatedAt`) re-reads ALL the document's calculation
 * issue lists (originals, each copy, the year).
 *
 * ⚠ An observer without its own polling (`enabled: false`): the chip polls; here the same cache key is only read.
 */
function useRefreshAfterRecalculation(
  queryClient: QueryClient,
  documentId: number,
  periodKey: number,
  revalidate: (() => void) | null,
): DocumentCalcStatus | undefined {
  const revalidateRef = useRef(revalidate);
  revalidateRef.current = revalidate;
  const status = useQuery({ ...calcStatusQuery(documentId, periodKey), enabled: false });
  // A response without the expected shape (empty body, older server) — "unknown", as in the chip (`validCalcStatus`).
  const raw: unknown = status.data;
  const data = raw !== null && typeof raw === 'object' && Array.isArray((raw as { activeJobs?: unknown }).activeJobs) ? status.data : undefined;
  const running = namedJobs(data?.activeJobs).length;
  const signal = data === undefined ? null : `${data.calculatedAt ?? ''}|${String(running)}`;
  const last = useRef<{ documentId: number; signal: string | null }>({ documentId, signal });
  /*
   * ✎ integ-issues-freshness AC-0: the save number the run started with — after its end "saved after the run"
   * is cleared only up to that number: an edit made DURING the run is not accounted for by it and waits for the next one.
   */
  const runFrom = useRef<number | null>(null);
  useEffect(() => {
    const before = last.current;
    last.current = { documentId, signal };
    if (before.documentId !== documentId) runFrom.current = null;
    if (running > 0 && runFrom.current === null) {
      runFrom.current = lastSavedSeq();
      noteRunStarted(documentId, periodKey);
    }
    if (before.documentId !== documentId || before.signal === null || signal === null || before.signal === signal) return;
    // Completion only: no tasks left (a new run or the task disappeared).
    if (running === 0) {
      // ✎ integ-issues-stale-header-2: a run the chip did not catch (merge window 3 s, small document — started and ended between
      // two polls) — the `settle` marks refer to the PREVIOUS run (`noteRunStarted` did not see this one), so
      // "already re-read" is untrue here: Issues would stay with the old problem until Validate.
      const runSeen = runFrom.current !== null;
      clearCalcSavedCells(documentId, runFrom.current ?? lastSavedSeq());
      runFrom.current = null;
      // ✎ integ-fx-grid-requests AC-2: the edit task's `settle` already re-read the slices and lists AFTER the start of this run (when
      // there were no runs before it) — the same requests are not repeated.
      if (!runSeen || !settleAlreadyRead(documentId, periodKey)) {
        refreshCalcIssues(queryClient, documentId);
        // ⛔ integ-fx-grid-freshness AC-1 (tester A-01: Emission 24 instead of 60 until F5): methodology columns are written by THIS run, not by the
        // edit's formula task — the grid re-read slices only at its end (`settleRecalculation`, mid-calculation). The end of the
        // `calc-status` run is one more re-read of the document slices for the period (mounted — a query, the rest — "stale").
        void invalidateSlicesForPeriods(queryClient, documentId, [periodKey]);
      }
      noteRunEndRead(documentId, periodKey);
      // ✎ integ-issues-stale-header AC-0: the saved check is a "still recalculating" snapshot; after the run ends — fresh.
      revalidateRef.current?.();
    }
  }, [queryClient, documentId, periodKey, signal, running]);

  return data;
}

function useCachedIssues(documentId: number, periodKey: number, copyId: number | null, yearLayout: boolean): CalculationIssues | undefined {
  return useQuery({
    queryKey: yearLayout ? calculationIssuesYearKey(documentId, periodKey, copyId) : calculationIssuesKey(documentId, periodKey, copyId),
    queryFn: () => getCalculationIssues(documentId, periodKey, copyId, yearLayout),
    enabled: false,
  }).data;
}

/** Template tables of the ORIGINAL sheets submitted or approved in the page month (a validation finding is about the original). */
export function submittedTablesOf(
  sheetStates: Readonly<Record<string, string>> | undefined,
  tables: readonly DocumentTableDto[],
): ReadonlySet<number> {
  const submitted = new Set<number>();
  if (sheetStates === undefined) return submitted;
  for (const table of tables) {
    if ((table.sheetCopyId ?? null) === null && isLockedByWorkflow(sheetStates[table.sheetCode] ?? '')) submitted.add(table.tableDefId);
  }

  return submitted;
}

/** Copy query data (`useQueries.combine`): a module function — a stable reference. */
function dataOfResults(results: readonly { readonly data?: CalculationIssues | undefined }[]): (CalculationIssues | null)[] {
  return results.map((result) => result.data ?? null);
}

/** Calculation issues of one copy — with the same schedule as the page (the year — by months). */
function copyMonths(periodKey: number, copyId: number, data: CalculationIssues | null, yearLayout: boolean): MonthUnmatchedRows[] {
  if (data === null) return [];
  if (yearLayout) return splitIssuesByMonth(periodKey, undefined, data, copyId, null);
  const own = <T extends { readonly sheetCopyId?: number | null }>(list: readonly T[] | null | undefined): T[] =>
    (list ?? []).filter((item) => item.sheetCopyId === copyId);
  const formulaErrors = own(data.formulaErrors);

  return [
    {
      periodKey,
      rows: {
        issues: own(data.items),
        hints: own(data.tables),
        finishedAt: null,
        formulaErrors,
        formulaErrorTotal: Math.max(data.formulaErrorTotal ?? 0, formulaErrors.length),
        sourceIssues: [],
      },
    },
  ];
}

/**
 * Row and column names (D-584, DESIGN-doc-server-paging R1): the column heading from the table's `'frame'` entry; the row label
 * and position from the LOADED rows (a page knows its position; a row read by key - only its label), otherwise the label known to
 * the grid ("attention" rows), "Row N" by the server number, or the code. ⛔ Never the whole slice.
 * ⚠ Until the issues DTO carries `rowLabel`/`rowPosition` (server paging PR 1): the server number `rowNumber` is the fallback.
 */
export function namesFrom(
  queryClient: QueryClient,
  periodKey: number,
  labels: ReadonlyMap<string, string>,
  tables: readonly PageTable[],
): IssueNames {
  const own = new Map(tables.map((table) => [table.tableInstanceId, periodOfTable(table, periodKey)]));
  const periodOf = (tableInstanceId: number): number => own.get(tableInstanceId) ?? periodKey;
  const frame = (tableInstanceId: number): SliceFrame | undefined =>
    queryClient.getQueryData<SliceFrame>(queryKeys.slices.frame(tableInstanceId, periodOf(tableInstanceId)));
  const defOf = new Map(tables.map((table) => [table.tableInstanceId, table.tableDefId]));

  return {
    rowName: (tableInstanceId, rowKey, rowNumber) => {
      const loaded = loadedSliceOf(queryClient, { tableInstanceId, periodKey: periodOf(tableInstanceId) });
      const label = (loaded === undefined ? undefined : rowIndexOf(loaded).get(rowKey))?.label;
      const index = rowPositionIn(loaded, rowKey);
      const known = labels.get(`${String(defOf.get(tableInstanceId) ?? '')}:${rowKey}`);
      const named = typeof label === 'string' && label.trim().length > 0 ? label : known;
      const ordinal = index >= 0 ? index + 1 : rowNumber;
      const position = typeof ordinal === 'number' && ordinal > 0 ? t('permits.history.rowPosition', { n: String(ordinal) }) : null;

      // ✎ fx-live-leftovers AC-3: "Row 1 (name)" — both number and name; name only — as it was; number only — "Row 1".
      if (named !== undefined) return position === null ? named : `${position} (${named})`;

      return position ?? rowKeyText(rowKey);
    },
    columnName: (tableInstanceId, columnCode) => {
      const column = frame(tableInstanceId)?.slice.columns.find((candidate) => candidate.code === columnCode);

      return column !== undefined && column.header.length > 0 ? column.header : columnCode;
    },
  };
}
