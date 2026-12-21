import type { QueryClient, QueryKey } from '@tanstack/react-query';
import type { JobSettleResponse, TableSliceDto } from '@/api/types';
import type { FreshAfterSettle } from '@/features/calculationIssues/refreshIssues';
import { tableStatusKey } from '@/features/documents/tableStatusKey';
import { visibleSlicesOf } from './sliceCache';
import { expandCompactSlice } from './sliceFetch';

/**
 * ✎ fx-cell-commit-3-requests (cell commit ≤ 3 requests): what the page re-read with SEPARATE requests at the end of the edit task —
 * visible slices (`GET …/compact`), the calculation issues list (`calculation-issues`), table state (`tables/status`) — `settle`
 * reads on the server itself, after the task ends, and returns in the same response.
 *
 * ⚠ Only what is MOUNTED and visible now is requested (what invalidation would re-read); what the response did not cover is re-read
 * as before (`settleRecalculation`).
 */

/** Maximum slices in one `settle` response (`DocumentAfterSaveController.MaxSettleTables`). */
export const MaxSettleTables = 8;

/** What was asked in `settle`. */
export interface SettleAsked {
  /** Tail of the request string (`&tables=…&issues=true…`), empty — nothing beyond the task state. */
  readonly query: string;
  /** Cache key of the issues list that was requested; `null` — not requested. */
  readonly issuesKey: QueryKey | null;
  /** Whether the table state was requested. */
  readonly tableStatus: boolean;
  /** Requested slices → counter of changes to their data in the cache at the moment of the request (review #1166: a write without a task between the read and the response). */
  readonly sliceUpdates: ReadonlyMap<number, number>;
}

/** `settle` response, ready for the cache. */
export interface SettleFresh extends FreshAfterSettle {
  /** Slices (expanded from the compact form); `null` — the server did not return them (the task wrote nothing or they were not requested). */
  readonly slices: readonly TableSliceDto[] | null;
  /** `SettleAsked.sliceUpdates` of the request that brought `slices`. */
  readonly sliceUpdates: ReadonlyMap<number, number>;
}

/**
 * Active document issues list for the period — when there is ONE (original or one copy, month or year); several different ones —
 * `null`: nothing to request, they are re-read as before.
 */
function activeIssuesKey(queryClient: QueryClient, documentId: number, periodKey: number): QueryKey | null {
  const keys = queryClient
    .getQueryCache()
    .findAll({
      predicate: (query) =>
        query.isActive() &&
        query.queryKey[0] === 'document' &&
        query.queryKey[1] === documentId &&
        (query.queryKey[3] === 'calculation-issues' || query.queryKey[3] === 'calculation-issues-year'),
    })
    .map((query) => query.queryKey);
  // ✎ ux-b48-commit-requests: a "year" document keeps a monthly key (table tree) and a yearly one (Issues) of THE SAME period and copy side by side —
  // we request the yearly one (the full year list); the monthly stays out of the response (`refreshCalcIssues` will re-read it after a pause in edits).
  const first = keys.find((key) => key[3] === 'calculation-issues-year') ?? keys[0];
  if (first === undefined) return null;
  const sameScope = (key: QueryKey): boolean => key[2] === first[2] && key[4] === first[4];
  if (!keys.every(sameScope) || first[2] !== periodKey) return null;
  const copy = first[4];

  return copy === null || typeof copy === 'number' ? first : null;
}

/** What to request in `settle` of a document edit task for a period. */
export function settleQueryOf(queryClient: QueryClient, documentId: number, periodKey: number): SettleAsked {
  const parts: string[] = [];
  const sliceUpdates = visibleSlicesOf(queryClient, documentId, periodKey, MaxSettleTables);
  for (const id of sliceUpdates.keys()) parts.push(`tables=${String(id)}`);
  const issuesKey = activeIssuesKey(queryClient, documentId, periodKey);
  if (issuesKey !== null) {
    parts.push('issues=true');
    if (typeof issuesKey[4] === 'number') parts.push(`sheetCopyId=${String(issuesKey[4])}`);
    if (issuesKey[3] === 'calculation-issues-year') parts.push('year=true');
  }
  const tableStatus = queryClient.getQueryCache().find({ queryKey: tableStatusKey(documentId, periodKey), exact: true })?.isActive() === true;
  if (tableStatus) parts.push('tableStatus=true');

  return { query: parts.map((part) => `&${part}`).join(''), issuesKey, tableStatus, sliceUpdates };
}

/** `settle` response → what will go into the cache (only what was requested). */
export function freshOfSettle(settled: JobSettleResponse, asked: SettleAsked, periodKey: number): SettleFresh {
  return {
    slices: settled.slices == null ? null : settled.slices.map(expandCompactSlice),
    sliceUpdates: asked.sliceUpdates,
    issues: asked.issuesKey !== null && settled.calculationIssues != null ? { key: asked.issuesKey, data: settled.calculationIssues } : null,
    tableStatus: asked.tableStatus && settled.tableStatus != null ? { periodKey, data: settled.tableStatus } : null,
  };
}
