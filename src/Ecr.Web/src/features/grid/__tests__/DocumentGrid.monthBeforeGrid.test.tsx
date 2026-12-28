import { createElement } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { submissionTargetKey } from '@/features/workflow/api';
import { forgetMonthColumn, publishChosenMonth, showMonthColumn } from '@/features/workflow/decisionTarget';
import { DocumentGrid } from '../DocumentGrid';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';

/**
 * A month is chosen in the strip of a year's document before its table is there. Seen by a tester: title and strip said September, the table stayed on
 * its first columns, a second click repaired it. The grid took the wish that was there before it for one already carried out.
 */
const revo = {
  scrollToColumnIndex: vi.fn((_index?: number) => Promise.resolve()),
  setCellsFocus: vi.fn(() => Promise.resolve()),
};

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => createElement('revo-grid', { ref: (node: HTMLElement | null) => { if (node !== null) Object.assign(node, revo); } }),
}));

const column = (code: string, ordinal: number): ColumnDto => ({
  code, dataType: 'Decimal', defaultValue: null, displayFormat: null, header: code, id: ordinal + 1, isReadOnly: false, isRequired: false,
  isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal, scale: 2, unitId: null, unitSymbol: null,
});
const Months = Array.from({ length: 12 }, (_, i) => `M${String(i + 1)}`);
const Year = 202601;
const slice: TableSliceDto = {
  cellConfirmations: {}, cellPermissions: {}, periodKey: Year, tableInstanceId: 1,
  columns: [column('TEXT', 0), ...Months.map((code, i) => column(code, i + 1))],
  rows: [{ cells: {}, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowVersion: 'v1', rowKind: 'Item' }],
};
const monthColumns = Months.map((columnCode, i) => ({ tableDefId: 9, columnCode, monthNumber: i + 1, periodKey: Year + i, status: 'Draft' }));

let answer: () => void = () => undefined;
let client: QueryClient;

const table = (): ReturnType<typeof render> =>
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={9} sheetDefId={5} periodKey={Year} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
const monthsArrive = (): void => { client.setQueryData(submissionTargetKey(1, 5, Year, null), { monthColumns }); };
const drawn = (): Promise<void> => waitFor(() => expect(document.querySelector('revo-grid')).not.toBeNull());

beforeEach(() => {
  revo.scrollToColumnIndex.mockClear();
  revo.setCellsFocus.mockClear();
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const arrived = new Promise<void>((resolve) => { answer = resolve; });
  vi.stubGlobal('fetch', vi.fn(async () => {
    await arrived;
    return new Response(JSON.stringify(slice), { status: 200, headers: { 'Content-Type': 'application/json' } });
  }));
});

afterEach(() => {
  forgetMonthColumn();
  publishChosenMonth(1, null);
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('a month chosen before the table is there', () => {
  it('chosen before the table is even mounted: its column is shown when the table comes', async () => {
    monthsArrive();
    showMonthColumn(1, 202609);
    table();
    answer();
    await waitFor(() => expect(revo.scrollToColumnIndex).toHaveBeenCalledWith(9));
    expect(revo.setCellsFocus).not.toHaveBeenCalled();
  });

  it('two choices while the rows are on their way: the last one', async () => {
    monthsArrive();
    table();
    act(() => { showMonthColumn(1, 202602); });
    act(() => { showMonthColumn(1, 202609); });
    answer();
    await waitFor(() => expect(revo.scrollToColumnIndex).toHaveBeenCalledWith(9));
    expect(revo.scrollToColumnIndex).not.toHaveBeenCalledWith(2);
  });

  it('the months of the columns come after the rows: the wish waits for them too', async () => {
    table();
    answer();
    await drawn();
    act(() => { showMonthColumn(1, 202609); });
    expect(revo.scrollToColumnIndex).not.toHaveBeenCalled();
    act(monthsArrive);
    await waitFor(() => expect(revo.scrollToColumnIndex).toHaveBeenCalledWith(9));
  });

  it('carried out once: a table that comes later stays where it is', async () => {
    monthsArrive();
    showMonthColumn(1, 202609);
    const first = table();
    answer();
    await waitFor(() => expect(revo.scrollToColumnIndex).toHaveBeenCalledWith(9));
    first.unmount();
    revo.scrollToColumnIndex.mockClear();
    table();
    await drawn();
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 50)); });
    expect(revo.scrollToColumnIndex).not.toHaveBeenCalled();
  });

  it('the person went elsewhere meanwhile: the old wish is not carried out', async () => {
    monthsArrive();
    showMonthColumn(1, 202609);
    forgetMonthColumn();
    table();
    answer();
    await drawn();
    await act(async () => { await new Promise((resolve) => setTimeout(resolve, 50)); });
    expect(revo.scrollToColumnIndex).not.toHaveBeenCalled();
  });
});

/** F338: September was chosen while another table was open; the table opened after it stood on January under a title that said September. */
describe('a table opened after the month was chosen', () => {
  const quiet = (): Promise<void> => act(async () => { await new Promise((resolve) => setTimeout(resolve, 50)); });

  it('starts on the month of the page, without taking the focus', async () => {
    monthsArrive();
    showMonthColumn(1, 202609);
    publishChosenMonth(1, 202609);
    const first = table();
    answer();
    await waitFor(() => expect(revo.scrollToColumnIndex).toHaveBeenCalledWith(9));
    first.unmount();
    revo.scrollToColumnIndex.mockClear();

    table();
    await waitFor(() => expect(revo.scrollToColumnIndex).toHaveBeenCalledWith(9));
    await quiet();
    expect(revo.scrollToColumnIndex).toHaveBeenCalledTimes(1);
    expect(revo.setCellsFocus).not.toHaveBeenCalled();
  });

  it('waits for the months of its columns', async () => {
    publishChosenMonth(1, 202609);
    table();
    answer();
    await drawn();
    await quiet();
    expect(revo.scrollToColumnIndex).not.toHaveBeenCalled();
    act(monthsArrive);
    await waitFor(() => expect(revo.scrollToColumnIndex).toHaveBeenCalledWith(9));
  });

  it('is not moved by a month that becomes the one of the page later', async () => {
    monthsArrive();
    table();
    answer();
    await drawn();
    await quiet();
    publishChosenMonth(1, 202609);
    act(() => { client.setQueryData(submissionTargetKey(1, 5, Year, null), { monthColumns: monthColumns.map((month) => ({ ...month, status: 'Submitted' })) }); });
    await quiet();
    expect(revo.scrollToColumnIndex).not.toHaveBeenCalled();
  });
});
