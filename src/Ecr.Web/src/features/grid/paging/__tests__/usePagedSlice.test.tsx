import type { ReactNode } from 'react';
import { QueryClientProvider } from '@tanstack/react-query';
import { act, renderHook, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { queryKeys } from '@/api/queryKeys';
import type { PatchCellsRequest, PatchCellsResponse } from '@/api/types';
import { compactSlice } from '../../sliceFetch';
import { applyPatchToSlice } from '../../sliceApply';
import { pageEntriesOf, updatePagesWithRows } from '../pageCache';
import { isPlaceholderRow } from '../pagedSource';
import { usePagedSlice } from '../usePagedSlice';
import { At, client, pageDto } from './paging.fixtures';

const apiFetch = vi.hoisted(() => vi.fn());
vi.mock('@/api/client', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/api/client')>()), apiFetch }));

afterEach(() => apiFetch.mockReset());

const Total = 1000;
const PageRows = 100;

/** Server: `compact?rows=N` (frame + first N rows), `rows?from&count&rowset` (a page); `scale` - the current values (×). */
function server(opts: { scale?: () => number; hold?: (from: number) => Promise<void> } = {}) {
  apiFetch.mockImplementation(async (url: string) => {
    const scale = opts.scale?.() ?? 1;
    if (url.includes('/compact?rows=')) {
      const rows = Number(/rows=(\d+)/.exec(url)?.[1]);
      const slice = {
        tableInstanceId: At.tableInstanceId,
        periodKey: At.periodKey,
        columns: [{ id: 1, code: 'amount' }],
        rows: Array.from({ length: Math.min(rows, Total) }, (_, i) => ({ rowKey: `r${String(i)}`, rowVersion: `v${String(i)}`, rowKind: 'Data', cells: { amount: String(i * scale) } })),
        cellPermissions: {},
        cellConfirmations: {},
      };
      // ⚠ PR 1: a frame alone (rows=0) has no cell columns (no rows) - a page brings its own `cellColumns`.
      return { ...compactSlice(slice as never), totalRows: Total, rowsetToken: 't1', paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows: PageRows } };
    }
    const page = /rows\?from=(\d+)&count=(\d+)/.exec(url);
    if (page !== null) {
      const from = Number(page[1]);
      await opts.hold?.(from);
      return pageDto(from, Number(page[2]), Total, { scale });
    }
    throw new Error(`unexpected ${url}`);
  });
}

const pageReads = () => apiFetch.mock.calls.map(([url]) => String(url)).filter((url) => url.includes('/rows?'));

function mount() {
  const c = client();
  const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={c}>{children}</QueryClientProvider>;
  return { c, ...renderHook(() => usePagedSlice(1, At.tableInstanceId, At.periodKey), { wrapper }) };
}

describe('usePagedSlice (DESIGN §1/§6)', () => {
  it('open = ONE request; the grid gets a full-length source with placeholders beyond page 0', async () => {
    server();
    const { result } = mount();

    await waitFor(() => expect(result.current.data?.rows).toHaveLength(Total));
    expect(apiFetch.mock.calls[0]?.[0]).toContain('/compact?rows=100');
    expect(result.current.data?.rows[99]?.rowKey).toBe('r99');
    expect(isPlaceholderRow(result.current.data?.rows[100])).toBe(true);
    expect(result.current.complete).toBe(false);
  });

  it('a grid unmounted while its table opens and mounted again (lazy tables, a re-keyed sheet) pays ONE open request', async () => {
    let release: () => void = () => undefined;
    const held = new Promise<void>((resolve) => {
      release = resolve;
    });
    server();
    const answer = apiFetch.getMockImplementation();
    apiFetch.mockImplementation(async (url: string) => {
      if (url.includes('/compact?rows=')) await held;
      return answer?.(url);
    });
    const c = client();
    const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={c}>{children}</QueryClientProvider>;
    const first = renderHook(() => usePagedSlice(1, At.tableInstanceId, At.periodKey), { wrapper });
    first.unmount();
    const second = renderHook(() => usePagedSlice(1, At.tableInstanceId, At.periodKey), { wrapper });
    release();

    await waitFor(() => expect(second.result.current.data?.rows).toHaveLength(Total));
    expect(apiFetch.mock.calls.filter(([url]) => String(url).includes('/compact'))).toHaveLength(1);
  });

  it('a colour removed from a loaded row stays removed: per-cell maps come from the pages, never from the open response kept in the frame', async () => {
    const red = { backgroundHex: '#ff0000', foregroundHex: null, isBold: false };
    const green = { ...red, backgroundHex: '#00ff00' };
    server();
    const { result, c } = mount();
    await waitFor(() => expect(result.current.data).toBeDefined());
    // The open response's page 0 carried a style; the frame entry was cut from the same response.
    const frameKey = queryKeys.slices.frame(At.tableInstanceId, At.periodKey);
    act(() => {
      const frame = c.getQueryData<{ slice: object }>(frameKey);
      c.setQueryData(frameKey, { ...frame, slice: { ...frame?.slice, cellStyles: { 'r1:amount': red } } });
    });
    await waitFor(() => expect(result.current.data?.cellStyles?.['r1:amount']).toBeUndefined());

    act(() => {
      updatePagesWithRows(c, At, new Set(['r1']), (slice) => ({ ...slice, cellStyles: { 'r1:amount': green } }));
    });
    await waitFor(() => expect(result.current.data?.cellStyles?.['r1:amount']).toEqual(green));
    act(() => {
      updatePagesWithRows(c, At, new Set(['r1']), (slice) => ({ ...slice, cellStyles: {} }));
    });
    await waitFor(() => expect(result.current.data?.cellStyles?.['r1:amount']).toBeUndefined());
  });

  it('a jump to the end reads the pages in view; the placeholders fill and the source keeps its length', async () => {
    server();
    const { result } = mount();
    await waitFor(() => expect(result.current.data).toBeDefined());

    act(() => result.current.onViewport(950, 999));

    await waitFor(() => expect(result.current.data?.rows[975]?.rowKey).toBe('r975'));
    expect(pageReads().some((url) => url.includes('rows?from=900&count=100&rowset=t1'))).toBe(true);
    // Only the pages around the viewport (and the open's neighbour prefetch) - never the ones it jumped over.
    expect(pageReads().every((url) => /from=(100|[89]00)&/.test(url))).toBe(true);
    expect(result.current.data?.rows).toHaveLength(Total);
  });

  it('StrictMode (dev, e2e stand): the effect re-run does not leave the page loader disposed - a jump still reads its pages', async () => {
    server();
    const c = client();
    const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={c}>{children}</QueryClientProvider>;
    const { result } = renderHook(() => usePagedSlice(1, At.tableInstanceId, At.periodKey), { wrapper, reactStrictMode: true });
    await waitFor(() => expect(result.current.data).toBeDefined());

    act(() => result.current.onViewport(950, 999));

    await waitFor(() => expect(result.current.data?.rows[975]?.rowKey).toBe('r975'));
    expect(pageReads().some((url) => url.includes('rows?from=900&count=100&rowset=t1'))).toBe(true);
  });

  it('R6: a recalculation re-read marks pages stale; the visible page is read again, off-screen ones wait for scroll-back', async () => {
    let scale = 1;
    server({ scale: () => scale });
    const { result, c } = mount();
    await waitFor(() => expect(result.current.data).toBeDefined());
    act(() => result.current.onViewport(550, 560));
    await waitFor(() => expect(result.current.data?.rows[555]?.cells.amount).toBe('555'));
    act(() => result.current.onViewport(0, 40));

    scale = 10;
    await act(() => c.invalidateQueries({ queryKey: queryKeys.slices.one(At.tableInstanceId, At.periodKey) }));

    await waitFor(() => expect(result.current.data?.rows[5]?.cells.amount).toBe('50'));
    await new Promise((resolve) => setTimeout(resolve, 120));
    // The off-screen cached page was not read on invalidation (no request for what nobody sees) ...
    const before = pageReads().filter((url) => url.includes('from=500')).length;
    expect(before).toBe(1);
    // ... and shows the old values only until it comes back into view.
    expect(result.current.data?.rows[555]?.cells.amount).toBe('555');

    act(() => result.current.onViewport(550, 560));

    await waitFor(() => expect(result.current.data?.rows[555]?.cells.amount).toBe('5550'));
    expect(pageReads().filter((url) => url.includes('from=500')).length).toBe(before + 1);
  });

  it('the numbers in view are said to be outdated from the re-read of the table until their own page has come', async () => {
    let scale = 1;
    let held: Promise<void> = Promise.resolve();
    let release: () => void = () => undefined;
    server({ scale: () => scale, hold: (from) => (from === 500 ? held : Promise.resolve()) });
    const { result, c } = mount();
    await waitFor(() => expect(result.current.data).toBeDefined());
    act(() => result.current.onViewport(550, 560));
    await waitFor(() => expect(result.current.data?.rows[555]?.cells.amount).toBe('555'));
    expect(result.current.outdated).toBe(false);

    scale = 10;
    held = new Promise<void>((resolve) => { release = resolve; });
    await act(() => c.invalidateQueries({ queryKey: queryKeys.slices.one(At.tableInstanceId, At.periodKey) }));
    await waitFor(() => expect(result.current.frame.isFetching).toBe(false));
    expect(result.current.data?.rows[555]?.cells.amount).toBe('555');
    expect(result.current.outdated).toBe(true);

    // The first page is behind its table too (a long table is read again without its rows), until its own read. After it the rows out of
    // view do not count, the same rows scrolled back do.
    act(() => result.current.onViewport(0, 40));
    expect(result.current.outdated).toBe(true);
    await waitFor(() => expect(result.current.outdated).toBe(false));
    expect(result.current.data?.rows[1]?.cells.amount).toBe('10');
    expect(result.current.data?.rows[555]?.cells.amount).toBe('555');
    act(() => result.current.onViewport(550, 560));
    expect(result.current.outdated).toBe(true);

    release();
    await waitFor(() => expect(result.current.data?.rows[555]?.cells.amount).toBe('5550'));
    expect(result.current.outdated).toBe(false);
  });

  it('the time of the rows in view is the time of their own read: a table read again has not made its old page new', async () => {
    const wait = (): Promise<void> => new Promise((resolve) => { setTimeout(resolve, 15); });
    let held: Promise<void> = Promise.resolve();
    let release: () => void = () => undefined;
    server({ hold: () => held });
    const { result, c } = mount();
    expect(result.current.readAt).toBeNull();
    await waitFor(() => expect(result.current.data).toBeDefined());
    act(() => result.current.onViewport(550, 560));
    await waitFor(() => expect(result.current.data?.rows[555]?.cells.amount).toBe('555'));

    await wait();
    const recalculated = Date.now();
    held = new Promise<void>((resolve) => { release = resolve; });
    await act(() => c.invalidateQueries({ queryKey: queryKeys.slices.one(At.tableInstanceId, At.periodKey) }));
    await waitFor(() => expect(result.current.outdated).toBe(true));
    expect(result.current.readAt).toBeGreaterThan(0);
    expect(result.current.readAt).toBeLessThan(recalculated);

    // An own edit on the old page is not a new read of it.
    act(() => {
      updatePagesWithRows(c, At, new Set(['r555']), (slice) => ({ ...slice }));
    });
    expect(result.current.readAt).toBeGreaterThan(0);
    expect(result.current.readAt).toBeLessThan(recalculated);

    release();
    await waitFor(() => expect(result.current.outdated).toBe(false));
    expect(result.current.readAt).toBeGreaterThanOrEqual(recalculated);
  });

  it('scrolling a settled view does not go through its rows', async () => {
    server();
    const c = client();
    const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={c}>{children}</QueryClientProvider>;
    const view = { token: 'view:1', order: Array.from({ length: 80 }, (_, i) => `r${String(79 - i)}`), onGone: () => undefined };
    const { result } = renderHook(() => usePagedSlice(1, At.tableInstanceId, At.periodKey, { view }), { wrapper });
    await waitFor(() => expect(result.current.view?.rows[0]?.rowKey).toBe('r79'));
    act(() => result.current.onViewport(0, 30));

    let walks = 0;
    for (const { page } of pageEntriesOf(c, At)) {
      const rows = page.slice.rows;
      Object.defineProperty(rows, Symbol.iterator, {
        value: () => {
          walks += 1;
          return Array.prototype[Symbol.iterator].call(rows);
        },
      });
    }
    act(() => {
      for (let first = 1; first <= 40; first += 1) result.current.onViewport(first, first + 30);
    });

    expect(walks).toBe(0);
    expect(result.current.outdated).toBe(false);
  });

  it('marked stale WITHOUT a re-read (only another period was recalculated, `refetchType: none`): no page request; the visible page is read once the table is re-read', async () => {
    let scale = 1;
    server({ scale: () => scale });
    const { c, result } = mount();
    await waitFor(() => expect(result.current.data).toBeDefined());
    act(() => result.current.onViewport(250, 260));
    await waitFor(() => expect(result.current.data?.rows[255]?.cells.amount).toBe('255'));
    await new Promise((resolve) => setTimeout(resolve, 120));
    const before = pageReads().length;

    scale = 10;
    // `runInvalidate` for a scope this table is NOT in: everything else of the cache is stale without a request.
    await act(() => c.invalidateQueries({ queryKey: queryKeys.slices.all(), refetchType: 'none' }));
    await new Promise((resolve) => setTimeout(resolve, 200));

    expect(pageReads()).toHaveLength(before);
    expect(result.current.data?.rows[255]?.cells.amount).toBe('255');

    // The table itself is re-read (shown again, F5-less refresh): now the visible stale page is read too.
    await act(() => c.refetchQueries({ queryKey: queryKeys.slices.frame(At.tableInstanceId, At.periodKey) }));

    await waitFor(() => expect(result.current.data?.rows[255]?.cells.amount).toBe('2550'));
  });

  it('G1-01: an own write while a page is read drops that response; the page is read again with the saved value', async () => {
    let release: (() => void) | null = null;
    let first = true;
    server({
      hold: (from) =>
        from === 500 && first
          ? new Promise<void>((resolve) => {
              first = false;
              release = resolve;
            })
          : Promise.resolve(),
    });
    const { result, c } = mount();
    await waitFor(() => expect(result.current.data).toBeDefined());
    act(() => result.current.onViewport(550, 560));
    await waitFor(() => expect(release).not.toBeNull());

    // An own PATCH lands on page 0 while page 5 is in flight.
    const request = { tableInstanceId: At.tableInstanceId, rows: [{ rowKey: 'r1', baseVersion: 'v1', cells: [{ columnCode: 'amount', value: '9', isEmpty: false }] }] } as unknown as PatchCellsRequest;
    updatePagesWithRows(c, At, new Set(['r1']), (slice) => applyPatchToSlice(slice, request, { appliedCells: 1, rowVersions: { r1: 'n1' } } as unknown as PatchCellsResponse));
    await act(async () => {
      release?.();
      await Promise.resolve();
    });

    await waitFor(() => expect(result.current.data?.rows[555]?.rowKey).toBe('r555'));
    expect(pageReads().filter((url) => url.includes('from=500'))).toHaveLength(2);
  });

  it('a table that fits in one page is complete after the open: no page request at all', async () => {
    apiFetch.mockImplementation(async () => {
      const slice = {
        tableInstanceId: At.tableInstanceId,
        periodKey: At.periodKey,
        columns: [{ id: 1, code: 'amount' }],
        rows: Array.from({ length: 30 }, (_, i) => ({ rowKey: `r${String(i)}`, rowVersion: 'v', rowKind: 'Data', cells: {} })),
        cellPermissions: {},
        cellConfirmations: {},
      };
      return { ...compactSlice(slice as never), totalRows: 30, rowsetToken: 't1', paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows: PageRows } };
    });
    const { result } = mount();

    await waitFor(() => expect(result.current.complete).toBe(true));
    act(() => result.current.onViewport(0, 29));
    await new Promise((resolve) => setTimeout(resolve, 120));
    expect(apiFetch).toHaveBeenCalledTimes(1);
  });
});
