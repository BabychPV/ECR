import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ViewPortScrollEvent } from '@revolist/revogrid';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { pendingSlices, resetPending } from '../pendingStore';
import { DocumentGrid, forgetAsOfRequired } from '../DocumentGrid';
import { compactSlice } from '../sliceFetch';

/**
 * DESIGN-doc-server-paging PR 2 in the grid (replaces the perf-doc93 first-screen preview, `SliceHeadPreview`): a table opens
 * with ONE request (`…/compact?rows=N`: frame + first rows), the grid gets a FULL-LENGTH source at once (rows not loaded are
 * placeholders), the rows in view are read by position when the grid reports its viewport (`viewportscroll`), and the whole
 * slice (`GET …/tables/{id}`, `…/compact` without `rows`) is never asked.
 *
 * Mutations: read the whole slice again → red 1/3; give the grid only the loaded rows → red 1 (length); ignore `viewportscroll`
 * → red 2; open a small table with two requests → red 3.
 */
interface GridProps {
  columns?: { prop?: string }[];
  readonly?: boolean;
  source?: { __rowKey?: string }[];
  pinnedBottomSource?: unknown[];
  rowSize?: number;
  onViewportscroll?: (event: CustomEvent<ViewPortScrollEvent>) => void;
}
const gridProps: GridProps[] = [];
const warned = vi.hoisted(() => vi.fn());
vi.mock('@/shared/ui/notify', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/shared/ui/notify')>()), showWarning: warned }));

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: GridProps) => {
    gridProps.push(props);
    return <div data-testid="revogrid-stub" data-readonly={String(props.readonly === true)} data-rows={String(props.source?.length ?? 0)} />;
  },
}));

afterEach(() => {
  cleanup();
  forgetAsOfRequired();
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  gridProps.length = 0;
  warned.mockClear();
});

const Total = 500;
const PageRows = 50;

function sliceOf(from: number, count: number): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [
      {
        id: 1, code: 'V', header: 'Value', dataType: 'Decimal', defaultValue: null, displayFormat: null, isReadOnly: false,
        isRequired: false, isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 1, unitId: null, unitSymbol: null,
      },
    ],
    rows: Array.from({ length: count }, (_, i) => ({
      rowKey: `R${String(from + i + 1)}`, ordinal: from + i + 1, rowKind: 'Dynamic', label: null, rowVersion: 'AA==',
      cells: { V: String(from + i + 1) }, isOrphaned: false, style: null, defaults: null,
    })),
  } as unknown as TableSliceDto;
}

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

/** The paging server of a `total`-row table: open (frame + first rows) and pages by position. */
function stubPagingServer(total: number, totals: () => Promise<Response> = () => Promise.resolve(json([])), hasRowLabels?: boolean): string[] {
  const requested: string[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      requested.push(url);
      // A save on its way: these tests look at what the paste put into the store, before the server has it.
      if (init?.method === 'PATCH') return new Promise<Response>(() => undefined);
      const open = /\/tables\/1\/compact\?rows=(\d+)$/.exec(url);
      if (open !== null) {
        const rows = Math.min(total, Number(open[1]), PageRows);
        return json({ ...compactSlice(sliceOf(0, rows)), totalRows: total, rowsetToken: 't1', ...(hasRowLabels === undefined ? {} : { hasRowLabels }), paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows: PageRows } });
      }
      const page = /\/tables\/1\/rows\?from=(\d+)&count=(\d+)&rowset=t1$/.exec(url);
      if (page !== null) {
        const from = Number(page[1]);
        const count = Math.max(0, Math.min(Number(page[2]), total - from));
        // PR 1 contract: the rows as a compact slice of their own (the server sends no columns with a page).
        const rowsOnly = compactSlice(sliceOf(from, count));
        return json({ from, page: { ...rowsOnly, slice: { ...rowsOnly.slice, columns: [] } }, totalRows: total, rowsetToken: 't1', rowsetChanged: false });
      }

      if (url.endsWith('/tables/1/totals')) return totals();

      return json([]);
    }),
  );

  return requested;
}

function renderGrid(client: QueryClient, options: { reactStrictMode?: boolean } = {}): void {
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid
          documentId={1}
          tableInstanceId={1}
          tableDefId={1}
          periodKey={202609}
          periodEnd="2026-09-30"
          readOnly={false}
          allowsDynamicRows
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
    options,
  );
}

