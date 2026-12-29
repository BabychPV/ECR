import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { TableSliceDto } from '@/api/types';
import { seedSlice } from '@/features/grid/paging/__tests__/paging.fixtures';
import { testTheme } from '@/test/render';
import { permitHistoryKey } from '../api';
import { RowPermitSection, type RowPermitCell } from '../RowPermitSection';
import { cellSplitRequest, closeCellSplit } from '../splitRequest';
import { historyOf, seaWaterRow } from './historyFixture';

/**
 * Feature (j) Inspector «Info»: j1b history of the permit cell with «Undo last», j1a «Add permit from date…» (default
 * date = the day after the current permit ends), j4 gap refusal with «move the start date» re-submitting the suggested
 * date, j2 «Edit parts» opening the split dialog, and the note on calculated cells.
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) =>
    params === undefined ? key : `${key} ${JSON.stringify(params)}`,
}));

const addRowPermit = vi.fn();
const undoRowPermit = vi.fn();
vi.mock('@/features/permits/history/api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/permits/history/api')>()),
  addRowPermit: (...args: unknown[]) => addRowPermit(...args) as unknown,
  undoRowPermit: (...args: unknown[]) => undoRowPermit(...args) as unknown,
  getPermitHistory: () => new Promise(() => undefined),
}));

afterEach(() => {
  cleanup();
  addRowPermit.mockReset();
  undoRowPermit.mockReset();
  closeCellSplit();
});

const slice = {
  tableInstanceId: 41,
  periodKey: 202602,
  columns: [
    { code: 'Permit', dataType: 'Lookup', lookupRegistryDefId: 90, header: 'Permit', unitSymbol: null },
    { code: 'Feb', dataType: 'Decimal', lookupRegistryDefId: null, header: 'Feb', unitSymbol: 'thousand m³' },
    { code: 'Total', dataType: 'Calculated', lookupRegistryDefId: null, header: 'Total', unitSymbol: null },
    { code: 'Sum', dataType: 'Formula', lookupRegistryDefId: null, header: 'Sum', unitSymbol: null },
  ],
  rows: [{ rowKey: 'R1', label: 'Sea Water Intake', rowVersion: 'AAAB', cells: {} }],
};

const entries = [
  { id: 11, code: 'KZ04TST00000004', display: 'KZ04TST00000004', validFrom: '2021-02-15', validTo: '2026-02-14' },
  { id: 12, code: 'KZ05TST00000005', display: 'KZ05TST00000005', validFrom: '2026-02-15', validTo: '2031-02-14' },
];

function show(cell: Partial<RowPermitCell>, rows = [seaWaterRow()], hasHidden = false, rights: Partial<TableSliceDto> = {}): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } });
  // ✎ Paging: the rows the grid has loaded (frame + page).
  seedSlice(client, { ...slice, ...rights } as unknown as TableSliceDto);
  client.setQueryData(queryKeys.registries.lookupTargets(), [{ id: 90, code: 'PRM_WATER', kind: 'PermitType', nameL10n: {} }]);
  client.setQueryData([...queryKeys.registries.entries('PRM_WATER'), 'document', 3], entries);
  client.setQueryData(permitHistoryKey(3, 202602), { ...historyOf(...rows), hasHidden });
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <RowPermitSection
          documentId={3}
          periodKey={202602}
          tableDefId={701}
          sheetCopyId={null}
          cell={{
            tableInstanceId: 41,
            periodKey: 202602,
            rowKey: 'R1',
            rowLabel: 'Sea Water Intake',
            columnCode: 'Permit',
            isCalculated: false,
            isReadOnly: false,
            value: '11',
            ...cell,
          }}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

function pickPermit(name: RegExp): void {
  fireEvent.click(screen.getByRole('textbox', { name: 'permits.history.permit' }));
  fireEvent.click(screen.getByRole('option', { name }));
}

describe('RowPermitSection (j1)', () => {
  it('says that a part of the history is hidden: under the list, at a hidden permit cell and at a hidden month cell', () => {
    const note = (): Element | null => document.querySelector('[data-permit-hidden]');
    const noMonths = seaWaterRow({ splitMonths: [] });
    show({}, [noMonths], true);
    expect(note()?.textContent).toBe('permits.history.hiddenCells');
    expect(document.querySelectorAll('[data-permit-history-item]')).toHaveLength(2);
    cleanup();
    show({ value: '' }, [], true);
    expect(note()).not.toBeNull();
    cleanup();
    show({ columnCode: 'Feb', value: '' }, [noMonths], true);
    expect(note()).not.toBeNull();
    cleanup();
    show({ columnCode: 'Feb', value: '' }, [noMonths], false);
    expect(note()).toBeNull();
    cleanup();
    show({ value: '' }, [], false);
    expect(note()).toBeNull();
  });

  it('j1b: the permit cell lists the history with who/when; Undo last undoes this row', async () => {
    undoRowPermit.mockResolvedValue(seaWaterRow());
    show({});

    const items = document.querySelectorAll('[data-permit-history-item]');
    expect(items).toHaveLength(2);
    expect(items[0]?.textContent).toContain('"until":"14.02.2026"');
    expect(items[1]?.textContent).toContain('"from":"15.02.2026"');
    expect(items[1]?.textContent).toContain('"user":"e2e-admin"');

    fireEvent.click(screen.getByRole('button', { name: 'permits.history.undo' }));
    await waitFor(() => expect(undoRowPermit).toHaveBeenCalledWith(3, { tableInstanceId: 41, rowKey: 'R1', columnCode: 'Permit' }));
  });

  it('j1a: Add permit from date — the default date is the day after the current permit ends', async () => {
    addRowPermit.mockResolvedValue(seaWaterRow());
    show({}, []);

    expect(screen.queryByRole('button', { name: 'permits.history.undo' })).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'permits.history.add' }));
    pickPermit(/KZ05TST00000005/);
    expect(screen.queryByRole('option', { name: /KZ04TST00000004/ })).toBeNull();
    expect(document.querySelector('[data-add-keeps]')?.textContent).toContain('"until":"14.02.2026","from":"15.02.2026"');
    fireEvent.click(screen.getByRole('button', { name: 'permits.history.addSubmit' }));

    await waitFor(() =>
      expect(addRowPermit).toHaveBeenCalledWith(3, {
        tableInstanceId: 41,
        rowKey: 'R1',
        columnCode: 'Permit',
        registryEntryId: 12,
        validFrom: '2026-02-15',
      }),
    );
    await waitFor(() => expect(document.querySelector('[data-permit-added]')).not.toBeNull());
  });

  it('j4: a gap names the days; «move the start date» re-submits the suggested date', async () => {
    addRowPermit.mockRejectedValueOnce(
      new EcrApiError({
        title: 'Gap',
        status: 422,
        errorCode: 'ECR-CELL-4223',
        correlationId: 'c',
        extensions2: { messageKey: 'err.ECR-CELL-4223.permitGap', next: 'KZ05TST00000005', days: '10.02–14.02.2026', suggestedFrom: '10.02.2026' },
      }),
    );
    addRowPermit.mockResolvedValueOnce(seaWaterRow());
    show({}, []);
    fireEvent.click(screen.getByRole('button', { name: 'permits.history.add' }));
    pickPermit(/KZ05TST00000005/);
    fireEvent.click(screen.getByRole('button', { name: 'permits.history.addSubmit' }));

    const alert = await screen.findByRole('alert');
    const move = within(alert).getByRole('button', { name: /permits\.history\.gapMove .*"date":"10\.02\.2026"/ });
    expect(within(alert).getByRole('button', { name: /permits\.history\.gapAdd/ })).toBeTruthy();

    // Fresh eyes 09.11 (j4 at 1335): the fixes are text links (wrap like text, no button nowrap) stacked in a column —
    // nothing runs past the narrow Inspector.
    expect(move.className).toMatch(/Anchor/);
    expect(move.className).not.toMatch(/Button/);
    expect(alert.querySelector('[data-gap-actions]')?.className).toMatch(/Stack/);
    fireEvent.click(move);

    await waitFor(() => expect(addRowPermit).toHaveBeenLastCalledWith(3, expect.objectContaining({ validFrom: '2026-02-10' })));
  });

  it('F13 p220 re-check j4: no start date closes the gap (suggestedFrom null) — only «add a permit», no «{…}» anywhere', async () => {
    addRowPermit.mockRejectedValueOnce(
      new EcrApiError({
        title: 'Gap',
        status: 422,
        errorCode: 'ECR-CELL-4223',
        correlationId: 'c',
        detail: 'Not saved: 10.02–14.02.2026 have no valid permit for this row. Add a permit for those days.',
        extensions2: { messageKey: 'err.ECR-CELL-4223.permitGapNoMove', next: 'KZ05TST00000005', days: '10.02–14.02.2026', suggestedFrom: null },
      }),
    );
    show({}, []);
    fireEvent.click(screen.getByRole('button', { name: 'permits.history.add' }));
    pickPermit(/KZ05TST00000005/);
    fireEvent.click(screen.getByRole('button', { name: 'permits.history.addSubmit' }));

    const gap = await waitFor(() => {
      const found = document.querySelector('[data-permit-gap]');
      expect(found).not.toBeNull();
      return found as HTMLElement;
    });
    expect(within(gap).getByRole('button', { name: /permits\.history\.gapAdd .*"days":"10\.02–14\.02\.2026"/ })).toBeTruthy();
    expect(gap.querySelector('[data-gap-move]')).toBeNull();
    expect(gap.textContent).not.toMatch(/\{\w+\}/);
  });

  it('j2: the split month cell shows the parts; Edit parts opens the split dialog for it', () => {
    show({ columnCode: 'Feb', value: '12.4' });

    expect(document.querySelectorAll('[data-permit-part]')).toHaveLength(2);
    fireEvent.click(screen.getByRole('button', { name: 'permits.history.editParts' }));
    expect(cellSplitRequest()).toEqual({
      documentId: 3,
      periodKey: 202602,
      tableInstanceId: 41,
      tableDefId: 701,
      sheetCopyId: null,
      rowKey: 'R1',
      columnCode: 'Feb',
    });
  });

  it('F200: a calculated number of a shared month - whose it is now, and the button that divides it, also in a read-only column', () => {
    const month = seaWaterRow().splitMonths[0]!;
    const cell = { columnCode: 'Feb', total: '12.4', parts: [null, null], isSplit: false, isCalculated: true };
    show({ columnCode: 'Feb', value: '12.4', isCalculated: true, isReadOnly: true }, [seaWaterRow({ splitMonths: [{ ...month, columnCodes: [], cells: [cell] }] })]);

    expect(document.querySelector('[data-permit-split-info]')?.textContent).toContain('permits.divide.why');
    fireEvent.click(screen.getByRole('button', { name: 'permits.divide.open' }));
    expect(cellSplitRequest()).toMatchObject({ rowKey: 'R1', columnCode: 'Feb' });
  });

  it.each([
    ['the whole table', { canStyle: false, deniedReason: 'InsufficientGrantLevel' }, 'deny.InsufficientGrantLevel'],
    ['this cell', { canStyle: true, deniedReason: null, styleDeniedCells: { 'R1:Feb': 'RowLocked' } }, 'deny.RowLocked'],
    ['the column', { canStyle: true, deniedReason: null, styleDeniedColumnCodes: ['Feb'] }, 'permits.divide.noRight'],
  ])('F07: who may not change the cell sees the reason at a closed button before typing any part (%s)', (_, access, reason) => {
    const month = seaWaterRow().splitMonths[0]!;
    const cell = { columnCode: 'Feb', total: '12.4', parts: [null, null], isSplit: false, isCalculated: true };
    show(
      { columnCode: 'Feb', value: '12.4', isCalculated: true, isReadOnly: true },
      [seaWaterRow({ splitMonths: [{ ...month, columnCodes: [], cells: [cell] }] })],
      false,
      { cellPermissions: { 'R1:Feb': 'CalculatedCell' }, styleAccess: { styleDeniedRowKeys: [], styleDeniedColumnCodes: [], styleDeniedCells: {}, truncated: false, ...access } },
    );

    expect((screen.getByRole('button', { name: 'permits.divide.open' }) as HTMLButtonElement).disabled).toBe(true);
    expect(document.querySelector('[data-permit-split-denied]')?.textContent).toBe(reason);
  });

  it('F06: a number put by hand in place of a formula stops the submission until it is divided, and the section says so', () => {
    const month = seaWaterRow().splitMonths[0]!;
    const cell = { columnCode: 'Feb', total: '12.4', parts: [null, null], isSplit: false, isCalculated: true };
    show({ columnCode: 'Feb', value: '12.4', isCalculated: true }, [seaWaterRow({ splitMonths: [{ ...month, columnCodes: ['Feb'], cells: [cell] }] })]);

    const section = document.querySelector('[data-permit-split-info]')?.textContent;
    expect(section).toContain('permits.history.splitNeeded');
    expect(section).not.toContain('permits.divide.why');
    expect(screen.getByRole('button', { name: 'permits.divide.open' })).toBeTruthy();
  });

  it.each([['Total', '0.0000'], ['Sum', '3']])('no such note for a zero or a formula (%s, %s)', (columnCode, value) => {
    show({ columnCode, isCalculated: true, value });

    expect(document.querySelector('[data-permit-calculated-note]')).toBeNull();
  });

  it.each([
    ['severalResults', 'permits.history.calculatedNotSplit'],
    ['placeUnknown', 'permits.history.placeUnknown'],
  ])('F200: a number of a methodology that cannot be divided says why and has no button (%s)', (wholeBecause, note) => {
    const month = seaWaterRow().splitMonths[0]!;
    const cell = { columnCode: 'Total', total: '3', parts: [null, null], isSplit: false, isCalculated: true, wholeBecause };
    show({ columnCode: 'Total', isCalculated: true, isReadOnly: true, value: '3' }, [seaWaterRow({ splitMonths: [{ ...month, columnCodes: [], cells: [cell] }] })]);

    expect(document.querySelector('[data-permit-calculated-note]')?.textContent).toBe(note);
    expect(screen.queryByRole('button', { name: 'permits.divide.open' })).toBeNull();
  });

  it('F200: a number that is one result of a methodology is divided like that of a formula', () => {
    const month = seaWaterRow().splitMonths[0]!;
    const cell = { columnCode: 'Total', total: '3', parts: [null, null], isSplit: false, isCalculated: true };
    show({ columnCode: 'Total', isCalculated: true, isReadOnly: true, value: '3' }, [seaWaterRow({ splitMonths: [{ ...month, columnCodes: [], cells: [cell] }] })]);

    fireEvent.click(screen.getByRole('button', { name: 'permits.divide.open' }));
    expect(cellSplitRequest()).toMatchObject({ rowKey: 'R1', columnCode: 'Total' });
  });
});
