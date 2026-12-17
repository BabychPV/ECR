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
 * ✎ perf-doc93: таблиця з додаваними рядками (HSE401, 6 430 рядків) показує ПЕРШИЙ ЕКРАН (`…/compact?rows=N`), поки
 * зріз цілком ще читається, — і лише для ПОКАЗУ: сітка тільки для читання, без підсумків і рядка стану. Щойно приходить
 * зріз цілком, показ змінює звичайна сітка (підсумки, пошук, вставка, правки — по ВСІХ рядках). Фіксована таблиця
 * першого екрана не питає (один запит, як і було).
 *
 * Мутації: прибрати показ першого екрана → поки зріз іде, сітки немає (червоне 1); показувати його й після зрізу цілком →
 * червоне 2; питати перший екран для фіксованої таблиці → червоне 3.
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

/** ✎ perf-open (all1217): сторінка зрізу (`compact?offset=&rows=`) чи решта одним запитом (`/compact`) таблиці з `total` рядків — як сервер. */
function pageOf(url: string, total: number): Response {
  const q = new URL(url, 'http://x').searchParams;
  const offset = Number(q.get('offset') ?? '0');
  const all = sliceOf(total);
  const rows = q.has('rows') ? all.rows.slice(offset, offset + Number(q.get('rows'))) : all.rows;
  return json({ ...compactSlice({ ...all, rows }), totalRows: total });
}

/** Решта зрізу після першого екрана: сторінка (`?offset=`) чи, для таблиці менше `PagedFromRows` рядків, один `/compact`. */
const isRest = (url: string): boolean => url.includes('/tables/1/compact?offset=') || url.endsWith('/tables/1/compact');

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
   * ✎ debts-1216-perf: таблиця з додаваними рядками, що за станом таблиць документа вміщається в перший екран, — один запит
   * зрізу цілком: перший екран був би тим самим зрізом (Land: два однакові запити по 387 КБ паралельно на відкритті).
   * Мутація: прибрати `headIsWhole` з `enabled` — червоне (питає `?rows=`).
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
 * ✎ perf-open (all1217): перше читання — спершу перший екран, зріз цілком лише коли таблиця більша. Стану таблиць ще немає,
 * а таблиця вміщається в перший екран (Land: 3 рядки × 439 колонок) — ОДИН запит, і сітка звичайна (не показ). Більша
 * таблиця — зріз цілком лише ПІСЛЯ першого екрана (не паралельно).
 * Мутації: повернути паралельне читання (зріз цілком без очікування першого екрана) → червоне «порядок»; не брати перший
 * екран за зріз, коли він вміщає таблицю → червоне «один запит».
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
    // Дві таблиці з тим самим описом (копії аркуша) — чия це, невідомо: як доти.
    expect(headCoversSlice([{ tableDefId: 1, rowCount: 5 }, { tableDefId: 1, rowCount: 900 }], 1)).toBe(false);
  });
});