const lastProps = (): GridProps => gridProps[gridProps.length - 1] ?? {};
const tableReads = (requested: string[]): string[] => requested.filter((url) => url.includes('/tables/1'));
const wholeSliceReads = (requested: string[]): string[] => requested.filter((url) => /\/tables\/1(\/compact)?$/.test(url));

describe('DocumentGrid: paging (DESIGN-doc-server-paging PR 2)', () => {
  it('opens with one request; the grid is full-length at once and editable, rows not loaded are placeholders', async () => {
    const requested = stubPagingServer(Total);

    renderGrid(new QueryClient({ defaultOptions: { queries: { retry: false } } }));

    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe(String(Total)));
    // Not a read-only preview: the real grid, over the whole length.
    expect(screen.getByTestId('revogrid-stub').dataset.readonly).toBe('false');
    expect(document.querySelector('[data-slice-head-preview]')).toBeNull();

    const reads = tableReads(requested);
    expect(reads[0]).toMatch(/\/tables\/1\/compact\?rows=\d+$/);
    expect(reads.filter((url) => url.includes('/compact'))).toHaveLength(1);
    expect(wholeSliceReads(requested)).toEqual([]);

    // A loaded row has its key; the end of the table is a placeholder (empty key) until its page is read.
    const source = lastProps().source ?? [];
    expect(source[0]?.__rowKey).toBe('R1');
    expect(source[Total - 1]?.__rowKey).toBe('');
    // Totals are not summed over loaded pages only (a wrong number): the row keeps its place, empty (not 0), until the server's come.
    expect(lastProps().pinnedBottomSource).toEqual([expect.objectContaining({ V: '' })]);
  });

  it('the viewport reports the rows in view: their pages are read by position and the placeholders fill', async () => {
    const requested = stubPagingServer(Total);

    renderGrid(new QueryClient({ defaultOptions: { queries: { retry: false } } }));
    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe(String(Total)));

    // Before any scroll: the first viewport (open rows + the page under them), nothing near the end.
    await new Promise((resolve) => setTimeout(resolve, 150));
    const beforeScroll = requested.length;
    expect(tableReads(requested).every((url) => !url.includes(`from=${String(Total - PageRows)}&`))).toBe(true);

    const scroll = lastProps().onViewportscroll;
    expect(scroll).toBeTypeOf('function');
    // Jump to the end: the coordinate is in pixels (row index × row height).
    await act(async () => {
      scroll?.(new CustomEvent('viewportscroll', { detail: { dimension: 'rgRow', coordinate: 1_000_000 } }));
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    await waitFor(() => expect(lastProps().source?.[Total - 1]?.__rowKey).toBe(`R${String(Total)}`));
    const pages = tableReads(requested.slice(beforeScroll)).filter((url) => url.includes('/rows?'));
    expect(pages.some((url) => url.includes(`from=${String(Total - PageRows)}&`))).toBe(true);
    // Never the rows it flew past, never the whole slice.
    expect(pages.every((url) => Number(/from=(\d+)/.exec(url)?.[1]) >= Total - 4 * PageRows)).toBe(true);
    expect(wholeSliceReads(requested)).toEqual([]);
  });

  // ⛔ Runs 50924154815 / 50939832099 / 50944711481: after the jump RevoGrid emitted `rgRow@181972` (pixels: row 6499 × 28), and no
  // `/rows?` followed. The test above did not see it: it renders WITHOUT StrictMode, the app (`main.tsx`) renders with it, and there
  // the loader was left disposed after the first effect cleanup. The detail is RevoGrid 4.11's own type, one pixel offset per event.
  it('as in the app (StrictMode, RevoGrid 4.11 `viewportscroll` detail): one open request, a jump reads the page of the row under the pixel offset', async () => {
    const requested = stubPagingServer(Total);

    renderGrid(new QueryClient({ defaultOptions: { queries: { retry: false } } }), { reactStrictMode: true });
    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe(String(Total)));
    await new Promise((resolve) => setTimeout(resolve, 150));
    expect(tableReads(requested).filter((url) => url.includes('/compact'))).toHaveLength(1);
    const beforeScroll = requested.length;

    const rowSize = lastProps().rowSize ?? 0;
    expect(rowSize).toBeGreaterThan(0);
    // A horizontal scroll with the same offset is not a row position; then the jump to row 300 (page 6 of 50 rows).
    const columns: ViewPortScrollEvent = { dimension: 'rgCol', coordinate: 450 * rowSize, delta: 1 };
    const rows: ViewPortScrollEvent = { dimension: 'rgRow', coordinate: 300 * rowSize };
    await act(async () => {
      lastProps().onViewportscroll?.(new CustomEvent('viewportscroll', { detail: columns }));
      lastProps().onViewportscroll?.(new CustomEvent('viewportscroll', { detail: rows }));
      await new Promise((resolve) => setTimeout(resolve, 0));
    });

    await waitFor(() => expect(lastProps().source?.[300]?.__rowKey).toBe('R301'));
    const pages = tableReads(requested.slice(beforeScroll)).filter((url) => url.includes('/rows?'));
    expect(pages[0]).toContain('from=300&');
    expect(pages.some((url) => url.includes('from=450&'))).toBe(false);
  });

  it('a table that fits the open request: one request, every row', async () => {
    const requested = stubPagingServer(3);

    renderGrid(new QueryClient({ defaultOptions: { queries: { retry: false } } }));

    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe('3'));
    expect(lastProps().source?.map((row) => row.__rowKey)).toEqual(['R1', 'R2', 'R3']);
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(tableReads(requested)).toHaveLength(1);
    expect(wholeSliceReads(requested)).toEqual([]);
  });

  // Owner decision: the totals come on their own request after the first screen; hanging or refused, they block nothing.
  it.each([
    ['hangs', () => new Promise<Response>(() => undefined)],
    ['answers 503', () => Promise.resolve(new Response(JSON.stringify({ title: 'busy', status: 503 }), { status: 503, headers: { 'Content-Type': 'application/problem+json' } }))],
  ])('the totals request %s: the table is shown and editable, pages load, the totals row has no numbers', async (_, totals) => {
    const requested = stubPagingServer(Total, totals);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

    renderGrid(client, { reactStrictMode: true });
    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe(String(Total)));
    await waitFor(() => expect(requested.some((url) => url.endsWith('/totals'))).toBe(true));
    // After the open request, not with it.
    expect(requested.findIndex((url) => url.endsWith('/totals'))).toBeGreaterThan(requested.findIndex((url) => url.includes('/compact?rows=')));
    expect(screen.getByTestId('revogrid-stub').dataset.readonly).toBe('false');

    await act(async () => {
      lastProps().onViewportscroll?.(new CustomEvent('viewportscroll', { detail: { dimension: 'rgRow', coordinate: 300 * (lastProps().rowSize ?? 0) } }));
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    await waitFor(() => expect(lastProps().source?.[300]?.__rowKey).toBe('R301'));
    expect(lastProps().pinnedBottomSource).toEqual([expect.objectContaining({ V: '' })]);

    // A re-read of the sheet (recalculation, Refresh) ends without waiting for the totals.
    await act(() => client.invalidateQueries({ queryKey: ['table-slice'] }));
  });

  it('the label column is there from the first screen when the server says some row has a label, wherever it is', async () => {
    stubPagingServer(Total, undefined, true);
    renderGrid(new QueryClient({ defaultOptions: { queries: { retry: false } } }));
    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe(String(Total)));

    expect(lastProps().columns?.map((column) => column.prop)).toEqual(['__rowLabel', 'V']);
  });

  const pasteRows = (count: number): void => {
    const text = Array.from({ length: count }, () => '7').join('\n');
    fireEvent.paste(screen.getByTestId('revogrid-stub'), { clipboardData: { getData: () => text } });
  };
  const pastedKeys = (): string[] => pendingSlices().flatMap((slice) => slice.edits.map((edit) => `${edit.rowKey}@${String(edit.baseVersion)}`));

  it('a paste over rows not loaded reads them first and lands whole, each cell on its row and version', async () => {
    const requested = stubPagingServer(Total);
    renderGrid(new QueryClient({ defaultOptions: { queries: { retry: false } } }), { reactStrictMode: true });
    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe(String(Total)));
    await new Promise((resolve) => setTimeout(resolve, 150));
    expect(lastProps().source?.[219]?.__rowKey).toBe('');

    pasteRows(220);
    await waitFor(() => expect(pastedKeys()).toHaveLength(220), { timeout: 5_000 });
    expect(pastedKeys()[0]).toBe('R1@AA==');
    expect(pastedKeys()[219]).toBe('R220@AA==');
    expect(wholeSliceReads(requested)).toEqual([]);
  });

  it('a paste whose rows cannot be read is refused whole, with the reason', async () => {
    let failing = false;
    stubPagingServer(Total);
    const answer = globalThis.fetch;
    vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL, init?: RequestInit) =>
      failing && String(input).includes('/rows?') ? Promise.resolve(new Response('{"title":"x","status":500}', { status: 500, headers: { 'Content-Type': 'application/problem+json' } })) : answer(input, init)));
    renderGrid(new QueryClient({ defaultOptions: { queries: { retry: false } } }), { reactStrictMode: true });
    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe(String(Total)));
    await new Promise((resolve) => setTimeout(resolve, 150));

    failing = true;
    pasteRows(220);
    await waitFor(() => expect(document.body.textContent).toContain('grid.rowLoading'), { timeout: 5_000 });
    expect(pastedKeys()).toEqual([]);
  });

  /** RevoGrid tells its selection by an event on its container (`selection.ts`): a row of the table, or the pinned total row. */
  const select = (rowType: 'rgRow' | 'rowPinEnd', y: number): void => {
    screen.getByTestId('revogrid-stub').dispatchEvent(new CustomEvent('focuscell', { bubbles: true, detail: { rowType, colType: 'rgCol', focus: { x: 0, y }, end: { x: 0, y } } }));
  };
  const openAt = async (rowType: 'rgRow' | 'rowPinEnd', y: number): Promise<{ readonly requested: string[]; readonly arrive: () => void }> => {
    const requested = stubPagingServer(Total);
    const answer = globalThis.fetch;
    let arrive = (): void => undefined;
    const arrived = new Promise<void>((resolve) => { arrive = resolve; });
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (/from=(2|3|4)\d\d&/.test(String(input))) await arrived;
      return answer(input, init);
    }));
    renderGrid(new QueryClient({ defaultOptions: { queries: { retry: false } } }), { reactStrictMode: true });
    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe(String(Total)));
    await new Promise((resolve) => setTimeout(resolve, 150));
    select('rgRow', 219);
    if (rowType !== 'rgRow') select(rowType, y);

    return { requested, arrive };
  };

  it('a paste that waits for its rows lands where it was made, wherever the selection is by then, also on the total row', async () => {
    const { arrive } = await openAt('rgRow', 219);
    pasteRows(2);
    await waitFor(() => expect(document.querySelector('[data-paste-loading]')).not.toBeNull());
    expect(pastedKeys()).toEqual([]);

    select('rowPinEnd', 0);
    arrive();
    await waitFor(() => expect(pastedKeys()).toEqual(['R220@AA==', 'R221@AA==']));
    expect(warned).not.toHaveBeenCalled();
  });

  it('a paste on the total row is refused at once with a word: no row is read for it, nothing is written', async () => {
    const { requested, arrive } = await openAt('rowPinEnd', 0);
    const before = requested.length;
    arrive();
    pasteRows(2);
    expect(warned.mock.calls).toEqual([['⟦grid.pasteOnTotals⟧']]);
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(requested.slice(before).filter((url) => url.includes('/rows'))).toEqual([]);
    expect(pastedKeys()).toEqual([]);
  });

  it('the table is closed while a paste waits for its rows: nothing is written, and the person is told', async () => {
    const { arrive } = await openAt('rgRow', 219);
    pasteRows(2);
    cleanup();
    arrive();
    await waitFor(() => expect(warned.mock.calls).toEqual([['⟦grid.pasteTableClosed⟧']]));
    expect(pastedKeys()).toEqual([]);
  });

  it('server totals are shown for the whole table, not for the loaded rows', async () => {
    const answer = { columns: { V: { sum: '125250', count: Total } }, watermark: 'AAAAAAAAAAk=', totalRows: Total, rowsetToken: 't1' };
    stubPagingServer(Total, () => Promise.resolve(json(answer)));

    renderGrid(new QueryClient({ defaultOptions: { queries: { retry: false } } }), { reactStrictMode: true });

    await waitFor(() => expect(lastProps().pinnedBottomSource).toEqual([expect.objectContaining({ V: '125250' })]));
  });
});
