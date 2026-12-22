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
 * perf-doc93: the list of Lookup targets (`GET /api/v1/registries?includePermitHeaders=true`) is requested IMMEDIATELY, in parallel
 * with the slice, not after it (HSE401: the list waited for the 6,430-row slice and rebuilt the grid once more before the first
 * cell). Mutation: remove the early request in `DocumentGrid` → while the slice is in flight, the list is not requested → red.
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
      if (url.includes('/tables/1/compact?rows=')) {
        return json({ ...compactSlice(headOf(dataType)), totalRows: 500, rowsetToken: 't1', paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows: 100 } });
      }

      // ✎ Paging: the table's rows (pages) do not respond: the check - that the list does not wait for them.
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
    // The rows are still in flight (a page read), and the whole slice is never asked (paging).
    expect(requested.some((u) => u.includes('/tables/1/rows?from=0'))).toBe(true);
    expect(requested.some((u) => /\/tables\/1(\/compact)?$/.test(u))).toBe(false);
  });

  // debts-1216 (#2): reference entries also do not wait for the slice - columns are known from the first screen. Mutation: take Lookup columns
  // only from the whole slice (`data?.columns`) → entries are requested after the slice → red.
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
