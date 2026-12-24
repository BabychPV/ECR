import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { queryKeys } from '@/api/queryKeys';
import { loadedPages, storeOpened, storePage } from '../pageCache';
import { pageOf, type SliceFrame } from '../pageFetch';
import { composeSlice, isPlaceholderRow, wantedPages } from '../pagedSource';
import { createPageLoader, MaxInFlight, PrefetchIdleMs } from '../pageLoader';
import { At, client, frameOf, pageDto } from './paging.fixtures';

const ServerMs = 200;

describe('wantedPages (DESIGN §1 prefetch)', () => {
  it('visible pages, ±1 around them and one more in the scroll direction', () => {
    expect(wantedPages(250, 290, 100, 1000, 1)).toEqual({ visible: [2], ahead: [3, 1, 4] });
    expect(wantedPages(250, 290, 100, 1000, -1)).toEqual({ visible: [2], ahead: [1, 3, 0] });
    expect(wantedPages(0, 40, 100, 1000, 0)).toEqual({ visible: [0], ahead: [1] });
    expect(wantedPages(990, 999, 100, 1000, 1)).toEqual({ visible: [9], ahead: [8] });
  });
});

describe('createPageLoader', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  function harness() {
    const c = client();
    const frame = frameOf(10_000, 100);
    storeOpened(c, At, frame, pageOf(frame, pageDto(0, 100, 10_000)));
    const started: number[] = [];
    const aborted: number[] = [];
    let inFlight = 0;
    let peak = 0;
    const loader = createPageLoader({
      isLoaded: (n) => {
        const entry = loadedPages(c, At, 't1').get(n);
        return entry !== undefined && !entry.stale && entry.complete;
      },
      load: (n, signal) =>
        new Promise<void>((resolve, reject) => {
          started.push(n);
          peak = Math.max(peak, ++inFlight);
          const timer = setTimeout(() => {
            inFlight -= 1;
            storePage(c, At, pageDto(n * 100, 100, 10_000));
            resolve();
          }, ServerMs);
          signal.addEventListener('abort', () => {
            clearTimeout(timer);
            inFlight -= 1;
            aborted.push(n);
            reject(new Error('aborted'));
          });
        }),
    });
    const rowAt = (i: number) => {
      const shownFrame = c.getQueryData<SliceFrame>(queryKeys.slices.frame(At.tableInstanceId, At.periodKey))!;
      return composeSlice(shownFrame, new Map([...loadedPages(c, At, 't1')].map(([n, e]) => [n, e.page]))).rows[i];
    };
    return { loader, started, aborted, peak: () => peak, rowAt, c };
  }

  it('AC-P: a jump to the end fills the visible placeholders within 0.2 s against a 200 ms server; scrolling is not blocked', async () => {
    const { loader, rowAt } = harness();
    const t0 = Date.now();
    // Returns synchronously: the scroll path never awaits.
    expect(loader.onViewport(9_960, 9_999, 100, 10_000)).toBeUndefined();
    expect(isPlaceholderRow(rowAt(9_999))).toBe(true);

    await vi.advanceTimersByTimeAsync(ServerMs);

    expect(isPlaceholderRow(rowAt(9_999))).toBe(false);
    expect(Date.now() - t0).toBeLessThanOrEqual(200);
    loader.dispose();
  });

  it(`at most ${String(MaxInFlight)} requests in flight; neighbours wait for a ${String(PrefetchIdleMs)} ms pause`, async () => {
    const { loader, started, peak } = harness();
    loader.onViewport(5_050, 5_150, 100, 10_000);
    expect(started).toEqual([50, 51]);
    await vi.advanceTimersByTimeAsync(ServerMs);
    await vi.advanceTimersByTimeAsync(ServerMs * 4);
    expect(new Set(started)).toEqual(new Set([50, 51, 52, 49]));
    expect(peak()).toBeLessThanOrEqual(MaxInFlight);
    loader.dispose();
  });

  it('a fast scroll aborts the pages it flew past', async () => {
    const { loader, started, aborted } = harness();
    loader.onViewport(2_000, 2_040, 100, 10_000);
    await vi.advanceTimersByTimeAsync(10);
    loader.onViewport(8_000, 8_040, 100, 10_000);
    expect(aborted).toEqual([20]);
    expect(started).toEqual([20, 80]);
    await vi.advanceTimersByTimeAsync(ServerMs);
    loader.dispose();
  });

  it('refresh: a visible page that went stale is read again for the same viewport; nothing in flight is aborted', async () => {
    const { loader, started, aborted, c } = harness();
    loader.onViewport(5_050, 5_060, 100, 10_000);
    await vi.advanceTimersByTimeAsync(ServerMs * 3);
    const before = started.length;

    await c.invalidateQueries({ queryKey: queryKeys.slices.page(At.tableInstanceId, At.periodKey, 't1', 50), refetchType: 'none' });
    loader.refresh();

    expect(started.slice(before)).toEqual([50]);
    expect(aborted).toEqual([]);
    await vi.advanceTimersByTimeAsync(ServerMs);
    loader.refresh();
    expect(started.slice(before)).toEqual([50]);
    loader.dispose();
  });

  it('a failing page is not asked again in a loop: parked until the next viewport or cache change', async () => {
    const calls: number[] = [];
    let answer: 'fail' | 'again' = 'fail';
    const loader = createPageLoader({
      isLoaded: () => false,
      load: async (n) => {
        calls.push(n);
        if (answer === 'again') return 'again';
        throw new Error('500');
      },
    });
    loader.onViewport(0, 10, 100, 100);
    await vi.advanceTimersByTimeAsync(PrefetchIdleMs * 3);
    expect(calls).toEqual([0]);

    loader.refresh();
    await vi.advanceTimersByTimeAsync(PrefetchIdleMs * 3);
    expect(calls).toEqual([0, 0]);

    // A response dropped on purpose (own write raced it) is asked again at once - a bounded number of times.
    answer = 'again';
    loader.onViewport(0, 10, 100, 100);
    await vi.advanceTimersByTimeAsync(PrefetchIdleMs * 3);
    expect(calls).toEqual([0, 0, 0, 0, 0]);
    loader.dispose();
  });
});
