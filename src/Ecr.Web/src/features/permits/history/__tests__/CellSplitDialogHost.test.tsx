import { act, cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { EcrApiError } from '@/api/client';
import type { TableSliceDto } from '@/api/types';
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

afterEach(cleanup);

const target = { documentId: 3, periodKey: 202602, tableInstanceId: 41, tableDefId: 701, sheetCopyId: null, rowKey: 'R1', columnCode: 'Feb' };
const slice = (rowVersion: string, value: string) => ({
  tableInstanceId: 41,
  periodKey: 202602,
  rows: [{ rowKey: 'R1', rowVersion, cells: { Feb: value } }],
  columns: [{ code: 'Feb', unitSymbol: 'm³' }],
}) as unknown as TableSliceDto;

describe('CellSplitDialogHost', () => {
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
