import { useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import { fetchSubmissionTarget, submissionTargetKey, type MonthColumnStatus } from '@/features/workflow/api';

/*
 * ⚠ A separate module, not `features/workflow/api.ts`: it is read only by the grid chunk, while `api.ts` sits in the
 * `DocumentPage` route chunk (budget `D-132`, 250 KB gzip).
 */

/** Month-column state marked in the header (D-441): submitted or approved. */
export type MarkedMonthStatus = 'Submitted' | 'Approved';

/**
 * Statuses of month columns of ONE table: column code → `Submitted`/`Approved` (D-441).
 *
 * ⚠ Only READS the response that the actions row (`useSheetActions`) has already requested: `enabled: false`, so the grid does not
 * make its own request per table, but updates together with the cache after a workflow action.
 * Draft and rejected are not marked — a column without a mark is exactly "not submitted yet".
 */
export function useMonthColumnStatuses(
  documentId: number,
  sheetDefId: number | undefined,
  periodKey: number,
  tableDefId: number,
  sheetCopyId: number | null = null,
): ReadonlyMap<string, MarkedMonthStatus> {
  const { data } = useQuery({
    queryKey: submissionTargetKey(documentId, sheetDefId ?? 0, periodKey, sheetCopyId),
    queryFn: () => fetchSubmissionTarget(documentId, sheetDefId ?? 0, periodKey, sheetCopyId),
    enabled: false,
  });

  // ⚠ A response without a list (empty body, older server) — columns without marks, not a grid crash.
  return useMemo(
    () => markedMonthColumns(Array.isArray(data?.monthColumns) ? data.monthColumns : undefined, tableDefId),
    [data, tableDefId],
  );
}

/** Whether some month of a year sheet is submitted, whichever month is opened; the same response, no request of its own. */
export function useAnyMonthSubmitted(documentId: number, sheetDefId: number, periodKey: number, sheetCopyId: number | null): boolean {
  const { data } = useQuery({
    queryKey: submissionTargetKey(documentId, sheetDefId, periodKey, sheetCopyId),
    queryFn: () => fetchSubmissionTarget(documentId, sheetDefId, periodKey, sheetCopyId),
    enabled: false,
  });

  return Array.isArray(data?.monthColumns) && data.monthColumns.some((month) => month.sheetStatus === 'Submitted');
}

/**
 * State of the sheet in a month of the year, from the same response; `undefined` - not known. F337: the state of the page is that of its first
 * month, and a table of source events may show another one.
 */
export function useSheetStateOfMonth(
  documentId: number,
  sheetDefId: number | undefined,
  periodKey: number,
  sheetCopyId: number | null,
): (month: number) => string | undefined {
  const { data } = useQuery({
    queryKey: submissionTargetKey(documentId, sheetDefId ?? 0, periodKey, sheetCopyId),
    queryFn: () => fetchSubmissionTarget(documentId, sheetDefId ?? 0, periodKey, sheetCopyId),
    enabled: false,
  });

  return (month) =>
    Array.isArray(data?.monthColumns) ? data.monthColumns.find((column) => column.periodKey === month)?.sheetStatus : undefined;
}

/** Column month: number 1..12 and the period it corresponds to. */
export interface MonthOfColumn {
  readonly monthNumber: number;
  readonly periodKey: number;
}

/**
 * ✎ 12.11 (the person): the month of each month column of ONE table — so that Issues names closed months by name
 * ("January, April and July"), not by column headers. The same response as in `useMonthColumnStatuses`
 * (`enabled: false`, no new request); no response yet — empty (a column without a month = the slice's month).
 */
export function useMonthColumnMonths(
  documentId: number,
  sheetDefId: number | undefined,
  periodKey: number,
  tableDefId: number,
  sheetCopyId: number | null = null,
): ReadonlyMap<string, MonthOfColumn> {
  const { data } = useQuery({
    queryKey: submissionTargetKey(documentId, sheetDefId ?? 0, periodKey, sheetCopyId),
    queryFn: () => fetchSubmissionTarget(documentId, sheetDefId ?? 0, periodKey, sheetCopyId),
    enabled: false,
  });

  return useMemo(
    () => monthColumnsOf(Array.isArray(data?.monthColumns) ? data.monthColumns : undefined, tableDefId),
    [data, tableDefId],
  );
}

/** Column code → month for one table. */
export function monthColumnsOf(
  months: readonly MonthColumnStatus[] | undefined,
  tableDefId: number,
): ReadonlyMap<string, MonthOfColumn> {
  const result = new Map<string, MonthOfColumn>();
  for (const month of months ?? []) {
    if (month.tableDefId === tableDefId) result.set(month.columnCode, { monthNumber: month.monthNumber, periodKey: month.periodKey });
  }

  return result;
}

/** Column code → `Submitted`/`Approved` for one table. */
export function markedMonthColumns(
  months: readonly MonthColumnStatus[] | undefined,
  tableDefId: number,
): ReadonlyMap<string, MarkedMonthStatus> {
  const marked = new Map<string, MarkedMonthStatus>();
  for (const month of months ?? []) {
    if (month.tableDefId !== tableDefId) continue;
    if (month.sheetStatus === 'Submitted' || month.sheetStatus === 'Approved') marked.set(month.columnCode, month.sheetStatus);
  }

  return marked;
}
