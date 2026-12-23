import { useInfiniteQuery, type InfiniteData, type UseInfiniteQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

// Apart from `api.ts`: only the History panel reads the sheet log, and it brings the paged queries with it (grid chunk budget).

/** Row of the sheet action log (a cell edit by a person or a process action); the type comes from the generated schema. */
export type SheetActivityItem = components['schemas']['SheetActivityItem'];

/** Page of the sheet action log. */
export type SheetActivityPage = components['schemas']['SheetActivityPage'];

/** Page size of the sheet log in the History panel. */
export const SheetActivityPageSize = 50;

/**
 * Log of actions on a sheet for a period (History panel, "Sheet log" mode): value edits by people and process actions with
 * a comment, newest first, keyset by 50.
 *
 * ⚠ The key is under the prefix `['document', id, period]`: any workflow action (`SheetActions`) resets it,
 * so a rejection just made appears in the log without a link between components.
 *
 * @param includeSystem add system value changes (recalculation, integration); by default only human actions.
 * @param enabled the request is made only when the panel shows this mode.
 */
export function useSheetActivity(
  documentId: number,
  sheetDefId: number,
  periodKey: number,
  includeSystem: boolean,
  enabled: boolean,
  year = false,
): UseInfiniteQueryResult<InfiniteData<SheetActivityPage, string | null>> {
  return useInfiniteQuery({
    // ✎ LAND-YEAR L7b: `year` — the log of every month of the year merged by time, each row with its `periodKey`
    // (a `YearWithMonthColumns` document); without it the key and the URL are as before.
    queryKey: year
      ? ['document', documentId, periodKey, 'sheet-activity', sheetDefId, includeSystem, 'year']
      : ['document', documentId, periodKey, 'sheet-activity', sheetDefId, includeSystem],
    queryFn: ({ pageParam }: { pageParam: string | null }) =>
      apiFetch<SheetActivityPage>(
        `/api/v1/documents/${String(documentId)}/sheets/${String(sheetDefId)}/activity`
          + `?periodKey=${String(periodKey)}&includeSystem=${String(includeSystem)}&limit=${String(SheetActivityPageSize)}`
          + (year ? '&year=true' : '')
          + (pageParam === null ? '' : `&cursor=${encodeURIComponent(pageParam)}`),
      ),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.nextCursor ?? null,
    enabled,
  });
}
