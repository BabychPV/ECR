import { useInfiniteQuery, type UseInfiniteQueryResult, type InfiniteData } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { monthQuery } from '@/shared/documentMonth';

export type ApprovalQueue = components['schemas']['ApprovalQueueDto'];
export type ApprovalQueueItem = components['schemas']['ApprovalQueueItemDto'];

/** Page size: the drawer shows the start of the queue, the rest via the "Show more" button. */
export const ApprovalQueuePageSize = 50;

/** Polling while the drawer is open: the submission is made by another person. When closed — only on focus. */
const OpenedPollMs = 60_000;

/** Freshness while the drawer is closed (the button counter): no more than once a minute, except for workflow actions. */
const ClosedStaleMs = 60_000;

/**
 * The "Awaiting approval" queue: sheets that the caller can approve now (`GET /api/v1/me/approval-queue`).
 *
 * ⛔ There is no separate `canApprove`: the server has already filtered by permissions, the step role and the "not submitted by oneself" guarantee.
 * ⚠ A page may be shorter than `limit` with a non-empty `nextCursor` - the only sign of continuation is the cursor.
 * The cursor is opaque; 422 `approvalQueueCursorInvalid` is handled by the common error view (re-request from the start).
 */
export function useApprovalQueue(opened: boolean): UseInfiniteQueryResult<InfiniteData<ApprovalQueue, string | null>> {
  return useInfiniteQuery({
    queryKey: ['approval-queue', 'mine'],
    initialPageParam: null as string | null,
    queryFn: ({ pageParam }) =>
      apiFetch<ApprovalQueue>(
        `/api/v1/me/approval-queue?limit=${String(ApprovalQueuePageSize)}${
          pageParam === null ? '' : `&cursor=${encodeURIComponent(pageParam)}`
        }`,
      ),
    getNextPageParam: (last) => last.nextCursor ?? undefined,
    refetchOnWindowFocus: true,
    refetchInterval: opened ? OpenedPollMs : false,
    // ✎ D-449: the same key is read by the "My tasks" button counter in the header of EVERY route. Closed drawer: fresh for
    // 60 s, no polling - a re-request only on window focus (if 60 s have passed) and after workflow actions
    // (`SheetActions.refresh` resets the key). Navigating between routes makes no new request. Open - polling.
    staleTime: opened ? 0 : ClosedStaleMs,
  });
}

/** All loaded queue rows in sequence (server order: the oldest submissions first). */
export function approvalQueueItems(data: InfiniteData<ApprovalQueue, string | null> | undefined): readonly ApprovalQueueItem[] {
  return data?.pages.flatMap((page) => page.items) ?? [];
}

/**
 * A link to a document sheet: period and sheet are in the address (FR-14.29), otherwise a different sheet would open.
 * ✎ D-449: the same link is used by the "Returned for rework" block - hence only three fields, not a queue row.
 */
export function approvalQueueHref(
  item: Pick<ApprovalQueueItem, 'documentId' | 'periodKey' | 'sheetCode'>,
  options: { readonly decide?: boolean } = {},
): string {
  const base = `/documents/${String(item.documentId)}?${monthQuery(item.periodKey)}&sheet=${encodeURIComponent(item.sheetCode)}`;

  // ✎ D-6: a document with a "year" layout normalizes `?periodKey` to the anchor, while the queue speaks of a SPECIFIC month —
  // `decide` carries it separately (SheetActions makes it the target of "Approve"). For other documents the parameter is ignored.
  return options.decide === true ? `${base}&decide=${String(item.periodKey)}` : base;
}
