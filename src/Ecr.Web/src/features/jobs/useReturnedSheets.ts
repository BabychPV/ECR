import { useInfiniteQuery, type UseInfiniteQueryResult, type InfiniteData } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

export type ReturnedSheets = components['schemas']['ReturnedSheetsDto'];
export type ReturnedSheetItem = components['schemas']['ReturnedSheetItemDto'];

/** Page size: the drawer shows the start of the list, the rest via the «Показати ще» button. */
export const ReturnedSheetsPageSize = 50;

/** Polling while the drawer is open: another person returns. When closed, only on focus. */
const OpenedPollMs = 60_000;

/** Freshness while the drawer is closed (the button counter): no more than once a minute, except for workflow actions. */
const ClosedStaleMs = 60_000;

/**
 * ✎ D-449: «Повернуто на доопрацювання» - sheets that an approver returned and that I am working on
 * (`GET /api/v1/me/returned-sheets`).
 *
 * ⛔ Whose task it is is decided by the server (document owner or a participant with Write/Submit granted, visible sheet); the client does not
 * filter. A resubmission removes the row on the server; here there is only a refetch (the key is reset by `SheetActions`).
 * ⚠ The key `['returned-sheets', 'mine']` is shared by the drawer block and the button counter: one request for both.
 */
export function useReturnedSheets(opened: boolean): UseInfiniteQueryResult<InfiniteData<ReturnedSheets, string | null>> {
  return useInfiniteQuery({
    queryKey: ['returned-sheets', 'mine'],
    initialPageParam: null as string | null,
    queryFn: ({ pageParam }) =>
      apiFetch<ReturnedSheets>(
        `/api/v1/me/returned-sheets?limit=${String(ReturnedSheetsPageSize)}${
          pageParam === null ? '' : `&cursor=${encodeURIComponent(pageParam)}`
        }`,
      ),
    getNextPageParam: (last) => last.nextCursor ?? undefined,
    refetchOnWindowFocus: true,
    refetchInterval: opened ? OpenedPollMs : false,
    // ✎ D-449: the same key is read by the "My tasks" button counter in the header of EVERY route. Drawer closed: fresh
    // 60 s, no polling: refetch only on window focus (if 60 s have passed) and after workflow actions
    // (`SheetActions.refresh` resets the key). Navigating between routes makes no new request. Open: polling.
    staleTime: opened ? 0 : ClosedStaleMs,
  });
}

/** All loaded rows in a row (server order: oldest returns first). */
export function returnedSheetItems(data: InfiniteData<ReturnedSheets, string | null> | undefined): readonly ReturnedSheetItem[] {
  return data?.pages.flatMap((page) => page.items) ?? [];
}
