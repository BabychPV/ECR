import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { pendingSlices, putPendingEdit, resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';
import { compactSlice } from '../sliceFetch';
import type { TableQuery } from '../tableQuery';

/**
 * DESIGN-doc-server-paging §2: filter and sort of a table longer than one page. ONE `POST …/query` per Apply, the order fixed until
 * «Refresh», the rows of the view read by key; what the server refuses never leaves unfiltered rows under a condition's chip.
 *
 * Mutations: ask on every keystroke → red 1; read the view by position → red 1/2; filter before the save → red 3; keep a condition the
 * server refuses → red 4; drop the filter after a failed query → red 5; count groups over loaded rows → red 6.
 */
const notes = vi.hoisted(() => ({ warnings: [] as string[], errors: 0 }));
vi.mock('@/shared/ui/notify', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/ui/notify')>()),
  showWarning: (message: string) => void notes.warnings.push(message),
  showApiError: () => void (notes.errors += 1),
}));
const saved = vi.hoisted(() => ({ ok: true, calls: 0 }));
vi.mock('@/features/grid/settleEdits', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../settleEdits')>()),
  whenEditsSaved: (action: () => void) => {
    saved.calls += 1;
    if (saved.ok) action();
    return Promise.resolve(saved.ok);
  },
}));

interface GridProps {
  columns?: { prop?: string; cellProperties?: (props: { model: unknown; prop: string | undefined }) => unknown; cellTemplate?: (h: unknown, props: { model: unknown }) => unknown }[];
  rowSize?: number;
  source?: { __rowKey?: string }[];
  pinnedBottomSource?: Record<string, unknown>[];
  onViewportscroll?: (event: CustomEvent<unknown>) => void;
  onBeforerangeedit?: (event: { detail: unknown; preventDefault: () => void }) => void;
  onHeaderclick?: (event: { detail: { prop: string } }) => void;
}
let props: GridProps = {};
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (next: GridProps) => {
    props = next;
    return <div data-testid="revogrid-stub" />;
  },
}));

const Total = 500;
const PageRows = 50;
const keyOf = (i: number): string => `R${String(i + 1)}`;
/** The view the server answers: every second row, from the end. */
const ViewOrder = Array.from({ length: Total / 2 }, (_, i) => keyOf(Total - 1 - 2 * i));

let columns = ['V', 'S'];
const deleted = new Set<string>();
const labels = new Map<string, string>();
let queryAnswer: (body: TableQuery) => Response | Promise<Response>;
let requests: { url: string; body: unknown }[] = [];
const json = (body: unknown, status = 200): Response => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const Settled = 'AAAAAAAAAAk=';
const found = (order = ViewOrder, sum = '62750', watermark: string | null = Settled): Response =>
  json({ viewToken: 'v1:x', matched: order.length, total: Total, rowKeys: order, groups: [], totals: { V: { sum, count: order.length } }, watermark });

function sliceOf(keys: readonly string[]): TableSliceDto {
  return {
    cellConfirmations: {}, cellPermissions: {}, periodKey: 202609, tableInstanceId: 1,
    columns: columns.map((code, i) => ({
      id: i + 1, code, header: `H-${code}`, dataType: code === 'S' ? 'Lookup' : 'Decimal', defaultValue: null, displayFormat: null, isReadOnly: false,
      isRequired: false, isRequiredByMethodology: false, lookupRegistryDefId: code === 'S' ? 9 : null, ordinal: i, unitId: null, unitSymbol: null,
    })),
    rows: keys.map((rowKey) => ({ rowKey, ordinal: 0, rowKind: labels.has(rowKey) ? 'Group' : 'Dynamic', label: labels.get(rowKey) ?? null, rowVersion: 'AA==', cells: { V: rowKey.slice(1) }, isOrphaned: false, style: null, defaults: null })),
  } as unknown as TableSliceDto;
}
const pageOf = (keys: readonly string[]) => {
  const page = compactSlice(sliceOf(keys));
  return { ...page, slice: { ...page.slice, columns: [] } };
};

