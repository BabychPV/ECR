import type { QueryClient, QueryKey } from '@tanstack/react-query';
import { calcStatusKey } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { refreshTableStatus, tableStatusKey } from '@/features/documents/tableStatusKey';
import type { TableStatus } from '@/features/documents/api';
import type { CalculationIssues } from './api';

/**
 * ✎ fx-cell-commit-3-requests: what the server has already read AFTER the end of the edit job (`settle`) — these keys are put into the cache from the response,
 * not refetched.
 */
export interface FreshAfterSettle {
  /** The list of calculation issues and the key under which the page holds it. */
  readonly issues?: { readonly key: QueryKey; readonly data: CalculationIssues } | null;
  /** State of the document's tables for a period. */
  readonly tableStatus?: { readonly periodKey: number; readonly data: TableStatus[] } | null;
}

/** Puts the fresh data into the cache unless this key is being read right now (an older read would arrive later); returns whether it was put. */
function putFresh(queryClient: QueryClient, key: QueryKey, data: unknown): boolean {
  const query = queryClient.getQueryCache().find({ queryKey: key, exact: true });
  if (query?.state.fetchStatus === 'fetching') return false;
  queryClient.setQueryData(key, data);

  return true;
}

function sameKey(left: QueryKey, right: QueryKey): boolean {
  return left.length === right.length && left.every((part, index) => part === right[index]);
}

/**
 * ✎ DOCUX L1 (BUG-6): the "Calculation: rows not included…" band did not refresh after a cell fix — nobody invalidated the
 * `calculation-issues` query after saving (only the card and results), and it waited for window focus.
 *
 * Issue keys — `['document', id, period, 'calculation-issues' | 'calculation-issues-year', copy]` (`api.ts`).
 */
function isCalcIssuesKey(key: QueryKey, documentId: number): boolean {
  return (
    key[0] === 'document' &&
    key[1] === documentId &&
    (key[3] === 'calculation-issues' || key[3] === 'calculation-issues-year')
  );
}

/**
 * After saving rows: refetch those document issue lists that contain at least one saved row. Other saves
 * (rows that are not in the list) cause no request — autosave does not pay an extra `GET` for every edit.
 */
export function refreshCalcIssuesAfterSave(queryClient: QueryClient, documentId: number, rowKeys: readonly string[]): void {
  if (rowKeys.length === 0) return;
  const saved = new Set(rowKeys);
  const cached = queryClient.getQueriesData<CalculationIssues>({
    predicate: (query) => isCalcIssuesKey(query.queryKey, documentId),
  });

  for (const [key, data] of cached) {
    if (data === undefined) continue;
    const listed = [...(data.items ?? []), ...(data.formulaErrors ?? [])].some((issue) => saved.has(issue.rowKey));
    if (listed) void queryClient.invalidateQueries({ queryKey: key, exact: true });
  }
}

/** ✎ ux-b48-commit-requests: a pause in edits after which the lists that `settle` did not return are refetched (like the document list summary). */
export const SecondaryIssuesRefetchDelayMs = 15_000;
const secondaryTimers = new WeakMap<QueryClient, Map<number, ReturnType<typeof setTimeout>>>();

function scheduleSecondaryIssuesRefetch(
  queryClient: QueryClient,
  documentId: number,
  others: (query: { queryKey: QueryKey }) => boolean,
): void {
  const timers = secondaryTimers.get(queryClient) ?? new Map<number, ReturnType<typeof setTimeout>>();
  secondaryTimers.set(queryClient, timers);
  const pending = timers.get(documentId);
  if (pending !== undefined) clearTimeout(pending);
  timers.set(
    documentId,
    setTimeout(() => {
      timers.delete(documentId);
      void queryClient.refetchQueries({ predicate: (query) => others(query) && query.isStale(), type: 'active' });
    }, SecondaryIssuesRefetchDelayMs),
  );
}

/**
 * After a recalculation of the document's formulas (grid, end of the job in `calc-status`): all of the document's issue lists are stale — and
 * table completeness/errors (✎ integ-issues-freshness (c): the table tree refreshes together with Issues).
 */
export function refreshCalcIssues(queryClient: QueryClient, documentId: number, fresh: FreshAfterSettle = {}): void {
  const issues = fresh.issues != null && putFresh(queryClient, fresh.issues.key, fresh.issues.data) ? fresh.issues.key : null;
  const others = (query: { queryKey: QueryKey }): boolean => isCalcIssuesKey(query.queryKey, documentId) && (issues === null || !sameKey(query.queryKey, issues));
  if (issues === null) {
    void queryClient.invalidateQueries({ predicate: others });
  } else {
    // ✎ ux-b48-commit-requests: `settle` returns ONE list. The "year" document keeps a year key (Issues) next to the monthly key of the SAME
    // period and copy (table tree): monthly = year filtered by the anchor's month — we put it into the cache from the same response
    // (no stale number and no request). The remaining active lists (another copy etc.) become stale and are refetched once after
    // a pause in edits.
    const fromYear = issues[3] === 'calculation-issues-year' ? issues : null;
    const derived = (key: QueryKey): boolean => fromYear !== null && key[3] === 'calculation-issues' && key[2] === fromYear[2] && key[4] === fromYear[4];
    if (fromYear !== null) {
      const data = queryClient.getQueryData<CalculationIssues>(fromYear);
      const month = Number(fromYear[2]) % 100;
      const ofMonth = (row: { readonly monthNumber?: number | null }): boolean => row.monthNumber == null || row.monthNumber === month;
      for (const query of queryClient.getQueryCache().findAll({ predicate: (candidate) => isCalcIssuesKey(candidate.queryKey, documentId) && derived(candidate.queryKey) })) {
        if (data === undefined) continue;
        queryClient.setQueryData<CalculationIssues>(query.queryKey, (old) =>
          old === undefined ? old : { ...old, items: data.items.filter(ofMonth), formulaErrors: data.formulaErrors?.filter(ofMonth) ?? null },
        );
      }
    }
    const rest = (query: { queryKey: QueryKey }): boolean => others(query) && !derived(query.queryKey);
    void queryClient.invalidateQueries({ predicate: rest, refetchType: 'none' });
    scheduleSecondaryIssuesRefetch(queryClient, documentId, rest);
  }
  const status = fresh.tableStatus != null ? tableStatusKey(documentId, fresh.tableStatus.periodKey) : null;
  if (status === null || fresh.tableStatus == null || !putFresh(queryClient, status, fresh.tableStatus.data)) {
    refreshTableStatus(queryClient, documentId);
    return;
  }
  // ✎ fx-cell-commit-3-requests: the screen's period — from the `settle` response; other periods of the document become stale without a request.
  void queryClient.invalidateQueries({
    predicate: (query) => query.queryKey[0] === 'document-tables-status' && query.queryKey[1] === documentId && !sameKey(query.queryKey, status),
    refetchType: 'none',
  });
}

/**
 * ✎ integ-issues-stale-header AC-2 (tester b48: "Validate does not help for 35+ s"): a manual "Validate" also refetches those Issues sources
 * that the check itself does not provide — calculation issues (the "Calculated with issues" header, "Fill in …") and the calculation state
 * (`calc-status`: the chip polls again if the edit job is still queued). Without this "Validate" refreshed only its own findings.
 */
export function refreshAfterValidation(queryClient: QueryClient, documentId: number, periodKey: number): void {
  refreshCalcIssues(queryClient, documentId);
  void queryClient.invalidateQueries({ queryKey: calcStatusKey(documentId, periodKey), exact: true });
}
