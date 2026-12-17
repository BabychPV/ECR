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
 * perf-doc93: перелік цілей Lookup (`GET /api/v1/registries?includePermitHeaders=true`) запитується ОДРАЗУ, паралельно
 * зі зрізом, а не після нього (HSE401: перелік чекав 6 430-рядковий зріз і ще раз перебудовував сітку перед першою
 * коміркою). Мутація: прибрати попередній запит у `DocumentGrid` → поки зріз їде, переліку не питають → червоне.
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => <div data-testid="revogrid-stub" />,
}));

afterEach(() => {
  cleanup();
  forgetAsOfRequired();
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

function headOf(dataType: 'Lookup' | 'Decimal'): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [
      {
        id: 1, code: 'V', header: 'Value', dataType, defaultValue: null, displayFormat: null, isReadOnly: false,
        isRequired: false, isRequiredByMethodology: false, lookupRegistryDefId: dataType === 'Lookup' ? 42 : null, ordinal: 1,
        unitId: null, unitSymbol: null,
      },
    ],
    rows: [{
      rowKey: 'R1', ordinal: 1, rowKind: 'Dynamic', label: null, rowVersion: 'AA==', cells: {}, isOrphaned: false,
      style: null, defaults: null,
    }],
  } as unknown as TableSliceDto;
}

function renderWithHead(dataType: 'Lookup' | 'Decimal'): string[] {
  const requested: string[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      requested.push(url);
      const json = (body: unknown): Response =>
        new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
      if (url.includes('/api/v1/registries?')) {
        return json([{ id: 42, code: 'REG_A', nameL10n: { en: 'A' }, kind: 'Dictionary', isTemporal: false }]);
      }
      if (url.includes('/api/v1/registries/REG_A/entries')) return json([]);
      if (url.includes('/tables/1/compact?rows=')) return json({ ...compactSlice(headOf(dataType)), totalRows: 500 });

      // Зріз цілком (і решта) не відповідає: перевірка — що перелік не чекає на нього.
      return await new Promise<Response>(() => undefined);
    }),
  );

  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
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
  );

  return requested;
}

describe('DocumentGrid: перелік цілей Lookup — паралельно зі зрізом', () => {
  it('таблиця з Lookup питає перелік довідників, поки зріз цілком ще не прийшов', async () => {
    const requested = renderWithHead('Lookup');

    await waitFor(() => expect(requested.some((u) => u.includes('/api/v1/registries?includePermitHeaders=true'))).toBe(true));
    // ✎ perf-open (all1217): решта зрізу — сторінками (`compact?offset=…`), а не одним `/compact`.
    expect(requested.some((u) => u.includes('/tables/1/compact?offset='))).toBe(true);
  });

  // debts-1216 (#2): записи довідника теж не чекають зрізу — колонки відомі з першого екрана. Мутація: брати Lookup-колонки
  // лише зі зрізу цілком (`data?.columns`) → записи питаються після зрізу → червоне.
  it('записи довідника Lookup-колонки питаються, поки зріз цілком ще не прийшов', async () => {
    const requested = renderWithHead('Lookup');

    await waitFor(() => expect(requested.some((u) => u.includes('/api/v1/registries/REG_A/entries'))).toBe(true));
  });

  it('таблиця без Lookup переліку довідників не питає', async () => {
    const requested = renderWithHead('Decimal');

    await screen.findByTestId('revogrid-stub');
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(requested.some((u) => u.includes('/api/v1/registries'))).toBe(false);
  });
});