const asked = (part: string) => requests.filter((item) => item.url.includes(part));
const shownKeys = (from = 0, to = 3): (string | undefined)[] => (props.source ?? []).slice(from, to).map((row) => row.__rowKey);
const store = (query: TableQuery): void => window.sessionStorage.setItem('ecr.tq.77', JSON.stringify(query));
const stored = (): unknown => JSON.parse(window.sessionStorage.getItem('ecr.tq.77') ?? 'null');
const AboveTen: TableQuery = { filters: [{ col: 'V', op: 'gt', v: '10' }], sort: [] };

beforeEach(() => {
  requests = [];
  notes.warnings.length = 0;
  notes.errors = 0;
  saved.ok = true;
  saved.calls = 0;
  columns = ['V', 'S'];
  deleted.clear();
  labels.clear();
  queryAnswer = () => found();
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const body: unknown = typeof init?.body === 'string' ? JSON.parse(init.body) : null;
      requests.push({ url, body });
      const paging = { totalRows: Total, rowsetToken: 't1' };
      const open = /\/tables\/1\/compact\?rows=(\d+)$/.exec(url);
      if (open !== null) {
        const keys = Array.from({ length: Math.min(Number(open[1]), PageRows) }, (_, i) => keyOf(i));
        return Promise.resolve(json({ ...compactSlice(sliceOf(keys)), ...paging, hasRowLabels: labels.size > 0, paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows: PageRows } }));
      }
      const page = /\/tables\/1\/rows\?from=(\d+)&count=(\d+)/.exec(url);
      if (page !== null) {
        const from = Number(page[1]);
        return Promise.resolve(json({ from, page: pageOf(Array.from({ length: Math.min(Number(page[2]), Total - from) }, (_, i) => keyOf(from + i))), ...paging, rowsetChanged: false }));
      }
      if (url.endsWith('/tables/1/rows/by-keys')) {
        const keys = (body as { rowKeys: string[] }).rowKeys.filter((rowKey) => !deleted.has(rowKey));
        return Promise.resolve(json({ from: null, page: pageOf(keys), ...paging, rowsetChanged: false }));
      }
      if (url.endsWith('/tables/1/query')) return Promise.resolve(queryAnswer(body as TableQuery));
      if (url.endsWith('/columns/S/distinct') && body !== null) {
        return Promise.resolve(json({ values: [{ value: '5', label: 'Kerosene', count: 1 }], truncated: false, totalDistinct: 1, cap: 2 }));
      }
      if (url.endsWith('/columns/S/distinct')) {
        return Promise.resolve(json({ values: [{ value: '4', label: 'Diesel', count: 7 }, { value: '', label: null, count: 2 }], truncated: true, totalDistinct: 900, cap: 2 }));
      }
      return Promise.resolve(json([]));
    }),
  );
});

afterEach(() => {
  cleanup();
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  window.sessionStorage.clear();
  window.history.replaceState(null, '', '/');
});

async function show(): Promise<QueryClient> {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={77} periodKey={202609} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
    { reactStrictMode: true },
  );
  await screen.findByTestId('revogrid-stub');
  await waitFor(() => expect(document.querySelector('[data-tq-add]')).not.toBeNull()); // not its placeholder, which has the same words
  return client;
}
const pause = (ms: number): Promise<void> => act(() => new Promise<void>((resolve) => setTimeout(resolve, ms)));

