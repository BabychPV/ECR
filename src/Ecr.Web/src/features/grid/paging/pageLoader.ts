import { wantedPages } from './pagedSource';

/** At most this many page requests in flight per grid (DESIGN §1). */
export const MaxInFlight = 2;
/** Neighbour prefetch waits for this long a pause in `viewportscroll` (visible pages do not wait). */
export const PrefetchIdleMs = 80;

/** Consecutive `'again'` answers for one page before it is parked like a failure. */
export const MaxAgain = 3;

export interface PageLoaderDeps {
  /**
   * Reads and stores page `n`; must honour `signal`. `'again'` - the response was dropped on purpose (an own write raced it) and
   * the page should be read again at once. `'short'` - stored, and still not all of its rows are there: the same question would get the
   * same answer, so it is asked again only after the table was read again (`tableRead`).
   */
  readonly load: (n: number, signal: AbortSignal) => Promise<void | 'again' | 'short'>;
  /** What is wanted now: the cache must not drop it. */
  readonly onWanted?: (pages: readonly number[]) => void;
  /** A read of a VISIBLE page failed (`error`), or no visible page is failed any more (`null`): the person is told. */
  readonly onFailed?: (error: unknown) => void;
  /** Whether page `n` is in the cache and fresh (stale = needs a re-read, R6). */
  readonly isLoaded: (n: number) => boolean;
}

export interface PageLoader {
  /** Visible rows `[first, last]` (from RevoGrid `viewportscroll`); `totalRows`/`pageRows` from the frame. */
  onViewport(first: number, last: number, pageRows: number, totalRows: number): void;
  /** Another frame: pages that came back short may be asked again. */
  tableRead(): void;
  /**
   * The cache changed (a page became stale or left the LRU, the frame was re-read): ask again what is still wanted, for the SAME
   * viewport - no new scroll direction, nothing aborted.
   */
  refresh(): void;
  dispose(): void;
}

/**
 * Viewport-driven page reads. ⛔ Scrolling is never blocked: nothing here awaits on the scroll path. Visible pages that are not
 * loaded are asked AT ONCE (placeholder fill = page response time, budget ≤ 200 ms), neighbours after `PrefetchIdleMs`;
 * a request for a page that left the wanted set is aborted, so a fast scroll does not queue the pages it flew past.
 */
export function createPageLoader(deps: PageLoaderDeps): PageLoader {
  const inFlight = new Map<number, AbortController>();
  let wanted: number[] = [];
  let ahead: number[] = [];
  let lastFirst: number | null = null;
  let idle: ReturnType<typeof setTimeout> | null = null;
  let disposed = false;
  // ⛔ A page whose read failed (or that a read did not make loaded) is PARKED: the slot-freed pump does not ask it again, or
  // a failing server would be asked in a tight loop. It is asked again on the next viewport or cache change (`refresh`).
  const parked = new Set<number>();
  // ⛔ Not cleared by `refresh`: storing the short page is a cache change itself, and it would be read for ever.
  const short = new Set<number>();
  const again = new Map<number, number>();

  const settle = (n: number, outcome: 'failed' | 'done' | 'again' | 'short'): void => {
    const tries = outcome === 'again' ? (again.get(n) ?? 0) + 1 : 0;
    if (outcome === 'again' && tries < MaxAgain) {
      again.set(n, tries);
      return;
    }
    again.delete(n);
    if (outcome === 'short') short.add(n);
    else if (outcome !== 'done' || !deps.isLoaded(n)) parked.add(n);
  };

  const pump = (queue: readonly number[]): void => {
    for (const n of queue) {
      if (disposed || inFlight.size >= MaxInFlight) return;
      if (inFlight.has(n) || parked.has(n) || short.has(n) || deps.isLoaded(n)) continue;
      const controller = new AbortController();
      inFlight.set(n, controller);
      void deps
        .load(n, controller.signal)
        .then(
          (result) => {
            if (controller.signal.aborted) return;
            settle(n, result ?? 'done');
            if (!wanted.some((page) => parked.has(page))) deps.onFailed?.(null);
          },
          (error: unknown) => {
            if (controller.signal.aborted) return;
            settle(n, 'failed');
            if (wanted.includes(n)) deps.onFailed?.(error);
          },
        )
        .finally(() => {
          if (inFlight.get(n) === controller) inFlight.delete(n);
          // A slot freed: the rest of what is still wanted (visible first).
          pump(idle === null ? [...wanted, ...ahead] : wanted);
        });
    }
  };

  return {
    onViewport(first, last, pageRows, totalRows) {
      const direction = lastFirst === null || first === lastFirst ? 0 : first > lastFirst ? 1 : -1;
      lastFirst = first;
      const plan = wantedPages(first, last, pageRows, totalRows, direction);
      wanted = plan.visible;
      ahead = plan.ahead;
      parked.clear();
      const keep = new Set([...wanted, ...ahead]);
      deps.onWanted?.([...keep]);
      for (const [n, controller] of inFlight) {
        if (keep.has(n)) continue;
        controller.abort();
        inFlight.delete(n);
      }
      pump(wanted);
      if (idle !== null) clearTimeout(idle);
      idle = setTimeout(() => {
        idle = null;
        pump([...wanted, ...ahead]);
      }, PrefetchIdleMs);
    },
    tableRead() {
      short.clear();
    },
    refresh() {
      parked.clear();
      pump(wanted);
      if (idle === null) pump([...wanted, ...ahead]);
    },
    dispose() {
      disposed = true;
      if (idle !== null) clearTimeout(idle);
      for (const controller of inFlight.values()) controller.abort();
      inFlight.clear();
    },
  };
}
