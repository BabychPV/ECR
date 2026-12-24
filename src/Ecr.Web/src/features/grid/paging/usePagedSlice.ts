import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { QueryObserver, useQuery, useQueryClient, type Query, type UseQueryResult } from '@tanstack/react-query';
import { queryKeys, sliceAddressOf, slicePartOf } from '@/api/queryKeys';
import type { TableSliceDto } from '@/api/types';
import { keepWanted, KeyedView, loadedPages, missedWhileHidden, oldestReadAt, outdatedReadAt, pageEntriesOf, rowsLoaded, storePage, touchPages, writeCountOf, type SliceAddress } from './pageCache';
import { fetchRowsPage, type SliceFrame, type SlicePage } from './pageFetch';
import { composeSlice, composeView } from './pagedSource';
import { createPageLoader, type PageLoader } from './pageLoader';
import { frameQueryOptions } from './pagedRows';
import { sliceReadAt } from '../sliceReadTime';

/** Rows assumed visible until the grid reports its first viewport (two screens of a `70vh` dense grid). */
export const FirstViewportRows = 60;

/** The frozen order of a server query (`useServerQuery`): the grid shows these rows, read by key. */
export interface QueryView {
  /** `ViewPrefix` + the number of the Apply. */
  readonly token: string;
  readonly order: readonly string[];
  /** Keys the server no longer has: they leave the order. */
  readonly onGone: (rowKeys: readonly string[]) => void;
}

export interface PagedSlice {
  /** The `'frame'` query: pending/error/refetch of the TABLE (a page read failing only leaves its placeholders). */
  readonly frame: UseQueryResult<SliceFrame>;
  /** Full-length slice for the grid: loaded rows at their positions, `PlaceholderRow` elsewhere (owner decision 21.12). */
  readonly data: TableSliceDto | undefined;
  /** The rows of `options.view` in its order (placeholders for those not loaded); `undefined` - no view. */
  readonly view: TableSliceDto | undefined;
  /** Every row is loaded and fresh: what the whole slice used to be (local totals and filters are exact only then). */
  readonly complete: boolean;
  /** A row in view still shows what it had before the table was re-read: its own page has not come yet. */
  readonly outdated: boolean;
  /** When the read of the rows in view began, of the oldest of them (`sliceReadTime`); `null` - the table is not read yet. */
  readonly readAt: number | null;
  /** Visible rows `[first, last]`: natural positions, in a view - positions of its order (RevoGrid `viewportscroll`). */
  readonly onViewport: (first: number, last: number) => void;
}

/**
 * DESIGN-doc-server-paging §1/§6: the table as frame + pages instead of one `['table-slice', inst, period]` entry.
 *
 * ⛔ The length comes from the frame only (R7). Pages are written by the loader (`rows?from&count&rowset`) and read here through
 * a query-cache subscription; they have no observers of their own, so prefix invalidation (`refetchType: 'active'`) re-reads the
 * frame and only MARKS pages stale - the loader then re-reads the visible ones, off-screen ones wait for scroll-back (R6).
 */
