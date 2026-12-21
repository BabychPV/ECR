import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid, forgetAsOfRequired } from '../DocumentGrid';
import { compactSlice, headCoversSlice } from '../sliceFetch';
import { tableStatusKey } from '@/features/documents/tableStatusKey';

/**
 * ✎ perf-doc93: a table with added rows (HSE401, 6 430 rows) shows the FIRST SCREEN (`…/compact?rows=N`) while the
 * whole slice is still being read — and only for DISPLAY: a read-only grid, without totals and a status line. As soon as the
 * whole slice arrives, the ordinary grid replaces the display (totals, search, paste, edits — over ALL rows). A fixed table
 * does not ask for the first screen (one request, as it was).
 *
 * Mutations: remove the first-screen display → while the slice is coming there is no grid (red 1); show it after the whole slice too →
 * red 2; ask for the first screen for a fixed table → red 3.
 */
const gridProps: { readonly?: boolean; source?: unknown[]; pinnedBottomSource?: unknown[] }[] = [];

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { readonly?: boolean; source?: unknown[]; pinnedBottomSource?: unknown[] }) => {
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
});

function sliceOf(rows: number): TableSliceDto {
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
    rows: Array.from({ length: rows }, (_, i) => ({
      rowKey: `R${String(i + 1)}`, ordinal: i + 1, rowKind: 'Dynamic', label: null, rowVersion: 'AA==',
      cells: { V: String(i + 1) }, isOrphaned: false, style: null, defaults: null,
    })),
  } as unknown as TableSliceDto;
}

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

/** ✎ perf-open (all1217): the rest of the slice of a table with `total` rows in one request (`/compact`, a table smaller than `PagedFromRows`). */
function pageOf(_url: string, total: number): Response {
  return json(compactSlice(sliceOf(total)));
}

/** The rest of the slice after the first screen: a table smaller than `PagedFromRows` rows — one `/compact`. */
const isRest = (url: string): boolean => url.endsWith('/tables/1/compact');

function renderGrid(allowsDynamicRows: boolean, client: QueryClient): void {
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
          allowsDynamicRows={allowsDynamicRows}
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

describe('DocumentGrid: перший екран великої таблиці', () => {
  it('поки зріз іде — перші рядки лише для читання; зріз цілком — звичайна сітка', async () => {
    let releaseFull: (() => void) | undefined;
    const requested: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        requested.push(url);
        if (url.includes('/tables/1/compact?rows=')) {
          return json({ ...compactSlice(sliceOf(3)), totalRows: 500 });
        }

        if (isRest(url)) {
          await new Promise<void>((resolve) => {
            releaseFull = resolve;
          });
          return pageOf(url, 500);
        }

        return json([]);
      }),
    );

    renderGrid(true, new QueryClient({ defaultOptions: { queries: { retry: false } } }));

    const preview = await screen.findByTestId('revogrid-stub');
    expect(preview.dataset.readonly).toBe('true');
    expect(preview.dataset.rows).toBe('3');
    expect(document.querySelector('[data-slice-head-preview]')).not.toBeNull();
    expect(requested.some((u) => u.includes('/tables/1/compact?rows='))).toBe(true);

    releaseFull?.();

    await waitFor(() => expect(document.querySelector('[data-slice-head-preview]')).toBeNull());
    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe('500'));
  });

  it('фіксована таблиця першого екрана не питає', async () => {
    const requested: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        requested.push(url);
        if (url.endsWith('/tables/1/compact')) return json(compactSlice(sliceOf(2)));
        return json([]);
      }),
    );

    renderGrid(false, new QueryClient({ defaultOptions: { queries: { retry: false } } }));

    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe('2'));
    expect(requested.some((u) => u.includes('?rows='))).toBe(false);
  });
  /**
   * ✎ debts-1216-perf: a table with added rows that, per the document's table state, fits into the first screen — one request
   * for the whole slice: the first screen would be the same slice (Land: two identical 387 KB requests in parallel on open).
   * Mutation: remove `headIsWhole` from `enabled` — red (it asks `?rows=`).
   */
  it.each([
    ['вміщається — лише зріз цілком', 40, false],
    ['більша за перший екран — перший екран теж', 500, true],
  ])('стан таблиць: %s', async (_name, rowCount, headAsked) => {
    const requested: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        requested.push(url);
        if (url.includes('/tables/1/compact?rows=')) return json({ ...compactSlice(sliceOf(3)), totalRows: rowCount });
        if (isRest(url)) return pageOf(url, rowCount);
        return json([]);
      }),
    );
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(tableStatusKey(1, 202609), [
      { tableDefId: 1, rowCount, sheetCode: 'S', errorCount: null, warningCount: null, filledCells: 0, inputCells: 0, isClosed: false },
    ]);

    renderGrid(true, client);

    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe(String(rowCount)));
    expect(requested.some((u) => u.includes('/tables/1/compact?rows='))).toBe(headAsked);
  });
});

