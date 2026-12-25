import { afterEach, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { DocumentGrid, forgetAsOfRequired } from '../DocumentGrid';
import { compactSlice } from '../sliceFetch';

/**
 * D-5: every row of a table of 5,000 rows holds another closed registry entry. The names are asked for the rows that are read, a page of
 * rows with one request: the number follows what a person sees and not the size of the table.
 */
const Total = 5000;
const PageRows = 100;
const FirstId = 10_000;

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { source?: unknown[] }) => <div data-testid="revogrid-stub" data-rows={String(props.source?.length ?? 0)} />,
}));

afterEach(() => {
  cleanup();
  forgetAsOfRequired();
  vi.unstubAllGlobals();
});

function sliceOf(from: number, count: number): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [
      {
        id: 1, code: 'V', header: 'Value', dataType: 'Lookup', defaultValue: null, displayFormat: null, isReadOnly: false,
        isRequired: false, isRequiredByMethodology: false, lookupRegistryDefId: 7, ordinal: 1, unitId: null, unitSymbol: null,
      },
    ],
    rows: Array.from({ length: count }, (_, i) => ({
      rowKey: `R${String(from + i + 1)}`, ordinal: from + i + 1, rowKind: 'Dynamic', label: null, rowVersion: 'AA==',
      cells: { V: FirstId + from + i }, isOrphaned: false, style: null, defaults: null,
    })),
  } as unknown as TableSliceDto;
}

it('one request for the names of a screen, and only for rows that are read', async () => {
  const names: number[][] = [];
  let read = 0;
  let pages = 0;
  const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      const rowset = { totalRows: Total, rowsetToken: 't1' };
      if (url.includes('/tables/1/compact?rows=')) {
        pages += 1;
        read = Math.max(read, PageRows);
        return json({ ...compactSlice(sliceOf(0, PageRows)), ...rowset, paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows: PageRows } });
      }
      const page = /\/tables\/1\/rows\?from=(\d+)&count=(\d+)/.exec(url);
      if (page !== null) {
        const [from, count] = [Number(page[1]), Number(page[2])];
        pages += 1;
        read = Math.max(read, from + count);
        const rows = compactSlice(sliceOf(from, count));
        return json({ from, page: { ...rows, slice: { ...rows.slice, columns: [] } }, ...rowset, rowsetChanged: false });
      }
      if (/\/registries\/REG7\/entries\/\d/.test(url)) {
        names.push([Number(/entries\/(\d+)/.exec(url)?.[1])]);
        return json({ id: names.at(-1)?.[0], code: 'X', displayL10n: { values: { en: 'X' } }, validFrom: null, validTo: '2020-01-01' });
      }
      if (url.includes('/registries/REG7/entries/names')) {
        const ids = new URL(url, 'http://x').searchParams.getAll('ids').map(Number);
        names.push(ids);
        return json(ids.map((id) => ({ id, code: `E${String(id)}`, displayL10n: { values: { en: `Entry ${String(id)}` } }, validFrom: null, validTo: '2020-01-01' })));
      }
      if (url.includes('/registries/REG7/entries')) return json([]);
      if (/registries|lookup-targets/.test(url)) return json([{ id: 7, code: 'REG7', nameL10n: { values: { en: 'Fields' } } }]);
      return json([]);
    }),
  );

  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentGrid
          documentId={1} tableInstanceId={1} tableDefId={1} periodKey={202609} periodEnd="2026-09-30"
          readOnly={false} allowsDynamicRows maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.rows).toBe(String(Total)));
  await waitFor(() => expect(names.flat()).toContain(FirstId));
  await new Promise((resolve) => setTimeout(resolve, 400));

  expect(names.length).toBeLessThanOrEqual(pages);
  expect(names[0]?.length).toBeGreaterThanOrEqual(PageRows);
  const asked = names.flat();
  expect(new Set(asked).size).toBe(asked.length);
  expect(Math.max(...asked)).toBeLessThan(FirstId + read);
  expect(read).toBeLessThan(1000);
});
