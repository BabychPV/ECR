import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid, forgetAsOfRequired } from '../DocumentGrid';
import { compactSlice } from '../sliceFetch';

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

        if (url.endsWith('/tables/1/compact')) {
          await new Promise<void>((resolve) => {
            releaseFull = resolve;
          });
          return json(compactSlice(sliceOf(500)));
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
});
