import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { PageTable } from '@/features/documents/tablesByMonth';
import { submissionTargetKey } from '@/features/workflow/api';
import { SheetTables } from '../SheetTables';

/** F337: a table of source events is read, saved and decided on in its own month, and its heading says which month that is. */
vi.mock('@/features/grid/DocumentGrid', () => ({
  DocumentGrid: (props: { tableInstanceId: number; periodKey: number; periodEnd: string | null; sheetState?: string; ownMonth?: boolean }) => (
    <div data-testid={`grid-${String(props.tableInstanceId)}`}>
      {[props.periodKey, props.periodEnd, props.sheetState, props.ownMonth === true].join(' ')}
    </div>
  ),
}));

const January = 209901;
const table = (tableInstanceId: number, name: string, more: Partial<PageTable>): PageTable =>
  ({
    allowsDynamicRows: true, maxDynamicRows: null, sheetCode: 'S1', sheetDefId: 1, sheetNameL10n: { values: { en: 'Sheet' } }, sheetOrdinal: 1,
    tableCode: name, tableDefId: tableInstanceId, tableInstanceId, tableNameL10n: { values: { en: name } }, tableOrdinal: tableInstanceId, ...more,
  }) as unknown as PageTable;

function show(tables: readonly PageTable[]): void {
  // Without an observer every table is mounted at once.
  vi.stubGlobal('IntersectionObserver', undefined);
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ periodKey: January, tables: [] }), { status: 200, headers: { 'Content-Type': 'application/json' } })));
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(submissionTargetKey(1, 1, January, null), {
    monthColumns: [
      { tableDefId: 3, columnCode: '', monthNumber: 1, periodKey: January, sheetStatus: 'Approved' },
      { tableDefId: 3, columnCode: '', monthNumber: 3, periodKey: 209903, sheetStatus: 'Submitted' },
    ],
  });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SheetTables documentId={1} periodKey={January} periodEnd="2099-01-31" readOnly={false} sheetState="Approved" tables={tables} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

describe('SheetTables with a table of source events', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('gives the grid the month of the table with the end and the state of that month; the other tables stay on the year', () => {
    show([table(3, 'EVENTS', { monthInstances: [], shownPeriodKey: 209903, shownPeriodEnd: '2099-03-31' }), table(2, 'MANUAL', {})]);

    expect(screen.getByTestId('grid-3').textContent).toBe(`209903 2099-03-31 Submitted true`);
    expect(screen.getByTestId('grid-2').textContent).toBe(`${String(January)} 2099-01-31 Approved false`);
    expect([...document.querySelectorAll('[data-table-month]')].map((node) => node.getAttribute('data-table-month'))).toEqual(['209903']);
  });

  it('names the month also when it is the first one', () => {
    show([table(3, 'EVENTS', { monthInstances: [] })]);
    expect(document.querySelector('[data-table-month]')?.getAttribute('data-table-month')).toBe(String(January));
    expect(document.querySelector('[data-table-month]')?.textContent).toMatch(/2099/);
  });
});