describe('DocumentGrid: filter and sort of a table longer than one page', () => {
  it('one request per Apply, none per keystroke; the rows in view come by key; Clear gives the natural order back', async () => {
    await show();
    fireEvent.click(document.querySelector('[data-tq-add]') as HTMLElement);
    fireEvent.click(await screen.findByText('H-V'));
    await waitFor(() => expect(document.querySelector('[data-tq-value]')).not.toBeNull());
    fireEvent.change(document.querySelector('[data-tq-operator]') as HTMLSelectElement, { target: { value: 'gt' } });
    for (const value of ['1', '10']) fireEvent.change(document.querySelector('[data-tq-value]') as HTMLInputElement, { target: { value } });
    expect(asked('/query')).toHaveLength(0);
    fireEvent.click(document.querySelector('[data-tq-apply]') as HTMLElement);

    await waitFor(() => expect(shownKeys()).toEqual(['R500', 'R498', 'R496']));
    expect(asked('/query').map((item) => item.body)).toEqual([AboveTen]);
    expect(saved.calls).toBe(1);
    expect(props.source).toHaveLength(ViewOrder.length);
    expect(document.querySelector('[data-tq-count]')?.textContent).toContain('shown=250');
    // Only the first pages of the VIEW's order; the end of it is not read.
    const byKeys = asked('/rows/by-keys').map((item) => (item.body as { rowKeys: string[] }).rowKeys);
    expect(byKeys[0]).toEqual(ViewOrder.slice(0, PageRows));
    expect(byKeys.flat()).not.toContain('R2');
    // The totals are of the filtered rows, and the row above the numbers says so.
    await waitFor(() => expect(props.pinnedBottomSource).toEqual([expect.objectContaining({ V: '62750', S: expect.stringContaining('shown=250') as string })]));
    expect((await screen.findByTestId('grid-status-shown-sum')).textContent).toContain('62');

    fireEvent.click(document.querySelector('[data-tq-clear]') as HTMLElement);
    await waitFor(() => expect(shownKeys()).toEqual(['R1', 'R2', 'R3']));
    expect(props.source).toHaveLength(Total);
    expect(asked('/query')).toHaveLength(1);
  });

  it('a jump in the view reads its page by key; a row deleted meanwhile leaves the view; a re-read of the table keeps the order', async () => {
    store(AboveTen);
    // Row 200 of the view, on a page neither the open nor the first screen read.
    deleted.add('R102');
    const client = await show();
    await waitFor(() => expect(shownKeys(0, 1)).toEqual(['R500']));

    await act(async () => {
      props.onViewportscroll?.(new CustomEvent('viewportscroll', { detail: { dimension: 'rgRow', coordinate: 180 * (props.rowSize ?? 0) } }));
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    await waitFor(() => expect(props.source).toHaveLength(249));
    expect(shownKeys(198, 199)).toEqual(['R104']);

    await waitFor(() => expect(props.pinnedBottomSource).toEqual([expect.objectContaining({ V: '62750' })]));
    queryAnswer = () => found(['R7'], '7');
    await act(() => client.invalidateQueries({ queryKey: ['table-slice'] }));
    await waitFor(() => expect(asked('/query')).toHaveLength(2));
    await pause(200);
    // ⛔ Fixed until «Refresh»: a recalculation re-reads the rows and asks for the TOTALS again, the filter's rows stay. Totals of
    // other rows than those on the screen are not shown.
    expect(props.pinnedBottomSource).toEqual([expect.objectContaining({ V: '', S: '⟦grid.totalsUnavailable⟧' })]);
    expect(props.source).toHaveLength(249);
    expect(shownKeys(198, 199)).toEqual(['R104']);
  });

  it('unsaved edits that cannot be saved: the filter does not run and is not kept', async () => {
    await show();
    saved.ok = false;
    act(() => props.onHeaderclick?.({ detail: { prop: 'V' } }));
    await pause(100);
    expect(saved.calls).toBe(1);
    expect(asked('/query')).toHaveLength(0);
    expect(stored()).toBeNull();
    expect(shownKeys(0, 1)).toEqual(['R1']);
  });

  it('a column the user may no longer see: its condition is removed with a message, the rest is applied', async () => {
    const sort = [{ col: 'V', dir: 'asc' as const }];
    store({ filters: [{ col: 'S', op: 'notEmpty' }], sort });
    queryAnswer = (body) => {
      if (body.filters.length === 0) return found();
      columns = ['V'];
      return json({ title: 'x', status: 422, errorCode: 'ECR-REQ-0422', messageKey: 'err.ECR-REQ-0422.tableQueryColumn' }, 422);
    };
    await show();
    await waitFor(() => expect(shownKeys(0, 1)).toEqual(['R500']));

    expect(notes.warnings).toHaveLength(1);
    expect(notes.warnings[0]).toContain('grid.query.columnGone');
    expect(asked('/query').map((item) => (item.body as TableQuery).filters.length)).toEqual([1, 0]);
    expect(stored()).toEqual({ filters: [], sort });
  });

  it('a restored filter the server cannot run now: kept as «not applied» with a retry, all rows shown; a later failure goes back to the view', async () => {
    store(AboveTen);
    queryAnswer = () => json({ title: 'busy', status: 503 }, 503);
    await show();
    const retry = await waitFor(() => {
      const button = document.querySelector<HTMLElement>('[data-tq-retry]');
      expect(button).not.toBeNull();
      return button as HTMLElement;
    }, { timeout: 10_000 });
    expect(notes.errors).toBe(1);
    expect(document.querySelector('[data-tq-not-applied]')?.textContent).toContain('grid.query.notApplied');
    // #1474: what comes and goes stands in the filter's one line (its height is reserved), never in the toolbar.
    expect(document.querySelector('[data-tq-rows][data-reserved] [data-table-query-bar] [data-tq-retry]')).not.toBeNull();
    expect(document.querySelector('[data-grid-toolbar] [data-tq-retry]')).toBeNull();
    expect(document.querySelector('[data-tq-live]')?.textContent).toContain('grid.query.notApplied');
    expect(document.querySelector('[data-tq-chip="V"]')).not.toBeNull();
    expect(document.querySelector('[data-tq-count]')?.textContent).toBe('');
    expect(stored()).toEqual(AboveTen);
    expect(shownKeys(0, 1)).toEqual(['R1']);

    queryAnswer = () => found();
    fireEvent.click(retry);
    await waitFor(() => expect(shownKeys(0, 1)).toEqual(['R500']));
    expect(document.querySelector('[data-tq-not-applied]')).toBeNull();

    // With a view on the screen a failed change is taken back: the rows and the chips go on agreeing.
    queryAnswer = () => json({ title: 'busy', status: 503 }, 503);
    act(() => props.onHeaderclick?.({ detail: { prop: 'V' } }));
    await waitFor(() => expect(notes.errors).toBe(2), { timeout: 10_000 });
    expect(stored()).toEqual(AboveTen);
    expect(document.querySelector('[data-tq-not-applied]')).toBeNull();
    expect(shownKeys(0, 1)).toEqual(['R500']);
  });

  it('a group row says «k of n» as the server counted it - over the whole table, not the loaded rows', async () => {
    labels.set('R500', 'Boilers');
    store(AboveTen);
    queryAnswer = () => json({ viewToken: 'v1:x', matched: 249, total: Total, rowKeys: ViewOrder, groups: [{ rowKey: 'R500', shown: 180, total: 420 }] });
    await show();
    await waitFor(() => expect(shownKeys(0, 1)).toEqual(['R500']));

    const h = (_tag: unknown, _attrs: unknown, children: unknown): string => (Array.isArray(children) ? children.map(String).join('') : String(children));
    const text = (rowKey: string): string => {
      const label = (props.columns ?? []).find((column) => column.prop === '__rowLabel');
      return String(label?.cellTemplate?.(h, { model: (props.source ?? []).find((row) => row.__rowKey === rowKey) }));
    };
    expect(text('R500')).toContain('grid.query.groupCount');
    expect(text('R500')).toContain('shown=180');
    expect(text('R500')).toContain('total=420');
    expect(text('R498')).not.toContain('grid.query.groupCount');
  });

  it('an edit that leaves the filter stays in place and is counted until «Refresh», which asks again', async () => {
    store(AboveTen);
    await show();
    await waitFor(() => expect(shownKeys(0, 1)).toEqual(['R500']));
    act(() => putPendingEdit(1, 202609, { rowKey: 'R500', columnCode: 'V', value: '3', isEmpty: false, baseVersion: 'AA==' }));

    const refresh = await waitFor(() => {
      const button = document.querySelector<HTMLElement>('[data-tq-refresh]');
      expect(button).not.toBeNull();
      return button as HTMLElement;
    });
    expect(shownKeys(0, 1)).toEqual(['R500']);
    // #1434: the row itself is marked, whatever pages are loaded; its neighbour is not.
    const markOf = (rowKey: string): string => JSON.stringify(props.columns?.[0]?.cellProperties?.({ model: { __rowKey: rowKey }, prop: props.columns[0].prop }) ?? null);
    expect(markOf('R500')).toContain('ecr-row-stale');
    expect(markOf('R498')).not.toContain('ecr-row-stale');
    for (const row of [180, 0]) {
      await act(async () => {
        props.onViewportscroll?.(new CustomEvent('viewportscroll', { detail: { dimension: 'rgRow', coordinate: row * (props.rowSize ?? 0) } }));
        await new Promise((resolve) => setTimeout(resolve, 200));
      });
    }
    expect(markOf('R500')).toContain('ecr-row-stale');
    queryAnswer = () => found(ViewOrder.slice(1));
    fireEvent.click(refresh);
    await waitFor(() => expect(shownKeys(0, 1)).toEqual(['R498']));
    expect(asked('/query')).toHaveLength(2);
  });

  it('a fill in the view goes to the rows by their key; one that reaches rows not loaded yet is refused whole, not cut', async () => {
    store(AboveTen);
    await show();
    await waitFor(() => expect(shownKeys(0, 1)).toEqual(['R500']));
    const fill = (rows: number[]): boolean => {
      const prevent = vi.fn();
      const detail = {
        data: Object.fromEntries(rows.map((at) => [at, { V: '5' }])),
        models: Object.fromEntries(rows.map((at) => [at, props.source?.[at]])),
        type: 'rgRow', newRange: null, oldRange: null, mapping: {},
      };
      act(() => props.onBeforerangeedit?.({ detail, preventDefault: prevent }));
      return prevent.mock.calls.length > 0;
    };

    expect(fill([0, 1])).toBe(false);
    expect(shownKeys(150, 151)).toEqual(['']);
    expect(fill([0, 150])).toBe(true);
    expect(notes.warnings).toEqual(['⟦grid.rowLoading⟧']);
  });

  it('a paste in the view over rows not loaded goes down the view\'s order, by key', async () => {
    store(AboveTen);
    await show();
    await waitFor(() => expect(shownKeys(0, 1)).toEqual(['R500']));
    await pause(150);
    expect(shownKeys(160, 161)).toEqual(['']);

    fireEvent.paste(screen.getByTestId('revogrid-stub'), { clipboardData: { getData: () => Array.from({ length: 170 }, () => '7').join('\n') } });
    const pasted = (): string[] => pendingSlices().flatMap((slice) => slice.edits.map((edit) => edit.rowKey));
    await waitFor(() => expect(pasted()).toEqual(ViewOrder.slice(0, 170)), { timeout: 5_000 });
  });

  it('totals of the filter follow a recalculation when its rows are the same', async () => {
    store(AboveTen);
    const client = await show();
    await waitFor(() => expect(props.pinnedBottomSource).toEqual([expect.objectContaining({ V: '62750' })]));
    queryAnswer = () => found([...ViewOrder].reverse(), '62751');
    await act(() => client.invalidateQueries({ queryKey: ['table-slice'] }));
    await waitFor(() => expect(props.pinnedBottomSource).toEqual([expect.objectContaining({ V: '62751' })]));
    expect(shownKeys(0, 1)).toEqual(['R500']);
  });

  it('a search in the value list asks the server after a pause, once, and keeps what is ticked', async () => {
    await show();
    fireEvent.click(document.querySelector('[data-tq-add]') as HTMLElement);
    fireEvent.click(await screen.findByText('H-S'));
    fireEvent.click(await screen.findByLabelText('Diesel (7)'));
    const input = document.querySelector<HTMLInputElement>('[data-tq-value-search]') as HTMLInputElement;
    for (const value of ['k', 'ke', 'ker']) fireEvent.change(input, { target: { value } });

    expect(await screen.findByLabelText('Kerosene (1)')).toBeTruthy();
    // In the body, never in the address: the text may be document data.
    expect(asked('/distinct').map((item) => item.body)).toEqual([null, { search: 'ker' }]);
    const ticked = screen.getByLabelText<HTMLInputElement>('Diesel');
    expect(ticked.checked).toBe(true);
    fireEvent.click(document.querySelector('[data-tq-apply]') as HTMLElement);
    await waitFor(() => expect(asked('/query').map((item) => item.body)).toEqual([{ filters: [{ col: 'S', op: 'in', vs: ['4'] }], sort: [] }]));
  });

  it('the set filter list is the server\'s: values of the whole column, «showing N of M»', async () => {
    await show();
    fireEvent.click(document.querySelector('[data-tq-add]') as HTMLElement);
    fireEvent.click(await screen.findByText('H-S'));
    expect(await screen.findByLabelText('Diesel (7)')).toBeTruthy();
    expect(document.querySelector('[data-tq-values-shown]')?.textContent).toContain('total=900');
    expect(asked('/distinct')).toHaveLength(1);
  });
});
