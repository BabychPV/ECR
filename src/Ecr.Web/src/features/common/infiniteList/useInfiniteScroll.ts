import { useCallback, useEffect, useState } from 'react';

/** Bottom margin: the next page is requested when this many pixels remain to the sentinel. */
export const InfiniteScrollAheadPx = 400;

/** How many pages in a row the hook takes ITSELF while the sentinel has not left the window (empty pages, a 4K screen). */
export const MaxAutoFillChain = 5;

/** After this many rows auto-fetch stops (W-3: no virtualization, `D-332`); after that — a button. */
export const MaxAutoRows = 1000;

/** What is needed from `useInfiniteQuery` (structurally compatible with `UseInfiniteQueryResult`). */
export interface InfinitePager {
  readonly hasNextPage: boolean;
  readonly isFetching: boolean;
  readonly isFetchingNextPage: boolean;
  readonly isFetchNextPageError: boolean;
  readonly error: unknown;
  readonly fetchNextPage: (options?: { cancelRefetch?: boolean }) => Promise<unknown>;
}

/** Why auto-fetch does not act: no IO, the chain is exhausted, the row ceiling is reached. */
export type AutoPause = 'unsupported' | 'chain' | 'rows' | null;

export interface InfiniteScroll {
  /** Ref callback of the sentinel node under the last row. */
  readonly sentinelRef: (node: HTMLElement | null) => void;
  readonly pause: AutoPause;
  /** The next page by a person's action (button, "Retry"); lifts the chain pause. */
  readonly loadMore: () => void;
}

/**
 * W-3 (PO decision 11.11): infinite scroll of a list.
 *
 * ⛔ The observer lives ONLY when there is no request (`!isFetching`) and there is something to fetch: on intersection it disconnects BEFORE the call, and
 * `cancelRefetch: false` returns the promise of the request already in flight — there are no duplicate requests.
 * ⚠ After each page the observer is created ANEW: the browser immediately reports the current intersection to the new one, so
 * rows that did not fill the window pull the next page themselves (the technique of `SheetTables.tsx:295-302`).
 * ⚠ The sentinel left the window — the chain starts from zero: further pages are taken by the person's scrolling.
 */
export function useInfiniteScroll(pager: InfinitePager, shown: number): InfiniteScroll {
  const [sentinel, setSentinel] = useState<HTMLElement | null>(null);
  const [streak, setStreak] = useState(0);
  const { hasNextPage, isFetching, isFetchNextPageError, fetchNextPage } = pager;

  const pause: AutoPause =
    typeof IntersectionObserver === 'undefined'
      ? 'unsupported'
      : shown >= MaxAutoRows
        ? 'rows'
        : streak >= MaxAutoFillChain
          ? 'chain'
          : null;
  const ready = hasNextPage && !isFetching && !isFetchNextPageError && pause === null;

  useEffect(() => {
    if (sentinel === null || !ready) return undefined;

    const observer = new IntersectionObserver(
      (entries) => {
        if (!entries.some((entry) => entry.isIntersecting)) {
          setStreak(0);
          return;
        }

        observer.disconnect();
        setStreak((value) => value + 1);
        void fetchNextPage({ cancelRefetch: false });
      },
      { rootMargin: `0px 0px ${String(InfiniteScrollAheadPx)}px 0px` },
    );
    observer.observe(sentinel);

    return () => observer.disconnect();
  }, [sentinel, ready, fetchNextPage]);

  const loadMore = useCallback(() => {
    setStreak(0);
    void fetchNextPage({ cancelRefetch: false });
  }, [fetchNextPage]);

  return { sentinelRef: setSentinel, pause, loadMore };
}
