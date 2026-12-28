import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { EcrApiError } from '@/api/client';
import type { TableSliceDto } from '@/api/types';
import { markPendingRejected, pendingRejections, pendingSlice, putPendingEdit, resetPending } from '@/features/grid/pendingStore';
import { seedSlice } from '@/features/grid/paging/__tests__/paging.fixtures';
import { renderWithMantine } from '@/test/render';
import type { SaveCellSplitsRequest } from '../api';
import { CellSplitDialogHost } from '../CellSplitDialogHost';
import { historyOf, seaWaterRow } from './historyFixture';

/**
 * fx-permit-split-lost-update: after a conflict the history may arrive before the slice of the table. The window is subscribed to
 * both, so «Keep mine» sends the row version and the value that are stored NOW; with the old ones it was refused again and again,
 * and the only way out was to close the window and lose what was typed.
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string) => key,
}));

const saveCellSplits = vi.fn();
const getPermitHistory = vi.fn();
vi.mock('@/features/permits/history/api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/permits/history/api')>()),
  saveCellSplits: (...args: unknown[]) => saveCellSplits(...args) as unknown,
}));
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: (url: string) => (url.includes('/permit-history') ? (getPermitHistory(url) as unknown) : Promise.reject(new Error(url))),
}));

const ensureRows = vi.fn(() => Promise.resolve());
vi.mock('@/features/grid/paging/pagedRows', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/grid/paging/pagedRows')>()),
  ensureRows: (...args: unknown[]) => (ensureRows as (...args: unknown[]) => Promise<void>)(...args),
}));

afterEach(() => {
  cleanup();
  resetPending();
  saveCellSplits.mockReset();
  getPermitHistory.mockReset();
});

const target = { documentId: 3, periodKey: 202602, tableInstanceId: 41, tableDefId: 701, sheetCopyId: null, rowKey: 'R1', columnCode: 'Feb' };
const slice = (rowVersion: string, value: string) => ({
  tableInstanceId: 41,
  periodKey: 202602,
  rows: [{ rowKey: 'R1', rowVersion, cells: { Feb: value } }],
  columns: [{ code: 'Feb', unitSymbol: 'm³' }],
}) as unknown as TableSliceDto;

describe('CellSplitDialogHost', () => {
  /** One number typed for the month before the page knew that two permits share it. */
  async function openOverTyped(refused: boolean, row = seaWaterRow()): Promise<{ inputs: HTMLInputElement[]; dialog: HTMLElement }> {
    const edit = { rowKey: 'R1', columnCode: 'Feb', value: '20', isEmpty: false, baseVersion: 'V' };
    putPendingEdit(41, 202602, edit);
    if (refused) expect(markPendingRejected(41, 202602, [{ edit, message: 'split it', scope: 'cell' }])).toBe(1);
    getPermitHistory.mockResolvedValue(historyOf(row));
    saveCellSplits.mockResolvedValue(historyOf(row));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    seedSlice(client, slice('V', '12.4'));
    renderWithMantine(
      <QueryClientProvider client={client}>
        <CellSplitDialogHost target={target} />
      </QueryClientProvider>,
    );
    const dialog = await screen.findByRole('dialog');

    return { dialog, inputs: await within(dialog).findAllByRole<HTMLInputElement>('textbox') };
  }

  /** The save is sent and, when it is answered at once, over. */
  async function saveAndWait(dialog: HTMLElement): Promise<void> {
    fireEvent.click(within(dialog).getByRole('button', { name: 'permits.split.save' }));
    await waitFor(() => expect(saveCellSplits).toHaveBeenCalledTimes(1));
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
  }

  it('a refused number starts part A, and the saved parts take its place', async () => {
    const { dialog, inputs } = await openOverTyped(true);
    expect(inputs.map((input) => input.value)).toEqual(['20', '']);
    expect(dialog.querySelector('[data-split-typed]')).not.toBeNull();
    expect(dialog.querySelector('[data-split-was]')).toBeNull();

    fireEvent.change(inputs[0]!, { target: { value: '12' } });
    fireEvent.change(inputs[1]!, { target: { value: '8' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'permits.split.save' }));

    // Before, it stayed over the new total in the cell with «not saved».
    await waitFor(() => expect(pendingSlice(41, 202602).size).toBe(0));
    const sent = saveCellSplits.mock.calls[0]?.[1] as SaveCellSplitsRequest;
    expect(sent.items[0]).toMatchObject({ parts: ['12', '8'], expected: { value: '12.4' } });
  });

  it('a number that was not refused is left alone', async () => {
    const { dialog, inputs } = await openOverTyped(false);
    expect(inputs.map((input) => input.value)).toEqual(['12.4', '']);

    await saveAndWait(dialog);
    expect(pendingSlice(41, 202602).get('R1:Feb')?.value).toBe('20');
  });

  it('a calculated number: the refused one is not named in the window, so it stays when the parts are saved', async () => {
    const months = seaWaterRow().splitMonths;
    const row = seaWaterRow({
      splitMonths: [{ ...months[0]!, columnCodes: [], cells: [{ ...months[0]!.cells[0]!, isCalculated: true }] }],
    });
    const { dialog, inputs } = await openOverTyped(true, row);
    expect(dialog.querySelector('[data-split-typed]')).toBeNull();

    fireEvent.change(inputs[0]!, { target: { value: '6.2' } });
    fireEvent.change(inputs[1]!, { target: { value: '6.2' } });
    await saveAndWait(dialog);
    expect(pendingRejections(41, 202602).get('R1:Feb')?.edit.value).toBe('20');
  });

  it('closed while it saves: another number typed and refused before the answer is not dropped', async () => {
    const { dialog } = await openOverTyped(true);
    let answer: (history: unknown) => void = () => undefined;
    saveCellSplits.mockReturnValue(new Promise((resolve) => (answer = resolve)));
    await saveAndWait(dialog);
    cleanup();

    const edit = { rowKey: 'R1', columnCode: 'Feb', value: '30', isEmpty: false, baseVersion: 'V' };
    putPendingEdit(41, 202602, edit);
    expect(markPendingRejected(41, 202602, [{ edit, message: 'split it', scope: 'cell' }])).toBe(1);
    await act(async () => {
      answer(historyOf(seaWaterRow()));
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    expect(pendingRejections(41, 202602).get('R1:Feb')?.edit.value).toBe('30');
  });

  it('«Keep mine» saves over what is stored now, though the slice came after the history', async () => {
    const months = seaWaterRow().splitMonths;
    const theirs = seaWaterRow({
      splitMonths: [{ ...months[0]!, cells: [{ columnCode: 'Feb', total: '20', parts: ['5', '15'], isSplit: true, isCalculated: false }] }],
    });
    getPermitHistory.mockResolvedValueOnce(historyOf(seaWaterRow())).mockResolvedValue(historyOf(theirs));
    saveCellSplits
      .mockRejectedValueOnce(
        new EcrApiError({ title: 'Conflict', status: 409, errorCode: 'ECR-CELL-0409', correlationId: 'c', extensions2: { conflicts: [{ rowKey: 'R1', columnCode: 'Feb' }] } }),
      )
      .mockResolvedValue(historyOf(theirs));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    seedSlice(client, slice('OLD', '12.4'));
    renderWithMantine(
      <QueryClientProvider client={client}>
        <CellSplitDialogHost target={target} />
      </QueryClientProvider>,
    );

    const dialog = await screen.findByRole('dialog');
    const inputs = await within(dialog).findAllByRole('textbox');
    fireEvent.change(inputs[1]!, { target: { value: '8' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'permits.split.save' }));

    // The row is asked by key: its page may not be on screen, and then nobody else reads it again.
    await waitFor(() => expect(ensureRows).toHaveBeenCalledWith(client, 3, { tableInstanceId: 41, periodKey: 202602 }, ['R1'], { fresh: true }));

    // The history is already new, the slice still old: the person decides now.
    fireEvent.click(await within(dialog).findByRole('button', { name: 'permits.split.conflictKeepMine' }));
    await act(async () => {
      seedSlice(client, slice('NEW', '20'));
      // The query client tells its subscribers in the next task.
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    fireEvent.click(within(dialog).getByRole('button', { name: 'permits.split.save' }));

    await waitFor(() => expect(saveCellSplits).toHaveBeenCalledTimes(2));
    const sent = saveCellSplits.mock.calls[1]?.[1] as SaveCellSplitsRequest;
    expect(sent.items[0]).toMatchObject({ baseVersion: 'NEW', parts: ['12.4', '8'], expected: { value: '20' }, expectedParts: ['5', '15'] });
  });
});
