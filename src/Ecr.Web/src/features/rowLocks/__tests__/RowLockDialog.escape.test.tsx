import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import userEvent from '@testing-library/user-event';
import { act, fireEvent, screen, waitFor } from '@testing-library/react';
import type { TableSliceDto } from '@/api/types';
import { publishFocus, resetFocus } from '@/features/grid/focusStore';
import { holdWrites, renderKeepMounted } from '@/test/closedDialogProbe';
import { RowLockControl } from '../RowLockControl';

vi.mock('@/features/common/usePendingLoading', () => ({ usePendingLoading: () => false }));

/**
 * ✎ fx-live-leftovers AC-2 (live 07.12: «Escape does not close the Lock rows dialog»): the «Lock rows…» dialog closes
 * with ONE Esc — like the other dialogs. Cause: the dialog's first field is the «From» calendar, which opened on autofocus, and the first
 * Esc only closed it (PA3-U-04). Now the initial focus is on the dialog text, the calendar opens when the person
 * themself entered the date field.
 * Mutation: put `autoFocus` back on «From» — the test goes red (the dialog stays after the first Esc).
 */
const Table = { sheetCode: 'S1', tableCode: 'T1', sheetCopyId: null };
const Slice = { columns: [], rows: [{ rowKey: 'R1', label: 'Boiler 1' }] } as unknown as TableSliceDto;
const Me = { denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions: ['Document.View', 'Document.RowLock'], simulatedForUserId: null, userId: 9, userName: 't' };

beforeAll(async () => {
  await import('../RowLockDialog');
}, 120_000);

afterEach(() => {
  resetFocus();
  vi.unstubAllGlobals();
});

describe('Lock rows: Esc', () => {
  it('один Esc закриває діалог', async () => {
    holdWrites({ read: (url) => (url.endsWith('/api/v1/me') ? Me : []), write: () => ({ status: 201, body: [] }) });
    renderKeepMounted(<RowLockControl documentId={42} periodKey={202611} tableInstanceId={501} table={Table} slice={Slice} locks={[]} />);
    act(() => publishFocus(501, 202611, { rowIndex: 0, columnCode: 'A' } as never));

    const open = await screen.findByRole('button', { name: /rowLock\.lockAction/ });
    await waitFor(() => {
      expect((open as HTMLButtonElement).disabled).toBe(false);
    });
    fireEvent.click(open);
    await screen.findByRole('dialog');
    // The explanation text — exactly once and without service characters (regression: markup with a literal line break).
    expect((await screen.findByText('⟦rowLock.dialogBody⟧')).textContent).toBe('⟦rowLock.dialogBody⟧');
    // Focus is inside the dialog but not in the date field (it would open the calendar, which owns the first Esc).
    await waitFor(() => {
      expect(screen.getByRole('dialog').contains(document.activeElement)).toBe(true);
    });
    expect(document.activeElement?.tagName).not.toBe('INPUT');

    await userEvent.keyboard('{Escape}');

    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
    });
  });
});

// ✎ fx-live-b88-meds AC-3: the date calendar opens BELOW the date fields — «Note» must be above them, not below.
describe.each([
  { rowKey: 'R1', label: 'Boiler 1' },
  { rowKey: 'R7', label: 'Flare 7' },
])('Lock rows: порядок полів ($label)', (row) => {
  it('«Note» стоїть перед полями дат у діалозі', async () => {
    const slice = { columns: [], rows: [row] } as unknown as TableSliceDto;
    holdWrites({ read: (url) => (url.endsWith('/api/v1/me') ? Me : []), write: () => ({ status: 201, body: [] }) });
    renderKeepMounted(<RowLockControl documentId={42} periodKey={202611} tableInstanceId={501} table={Table} slice={slice} locks={[]} />);
    act(() => publishFocus(501, 202611, { rowIndex: 0, columnCode: 'A' } as never));
    const open = await screen.findByRole('button', { name: /rowLock\.lockAction/ });
    await waitFor(() => {
      expect((open as HTMLButtonElement).disabled).toBe(false);
    });
    fireEvent.click(open);
    const dialog = await screen.findByRole('dialog');
    const note = dialog.querySelector('[data-row-lock-note]');
    const dates = dialog.querySelector('input');
    expect(note).not.toBeNull();
    expect(dates).not.toBeNull();
    expect((note!.compareDocumentPosition(dates!) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0, '«Note» нижче за поля дат').toBe(true);
  });
});
