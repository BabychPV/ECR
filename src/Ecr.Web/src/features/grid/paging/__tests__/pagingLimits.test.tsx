import { setFlagsFromString } from 'node:v8';
import { runInNewContext } from 'node:vm';
import { Profiler, type ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { act, cleanup, renderHook, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { ColumnDto, PatchCellsRequest, RowDto, TableSliceDto } from '@/api/types';
import { compactSlice } from '../../sliceFetch';
import { EmptyQuery } from '../../tableQueryBasics';
import { readRowsByKeys } from '../byKeys';
import { noteOwnEdits, ownEditsOf } from '../ownEdits';
import { loadedSliceOf, storeOpened, storePage } from '../pageCache';
import { createPagedTotals } from '../pagedTotals';
import { fetchOpen } from '../pageFetch';
import { createPageLoader } from '../pageLoader';
import { usePagedSlice } from '../usePagedSlice';
import { useServerQuery } from '../useServerQuery';
import { mergeHatch, viewStateOf } from '../viewState';
import { At, frameOf, pageDto } from './paging.fixtures';

/**
 * What the paging client may ask and hold at most. ⛔ The fake server THROWS after `Ceiling` calls: with an endless loop over a mock that
 * answers at once no timer runs, so neither the test timeout nor a check at the end would ever come.
 */
const apiFetch = vi.hoisted(() => vi.fn());
vi.mock('@/api/client', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/api/client')>()), apiFetch }));

const Total = 2_000;
const PageRows = 100;
const Ceiling = 80;
let calls: string[] = [];
let renders = 0;

afterEach(() => {
  apiFetch.mockReset();
  vi.useRealTimers();
});

function server(opts: { page?: (from: number, count: number) => unknown; pageRows?: number } = {}): void {
  calls = [];
  renders = 0;
  const pageRows = opts.pageRows ?? PageRows;
  apiFetch.mockImplementation(async (url: string) => {
    calls.push(url);
    // A call that never answers ends any loop; the count is what the test reads.
    if (calls.length > Ceiling) return new Promise(() => undefined);
    if (url.includes('/compact?rows=')) {
      const rows = Math.min(Number(/rows=(\d+)/.exec(url)?.[1]), pageRows);
      const slice = { tableInstanceId: 7, periodKey: 202601, columns: [{ id: 1, code: 'amount' }], rows: Array.from({ length: rows }, (_, i) => ({ rowKey: `r${String(i)}`, rowVersion: `v${String(i)}`, rowKind: 'Data', cells: { amount: String(i) } })), cellPermissions: {}, cellConfirmations: {} };
      return { ...compactSlice(slice as never), totalRows: Total, rowsetToken: 't1', paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows } };
    }
    const page = /rows\?from=(\d+)&count=(\d+)/.exec(url);
    if (page !== null) return (opts.page ?? ((from, count) => pageDto(from, count, Total)))(Number(page[1]), Number(page[2]));
    throw new Error(`unexpected ${url}`);
  });
}
const reads = (): number[] => calls.flatMap((url) => { const from = /rows\?from=(\d+)/.exec(url)?.[1]; return from === undefined ? [] : [Number(from)]; });
const readsOf = (from: number): number => reads().filter((read) => read === from).length;
const later = (ms: number): Promise<void> => act(() => new Promise<void>((resolve) => setTimeout(resolve, ms)));
const newClient = (gcTime?: number): QueryClient => new QueryClient({ defaultOptions: { queries: { retry: false, ...(gcTime === undefined ? {} : { gcTime }) } } });

function mount(client = newClient()) {
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={client}>
      <Profiler id="grid" onRender={() => { renders += 1; }}>{children}</Profiler>
    </QueryClientProvider>
  );
  return { client, ...renderHook(() => usePagedSlice(1, At.tableInstanceId, At.periodKey), { wrapper }) };
}

describe('page reads end', () => {
  it('more wanted pages than the cache keeps: each is read once, none pushes another wanted one out', async () => {
    server();
    const { result } = mount();
    await waitFor(() => expect(result.current.data).toBeDefined());
    act(() => result.current.onViewport(0, 1_399));
    await later(700);

    expect(calls.length).toBeLessThanOrEqual(17);
    expect(new Set(reads()).size).toBe(reads().length);
    expect(result.current.data?.rows.slice(0, 1_400).every((row) => row.rowKey !== '')).toBe(true);
    expect(renders).toBeLessThan(60);
  });

  it('a page that comes back short is asked again only when the table was read again', async () => {
    server({ page: (from) => pageDto(from, 10, Total) });
    const { result } = mount();
    await waitFor(() => expect(result.current.data).toBeDefined());
    act(() => result.current.onViewport(150, 180));
    await later(500);

    expect(readsOf(100)).toBeLessThanOrEqual(2);
    expect(renders).toBeLessThan(40);
    const before = readsOf(100);
    act(() => result.current.onViewport(151, 181));
    await later(150);
    expect(readsOf(100)).toBe(before);

    await act(async () => { await result.current.frame.refetch(); });
    await later(200);
    expect(readsOf(100)).toBe(before + 1);
  });

  it('a page answered under another number does not loop either', async () => {
    server({ page: (from, count) => ({ ...pageDto(from, count, Total), from: undefined }) });
    const { result } = mount();
    await waitFor(() => expect(result.current.data).toBeDefined());
    act(() => result.current.onViewport(150, 180));
    await later(400);

    expect(readsOf(100)).toBeLessThanOrEqual(2);
  });

  it('rows far apart (a filter): their pages, not everything between them; no more pages at once than the limit', () => {
    const load = vi.fn(() => new Promise<void>(() => undefined));
    const loader = createPageLoader({ load, isLoaded: () => false });
    (loader.onViewport as (...args: unknown[]) => void)(0, 1, PageRows, Total, [3, 1_950]);
    expect(load.mock.calls.map((call) => (call as unknown[])[0])).toEqual([0, 19]);
    loader.dispose();
  });

  it('`maxRows: 0` in the options reads the rows by one, not for ever', async () => {
    let asked = 0;
    apiFetch.mockImplementation(async (url: string) => {
      asked += 1;
      if (asked > 5) throw new Error('loop');
      if (url.includes('/compact')) return { ...compactSlice(frameOf(Total, PageRows).slice as never), totalRows: Total, rowsetToken: 't1', paging: { cellBudget: 0, minRows: 0, maxRows: 0, pageRows: 0 } };
      return pageDto(0, 1, Total);
    });
    const opened = await fetchOpen(1, 7, 0);
    expect(opened.frame.maxRows).toBeGreaterThan(0);
    const client = newClient();
    storeOpened(client, At, opened.frame, null);
    await readRowsByKeys(client, 1, At, ['r0'], opened.frame.maxRows ?? 2000);
    expect(asked).toBe(2);
  });
});

describe('what is kept in memory', () => {
  it('pages on the screen stay as long as the grid does; after it they live their five minutes', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    server();
    const { result, client, unmount } = mount();
    await waitFor(() => expect(result.current.data).toBeDefined());
    act(() => result.current.onViewport(150, 250));
    await act(() => vi.advanceTimersByTimeAsync(1_000));
    const before = calls.length;
    await act(() => vi.advanceTimersByTimeAsync(11 * 60_000));
    expect(calls.length).toBe(before);
    expect(result.current.data?.rows[200]?.rowKey).toBe('r200');

    unmount();
    await vi.advanceTimersByTimeAsync(6 * 60_000);
    expect(client.getQueryCache().getAll()).toHaveLength(0);
  });

  it('20 times open, scroll to the end and close the same document: nothing grows', async () => {
    server();
    const client = newClient(1_000_000);
    setFlagsFromString('--expose_gc');
    const gc = runInNewContext('gc') as () => void;
    const heap: number[] = [];
    const entries: number[] = [];
    const observers: number[] = [];
    for (let cycle = 0; cycle < 20; cycle += 1) {
      calls = [];
      apiFetch.mockClear();
      const { result, unmount } = mount(client);
      await waitFor(() => expect(result.current.data).toBeDefined());
      for (let first = 0; first < Total; first += 250) {
        act(() => result.current.onViewport(first, first + 60));
        await later(5);
      }
      await later(100);
      unmount();
      // testing-library keeps every mounted root (and its last result) until this: 0.4 MB a cycle that is not the page's.
      cleanup();
      apiFetch.mockClear();
      gc();
      heap.push(Math.round(process.memoryUsage().heapUsed / 1e5) / 10);
      entries.push(client.getQueryCache().getAll().length);
      observers.push(client.getQueryCache().getAll().reduce((sum, query) => sum + query.observers.length, 0));
    }
    process.stdout.write(`[memory] heap MB ${heap.join(' ')} | entries ${entries.join(' ')} | observers ${observers.join(' ')}\n`);

    // Frame + at most the page limit.
    expect(Math.max(...entries)).toBeLessThanOrEqual(13);
    expect(observers.every((n) => n === 0)).toBe(true);
    expect((client.getQueryCache() as unknown as { listeners: Set<unknown> }).listeners.size).toBe(0);
    expect((heap[19] ?? 0) - (heap[4] ?? 0)).toBeLessThan(3);
  }, 60_000);

  it('the merged slice is built once per state of the cache, whoever asks and how often', () => {
    const client = newClient();
    storeOpened(client, At, frameOf(Total, PageRows), null);
    storePage(client, At, pageDto(0, PageRows, Total));
    const first = loadedSliceOf(client, At);
    for (let i = 0; i < 500; i += 1) expect(loadedSliceOf(client, At)).toBe(first);
    storePage(client, At, pageDto(100, PageRows, Total));
    expect(loadedSliceOf(client, At)).not.toBe(first);
    expect(loadedSliceOf(client, At)?.rows).toHaveLength(200);
  });

  it('a page read again holds its rows once: the first answer is let go', async () => {
    const client = newClient();
    storeOpened(client, At, frameOf(Total, PageRows), null);
    const first = new WeakRef(storePage(client, At, pageDto(0, PageRows, Total)) ?? {});
    storePage(client, At, pageDto(0, PageRows, Total));
    setFlagsFromString('--expose_gc');
    await later(20);
    (runInNewContext('gc') as () => void)();

    expect(first.deref()).toBeUndefined();
  });

  it('the marks of a query view leave with the grid', async () => {
    const client = newClient();
    storeOpened(client, At, frameOf(Total, PageRows), null);
    apiFetch.mockImplementation(async () => ({ rowKeys: ['r1', 'r2'], order: ['r1', 'r2'], groups: [], matched: 2, total: Total }));
    const query = { ...EmptyQuery, filters: [{ id: 'a', col: 'amount', operator: 'notEmpty' }] } as never;
    const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
    const { result, unmount } = renderHook(() => useServerQuery(1, At.tableInstanceId, At.periodKey, query, () => undefined, (code) => code), { wrapper });
    await waitFor(() => expect(result.current.view).not.toBeNull());
    const token = result.current.view?.token ?? '';
    mergeHatch(client, At, token, new Map([['r1', false]]));
    expect(viewStateOf(client, At, token).hatch.size).toBe(1);
    unmount();
    await later(50);

    expect(client.getQueryCache().getAll().filter((entry) => entry.queryKey[3] === 'view')).toHaveLength(0);
  });

  it('own edits are not collected for totals the server refuses', async () => {
    const client = newClient();
    storeOpened(client, At, frameOf(Total, PageRows), null);
    const { EcrApiError } = await import('@/api/client');
    const statuses: string[] = [];
    const totals = createPagedTotals(client, At, { read: () => Promise.reject(new EcrApiError({ title: 'x', status: 403 } as never)) }, (status) => statuses.push(status));
    const save = (version: number): void => {
      const row = { rowKey: 'r1', rowVersion: `v${String(version)}`, cells: { amount: '1' } } as unknown as RowDto;
      const slice = { columns: [{ id: 1, code: 'amount' } as unknown as ColumnDto], rows: [row] } as unknown as TableSliceDto;
      const next = { ...slice, rows: [{ ...row, rowVersion: `v${String(version + 1)}` }] } as TableSliceDto;
      noteOwnEdits(client, At, { rows: [{ rowKey: 'r1', cells: [{ columnCode: 'amount' }] }] } as unknown as PatchCellsRequest, slice, next, new Set());
    };
    save(0);
    expect(ownEditsOf(client, At)).toHaveLength(1);
    totals.ask({});
    await waitFor(() => expect(statuses.at(-1)).toBe('unavailable'));
    for (let i = 1; i < 50; i += 1) save(i);

    expect(ownEditsOf(client, At)).toHaveLength(0);
    totals.stop();
  });
});
