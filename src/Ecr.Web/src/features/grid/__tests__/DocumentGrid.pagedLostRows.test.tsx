import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, configure, render, renderHook, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { DocumentGrid } from '../DocumentGrid';
import { resetRowAttentionForTests, useTableAttention, type TableAttention } from '../rowAttentionStore';
import { compactSlice } from '../sliceFetch';

/**
 * What Issues is told about a table longer than one page: the rows with a lost reference of the WHOLE table right after opening, whatever
 * page is loaded, and their number when there are more than the server lists. A table of one page asks nothing.
 */
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (next: { source?: { __rowKey?: string }[] }) => <div data-testid="revogrid-stub" data-first={next.source?.[0]?.__rowKey ?? ''} data-next={String(next.source?.[PageRows]?.__rowKey ?? '')} data-placeholder={String(next.source?.[1499]?.__rowKey ?? '')} />,
}));
configure({ asyncUtilTimeout: 8_000 });
vi.setConfig({ testTimeout: 40_000 });

const PageRows = 50;
const Period = 202609;
let total = 2000;
let lost: string[] = [];
let listed = 200;
let asked: string[] = [];
let lostFails = false;
const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
const positionOf = (rowKey: string): number => Number(rowKey.slice(1)) - 1;
const keysFrom = (from: number, count: number): string[] => Array.from({ length: Math.max(0, Math.min(count, total - from)) }, (_, i) => `R${String(from + i + 1)}`);

function sliceOf(rowKeys: readonly string[]): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: Object.fromEntries(rowKeys.map((rowKey) => [`${rowKey}:V`, 'PeriodClosed'])),
    periodKey: Period, tableInstanceId: 1,
    columns: [{
      id: 1, code: 'V', header: 'Value', dataType: 'Decimal', defaultValue: null, displayFormat: null, isReadOnly: false,
      isRequired: false, isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 1, unitId: null, unitSymbol: null,
    }],
    rows: rowKeys.map((rowKey) => ({
      rowKey, ordinal: positionOf(rowKey) + 1, rowKind: 'Item', label: `Row ${rowKey}`, rowVersion: 'v1', cells: { V: '1' },
      isOrphaned: lost.includes(rowKey), style: null, defaults: null,
    })),
  } as unknown as TableSliceDto;
}

function pageOf(from: number | null, rowKeys: readonly string[]): object {
  const rows = compactSlice(sliceOf(rowKeys));

  return { from, page: { ...rows, slice: { ...rows.slice, columns: [] } }, totalRows: total, rowsetToken: 't1', rowsetChanged: false };
}

function answer(input: RequestInfo | URL): Response {
  const url = new URL(String(input), 'http://localhost');
  if (url.pathname.endsWith('/rows/lost-references')) {
    asked.push(url.pathname);
    if (lostFails) return new Response(JSON.stringify({ title: 'x', status: 500 }), { status: 500, headers: { 'Content-Type': 'application/json' } });
    const first = lost.slice(0, listed);

    return json({ total: lost.length, positions: first.map(positionOf), page: pageOf(null, first) });
  }
  if (url.pathname.endsWith('/compact')) {
    return json({ ...compactSlice(sliceOf(keysFrom(0, PageRows))), totalRows: total, rowsetToken: 't1', paging: { cellBudget: 0, minRows: 0, maxRows: 2000, pageRows: PageRows } });
  }
  if (url.pathname.endsWith('/rows')) return json(pageOf(Number(url.searchParams.get('from')), keysFrom(Number(url.searchParams.get('from')), Number(url.searchParams.get('count')))));

  return json([]);
}

beforeEach(() => {
  total = 2000;
  lost = ['R4', 'R1500'];
  listed = 200;
  asked = [];
  lostFails = false;
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => Promise.resolve(answer(input))));
});

afterEach(() => {
  cleanup();
  resetRowAttentionForTests();
  vi.unstubAllGlobals();
});