export function usePagedSlice(
  documentId: number,
  tableInstanceId: number,
  periodKey: number,
  options: { readonly hidden?: boolean; readonly view?: QueryView | null } = {},
): PagedSlice {
  // ⛔ C1-01/X2-05: a hidden grid (`display: none`) reads no pages: pages marked stale while it is hidden are re-read when it is
  // shown (the frame itself is re-read on show when an invalidation was missed: `missedWhileHidden` below).
  const hidden = options.hidden === true;
  const hiddenRef = useRef(hidden);
  hiddenRef.current = hidden;
  const view = options.view ?? null;
  const viewRef = useRef(view);
  viewRef.current = view;
  const client = useQueryClient();
  const at = useMemo<SliceAddress>(() => ({ tableInstanceId, periodKey }), [tableInstanceId, periodKey]);
  const frameState = () => client.getQueryState(queryKeys.slices.frame(tableInstanceId, periodKey));
  const frame = useQuery(frameQueryOptions(client, documentId, at));
  const frameData = frame.data;
  const frameRef = useRef(frameData);
  frameRef.current = frameData;

  // Page entries of this table changed (stored, stale, evicted): recompose. Coalesced to one render per task.
  const [pagesVersion, setPagesVersion] = useState(0);
  useEffect(() => {
    let scheduled = false;
    // ⛔ An entry nobody observes is collected five minutes after it was written, also from under the reader: the rows turned grey and
    // were read again, in every idle tab. A disabled observer holds it while the grid is mounted and never makes it «active» (an
    // invalidation must not read pages by itself; the entry keeps its own options); then the five minutes run. Rows read by key are not held: they are not on the screen.
    const held = new Map<Query, () => void>();
    const isOwn = (query: Query): boolean => {
      if (slicePartOf(query.queryKey) !== 'page') return false;
      const address = sliceAddressOf(query.queryKey);
      return address?.tableInstanceId === at.tableInstanceId && address.periodKey === at.periodKey;
    };
    const hold = (query: Query): void => {
      if (query.queryKey[4] === KeyedView || held.has(query)) return;
      held.set(query, new QueryObserver(client, { ...query.options, queryKey: query.queryKey, enabled: false }).subscribe(() => undefined));
    };
    const cache = client.getQueryCache();
    cache.getAll().filter(isOwn).forEach(hold);
    const unsubscribe = cache.subscribe((event) => {
      if (event.type !== 'added' && event.type !== 'removed' && event.type !== 'updated') return;
      if (!isOwn(event.query)) return;
      if (event.type === 'removed') {
        const release = held.get(event.query);
        held.delete(event.query);
        release?.();
      } else {
        hold(event.query);
      }
      if (scheduled) return;
      scheduled = true;
      queueMicrotask(() => {
        scheduled = false;
        setPagesVersion((version) => version + 1);
      });
    });

    return () => {
      unsubscribe();
      for (const release of held.values()) release();
      held.clear();
      keepWanted(client, at, '', null);
    };
  }, [client, at]);

  // Grey rows that do not come are said, with a retry; the message goes when they are read and with the grid (lazy: only after a failure).
  const failureShown = useRef(false);
  const tellFailed = useRef((_error: unknown): void => undefined);
  useEffect(() => {
    const id = `page-failed-${String(at.tableInstanceId)}-${String(at.periodKey)}`;
    const tell = (error: unknown): void => {
      if ((error === null) !== failureShown.current) return;
      failureShown.current = error !== null;
      void import('./serverQuery').then((module) => module.tellPageFailed(id, error, failureShown, () => loaderRef.current?.refresh()));
    };
    tellFailed.current = tell;
    return () => {
      tellFailed.current = () => undefined;
      tell(null);
    };
  }, [at]);

  // ⛔ The loader is created by the effect that disposes it, never by `useMemo`: StrictMode (dev, the e2e stand) and a reconnected
  // subtree run the effect cleanup and then the effect again on the SAME render - a memoised loader stayed disposed and no page
  // was ever read again (placeholders forever).
  const makeLoader = useCallback(
    (): PageLoader =>
      createPageLoader({
        isLoaded: (n) => {
          const current = frameRef.current;
          if (current === undefined) return true;
          // The table itself is being re-read: it writes (or marks stale) the pages; what is still missing after it lands is
          // asked then (the frame change below), not twice now.
          const state = frameState();
          if (state?.fetchStatus === 'fetching') return true;
          const inView = viewRef.current;
          if (inView !== null) {
            // The view's order is its own: a page is there when every row of it is loaded, whichever page brought it.
            return rowsLoaded(client, at, inView.order.slice(n * current.pageRows, (n + 1) * current.pageRows), state?.isInvalidated === true);
          }
          const entry = loadedPages(client, at, current.rowsetToken).get(n);
          if (entry === undefined || !entry.complete) return false;
          // ⛔ R6: a stale page is re-read only after its TABLE was re-read (the frame is fresh again). A table marked stale without a
          // request (`refetchType: 'none'` - only another period was recalculated, a hidden grid) keeps showing its rows: the re-read
          // waits for the frame's own (show, remount, refresh), as the whole-slice entry did before paging.
          return !entry.stale || state?.isInvalidated === true;
        },
        onFailed: (error) => tellFailed.current(error),
        onWanted: (pages) => {
          const token = viewRef.current?.token ?? frameRef.current?.rowsetToken ?? '';
          keepWanted(client, at, token, pages);
          touchPages(client, at, token, pages);
        },
        load: async (n, signal) => {
          const current = frameRef.current;
          if (current === undefined) return;
          if (viewRef.current !== null) {
            const asked = viewRef.current;
            const { readViewPage } = await import('./byKeys');
            return readViewPage(client, documentId, at, asked, n, current.pageRows, signal);
          }
          const before = writeCountOf(client, at);
          const dto = await fetchRowsPage(documentId, at.tableInstanceId, n * current.pageRows, current.pageRows, current.rowsetToken, signal);
          // ⛔ G1-01: an own write (PATCH, colour, rowset change) landed while this page was read - its rows may predate it. The
          // page is not stored; it stays wanted and is read again (the loader asks for what is still missing when a slot frees).
          if (signal.aborted) return undefined;
          if (writeCountOf(client, at) !== before && dto.rowsetChanged !== true) return 'again';
          storePage(client, at, dto);
          // Against the frame as this answer left it (it may have changed the length and the order).
          return loadedPages(client, at, dto.rowsetToken).get(n)?.complete === true ? undefined : 'short';
        },
      }),
    // Another view - another loader: its page numbers mean other rows.
    [client, at, documentId, view?.token],
  );
  const lengthOf = (current: SliceFrame): number => viewRef.current?.order.length ?? current.totalRows;
  const loaderRef = useRef<PageLoader | null>(null);
  const viewport = useRef<{ first: number; last: number }>({ first: 0, last: FirstViewportRows - 1 });
  useEffect(() => {
    const created = makeLoader();
    loaderRef.current = created;
    // A new loader (another table, or the effect re-run) gets the current viewport at once.
    const current = frameRef.current;
    if (current !== undefined && !hiddenRef.current) {
      created.onViewport(viewport.current.first, viewport.current.last, current.pageRows, lengthOf(current));
    }
    return () => {
      created.dispose();
      if (loaderRef.current === created) loaderRef.current = null;
    };
  }, [makeLoader]);

  /** When the oldest row in view was read whose page is behind its table; `null` - none is. */
  const findOutdated = (): number | null => {
    const current = frameRef.current;
    if (current === undefined || frameState()?.isInvalidated === true) return null;
    const { first, last } = viewport.current;
    const inView = viewRef.current;
    if (inView === null) {
      const [from, to] = [Math.floor(first / current.pageRows), Math.floor(last / current.pageRows)];
      return oldestReadAt([...loadedPages(client, at, current.rowsetToken)].flatMap(([n, entry]) => (entry.stale && n >= from && n <= to ? [entry.page] : [])));
    }
    return outdatedReadAt(client, at, inView.order.slice(first, last + 1));
  };
  // Asked in the render itself (a new frame and its old pages are one moment, not two paints); scrolling has no render of its own,
  // so there a changed answer brings one.
  const outdatedAt = findOutdated();
  const [, renderAgain] = useState(0);
  const checkRef = useRef((): void => undefined);
  checkRef.current = () => {
    if (findOutdated() !== outdatedAt) renderAgain((n) => n + 1);
  };

  const onViewport = useCallback(
    (first: number, last: number) => {
      viewport.current = { first, last };
      checkRef.current();
      const current = frameRef.current;
      if (current === undefined || hiddenRef.current) return;
      loaderRef.current?.onViewport(first, last, current.pageRows, lengthOf(current));
    },
    [],
  );

  // The frame changed (open, re-read, another rowset or length) or the grid was shown: the same viewport against the frame.
  // ⛔ C1-01/X2-05: shown again after an invalidation it MISSED while hidden - the table is re-read first (`missedWhileHidden`; its
  // pages are written or marked stale by that read, the frame change brings the loader here again).
  const wasHidden = useRef(hidden);
  const { refetch: refetchFrame } = frame;
  const readFrame = useRef(frameData);
  useEffect(() => {
    if (readFrame.current !== frameData) {
      readFrame.current = frameData;
      loaderRef.current?.tableRead();
    }
    const shownNow = wasHidden.current && !hidden;
    wasHidden.current = hidden;
    if (hidden) return;
    if (shownNow && missedWhileHidden(client, at)) {
      void refetchFrame();
      return;
    }
    if (frameData === undefined) return;
    loaderRef.current?.onViewport(viewport.current.first, viewport.current.last, frameData.pageRows, lengthOf(frameData));
    // `view?.order`: a row added to or gone from the view changes what its pages hold.
  }, [frameData, view?.order, hidden, client, at, refetchFrame]);

  // A page became stale or left the cache: ask again for what the viewport still needs (no request when all is loaded).
  useEffect(() => {
    if (pagesVersion > 0 && !hiddenRef.current) loaderRef.current?.refresh();
  }, [pagesVersion]);

  const composed = useMemo(() => {
    if (frameData === undefined) return { data: undefined, complete: false };
    const entries = loadedPages(client, at, frameData.rowsetToken);
    const pages = new Map<number, SlicePage>();
    // A table stale without a request shows (and sums) what it has, as before paging; stale pages of a re-read table do not count.
    const tableStale = frameState()?.isInvalidated === true;
    const pageCount = frameData.totalRows === 0 ? 0 : Math.ceil(frameData.totalRows / frameData.pageRows);
    let fresh = 0;
    for (const [n, entry] of entries) {
      pages.set(n, entry.page);
      // A table of one page is all there also while it is re-read: its totals row does not blink.
      if ((!entry.stale || tableStale || pageCount === 1) && entry.complete) fresh += 1;
    }

    return { data: composeSlice(frameData, pages), complete: fresh >= pageCount };
    // `pagesVersion` is the cache revision of this table's pages.
  }, [frameData, pagesVersion, client, at]);

  const order = view?.order;
  const token = view?.token;
  const shown = useMemo(() => {
    if (frameData === undefined || order === undefined) return undefined;
    // The view's own pages last: read latest.
    const entries = pageEntriesOf(client, at);
    const own = entries.filter((entry) => entry.queryKey[4] === token);

    return composeView(frameData, order, [...entries.filter((entry) => entry.queryKey[4] !== token), ...own].map((entry) => entry.page));
  }, [frameData, order, token, pagesVersion, client, at]);

  return { frame, data: composed.data, view: shown, complete: composed.complete, outdated: outdatedAt !== null, readAt: outdatedAt ?? (frameData === undefined ? null : sliceReadAt(frameData.slice)), onViewport };
}