/**
 * ✎ perf-open (all1217): first read — the first screen first, the whole slice only when the table is larger. The table state is not there yet,
 * and the table fits into the first screen (Land: 3 rows × 439 columns) — ONE request, and the grid is ordinary (not a display). A larger
 * table — the whole slice only AFTER the first screen (not in parallel).
 * Mutations: bring back the parallel read (the whole slice without waiting for the first screen) → red "order"; do not take the first
 * screen as the slice when it holds the table → red "one request".
 */
describe('DocumentGrid: перший екран перед зрізом цілком', () => {
  it('таблиця вміщається в перший екран — один запит і звичайна сітка', async () => {
    const requested: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        requested.push(url);
        if (url.includes('/tables/1/compact?rows=')) return json({ ...compactSlice(sliceOf(3)), totalRows: 3 });
        if (url.endsWith('/tables/1/compact')) return json(compactSlice(sliceOf(3)));
        return json([]);
      }),
    );

    renderGrid(true, new QueryClient({ defaultOptions: { queries: { retry: false } } }));

    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe('3'));
    expect(document.querySelector('[data-slice-head-preview]')).toBeNull();
    expect(screen.getByTestId('revogrid-stub').dataset.readonly).toBe('false');
    expect(requested.filter((u) => u.includes('/tables/1/compact'))).toEqual([
      expect.stringContaining('/tables/1/compact?rows='),
    ]);
  });

  it('таблиця більша — зріз цілком лише після першого екрана', async () => {
    const order: string[] = [];
    let releaseHead: (() => void) | undefined;
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        if (url.includes('/tables/1/compact?rows=')) {
          order.push('head:start');
          await new Promise<void>((resolve) => {
            releaseHead = resolve;
          });
          order.push('head:end');
          return json({ ...compactSlice(sliceOf(3)), totalRows: 500 });
        }

        if (isRest(url)) {
          order.push('rest:start');
          return pageOf(url, 500);
        }

        return json([]);
      }),
    );

    renderGrid(true, new QueryClient({ defaultOptions: { queries: { retry: false } } }));

    await waitFor(() => expect(order).toContain('head:start'));
    expect(order).not.toContain('rest:start');
    releaseHead?.();

    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe('500'));
    expect(order).toEqual(['head:start', 'head:end', 'rest:start']);
  });
});

describe('headCoversSlice', () => {
  it('лише одна таблиця з цим описом і не більше рядків, ніж перший екран', () => {
    expect(headCoversSlice(undefined, 1)).toBe(false);
    expect(headCoversSlice([], 1)).toBe(false);
    expect(headCoversSlice([{ tableDefId: 1, rowCount: 100 }], 1)).toBe(true);
    expect(headCoversSlice([{ tableDefId: 1, rowCount: 101 }], 1)).toBe(false);
    expect(headCoversSlice([{ tableDefId: 2, rowCount: 5 }], 1)).toBe(false);
    // Two tables with the same description (sheet copies) — whose this is, is unknown: as before.
    expect(headCoversSlice([{ tableDefId: 1, rowCount: 5 }, { tableDefId: 1, rowCount: 900 }], 1)).toBe(false);
  });
});