async function open(): Promise<{ client: QueryClient; attention: () => TableAttention | undefined }> {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const store = renderHook(() => useTableAttention());
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={Period} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.first).toBe('R1'));

  return { client, attention: () => store.result.current.find((table) => table.tableInstanceId === 1) };
}

describe('rows with a lost reference of a long table', () => {
  it('a row of a page never read is in the list, with its name, number and reason; the grid itself does not get it', async () => {
    const { attention } = await open();
    await waitFor(() => expect(attention()?.rows.map((row) => [row.rowKey, row.rowLabel, row.rowOrdinal])).toEqual([['R4', 'Row R4', 4], ['R1500', 'Row R1500', 1500]]));
    expect(attention()?.rows[1]?.reason).toContain('grid.rowAttention.locked');
    expect(attention()?.lostTotal).toBe(2);
    expect(screen.getByTestId('revogrid-stub').dataset.placeholder).toBe('');
  });

  it('the list follows a re-read of the table', async () => {
    const { client, attention } = await open();
    await waitFor(() => expect(attention()?.rows).toHaveLength(2));
    lost = ['R1700'];
    await act(() => client.invalidateQueries({ queryKey: ['table-slice'] }));
    await waitFor(() => expect(attention()?.rows.map((row) => row.rowKey)).toEqual(['R1700']));
  });

  it('more rows than the server lists: their number is known', async () => {
    lost = keysFrom(100, 900);
    const { attention } = await open();
    await waitFor(() => expect(attention()?.lostTotal).toBe(900));
    expect(attention()?.rows).toHaveLength(200);
  });

  it('the read fails: the loaded rows are listed and it is told that the rest is not checked; a read that succeeds takes it back', async () => {
    lostFails = true;
    const { client, attention } = await open();
    await waitFor(() => expect(attention()?.lostUnread).toBe(true));
    expect(attention()?.rows.map((row) => row.rowKey)).toEqual(['R4']);
    lostFails = false;
    await act(() => client.invalidateQueries({ queryKey: ['table-slice'] }));
    await waitFor(() => expect(attention()?.rows).toHaveLength(2));
    expect(attention()?.lostUnread).toBe(false);
  });

  it.each([['500', 500], ['403', 403], ['no answer', null]] as const)('the read fails (%s): the rows stay on the screen and the next page still comes', async (_name, status) => {
    vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => {
      const url = new URL(String(input), 'http://localhost');
      if (!url.pathname.endsWith('/rows/lost-references')) return Promise.resolve(answer(input));
      asked.push(url.pathname);
      if (status === null) return new Promise<Response>(() => undefined);

      return Promise.resolve(new Response(JSON.stringify({ title: 'x', status }), { status, headers: { 'Content-Type': 'application/json' } }));
    }));
    const { attention } = await open();
    await waitFor(() => expect(asked).not.toEqual([]));
    if (status !== null) await waitFor(() => expect(attention()?.lostUnread).toBe(true));
    await waitFor(() => expect(screen.getByTestId('revogrid-stub').dataset.next).toBe('R51'));
    expect(screen.getByTestId('revogrid-stub').dataset.first).toBe('R1');
    expect(attention()?.rows.map((row) => row.rowKey)).toEqual(['R4']);
  });

  it('closed months are one sentence about the columns, not a list of the rows that happen to be loaded', async () => {
    const { attention } = await open();
    await waitFor(() => expect(attention()?.lockedMonths).toBe('Value'));
    expect(attention()?.lockedRows ?? []).toEqual([]);
  });

  it('a table of one page asks nothing and keeps its list of closed rows', async () => {
    total = 40;
    lost = ['R4'];
    const { attention } = await open();
    await waitFor(() => expect(attention()?.rows.map((row) => row.rowKey)).toEqual(['R4']));
    expect(attention()?.lockedRows).toHaveLength(40);
    expect(asked).toEqual([]);
  });
});
