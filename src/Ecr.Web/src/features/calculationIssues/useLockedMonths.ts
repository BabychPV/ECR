import { useMemo } from 'react';
import { useQueries } from '@tanstack/react-query';
import type { DocumentTableDto } from '@/api/types';
import { fetchSubmissionTarget, submissionTargetKey, type MonthColumnStatus, type SubmissionTarget } from '@/features/workflow/api';
import { lockedMonthKey, lockedMonthNumberKey } from './lockedMonths';

/**
 * ✎ integ-required-inputs-submit-gap AC-3: months locked by the workflow (the sheet for the period is SUBMITTED or APPROVED) —
 * keys `lockedMonthKey` / `lockedMonthNumberKey`. The source is the same `GET …/submission-target` that the actions row and grid read
 * (`monthColumns[].sheetStatus`; the cache key is shared). `enabled` — only the annual layout (there are no monthly columns otherwise);
 * no response (loading, failure, older server) — we hide nothing.
 */
export function useLockedMonths(documentId: number, periodKey: number, enabled: boolean, tables: readonly DocumentTableDto[]): ReadonlySet<string> {
  const sheets = useMemo(() => {
    const byKey = new Map<string, { sheetDefId: number; copyId: number | null }>();
    for (const table of tables) {
      const copyId = table.sheetCopyId ?? null;
      byKey.set(`${String(table.sheetDefId)}|${String(copyId)}`, { sheetDefId: table.sheetDefId, copyId });
    }

    return [...byKey.values()];
  }, [tables]);

  const targets = useQueries({
    queries: sheets.map(({ sheetDefId, copyId }) => ({
      queryKey: submissionTargetKey(documentId, sheetDefId, periodKey, copyId),
      // ✎ perf-live-doc96: all sheets of one tick — ONE batch request (`fetchSubmissionTarget`), so the background queue (≤ 2
      // requests, login-docopen-speed) is no longer needed here: it stretched 20 requests into a ~2.8 s tail.
      queryFn: () => fetchSubmissionTarget(documentId, sheetDefId, periodKey, copyId),
      enabled,
      retry: false,
    })),
    combine: dataOfResults,
  });

  return useMemo(() => lockedMonthsOf(targets), [targets]);
}

/** Request data (`useQueries.combine`): a module-level function — a stable reference. */
function dataOfResults(results: readonly { readonly data?: SubmissionTarget | undefined }[]): (SubmissionTarget | null)[] {
  return results.map((result) => result.data ?? null);
}

/** Submitted or approved — the month is locked by the workflow (draft and rejected are not: warnings come back there). */
export function isLockedByWorkflow(status: string): boolean {
  return status === 'Submitted' || status === 'Approved';
}

/** Keys of locked months from the `submission-target` responses (a response without a list is skipped). */
export function lockedMonthsOf(targets: readonly (Pick<SubmissionTarget, 'monthColumns'> | null)[]): ReadonlySet<string> {
  const locked = new Set<string>();
  for (const target of targets) {
    const months: readonly MonthColumnStatus[] = Array.isArray(target?.monthColumns) ? target.monthColumns : [];
    for (const month of months) {
      if (!isLockedByWorkflow(month.sheetStatus)) continue;
      locked.add(lockedMonthKey(month.tableDefId, month.periodKey));
      locked.add(lockedMonthNumberKey(month.tableDefId, month.monthNumber));
    }
  }

  return locked;
}
