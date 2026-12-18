import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import userEvent from '@testing-library/user-event';
import { act, fireEvent, screen, waitFor } from '@testing-library/react';
import type { TableSliceDto } from '@/api/types';
import { publishFocus, resetFocus } from '@/features/grid/focusStore';
import { holdWrites, renderKeepMounted } from '@/test/closedDialogProbe';
import { RowLockControl } from '../RowLockControl';

vi.mock('@/features/common/usePendingLoading', () => ({ usePendingLoading: () => false }));

/**
 * ✎ fx-live-leftovers AC-2 (live 07.12: «Escape does not close the Lock rows dialog»): діалог «Lock rows…» закривається
 * ОДНИМ Esc — як і решта діалогів. Причина: перше поле діалогу — календар «From», що відкривався при автофокусі, і перший
 * Esc лише закривав його (PA3-U-04). Тепер початковий фокус — на тексті діалогу, календар відкривається, коли людина
 * сама зайшла в поле дати.
 * Мутація: повернути `autoFocus` на «From» — тест червоніє (діалог лишається після першого Esc).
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
    // Текст пояснення — рівно один раз і без службових символів (регрес: розмітка з літеральним переносом).
    expect((await screen.findByText('⟦rowLock.dialogBody⟧')).textContent).toBe('⟦rowLock.dialogBody⟧');
    // Фокус усередині діалогу, але не в полі дати (воно відкрило б календар, якому належить перший Esc).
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

// ✎ fx-live-b88-meds AC-3: календар дат відкривається ПІД полями дат — «Note» має стояти вище, а не під ними.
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
