import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import { renderWithQuery, testTheme } from '@/test/render';
import { CellSplitDialog } from '../CellSplitDialog';
import type { JSX } from 'react';
import { permitGridMarksOf, type SplitCellMark } from '../splitModel';
import { historyOf, seaWaterRow } from './historyFixture';

/**
 * Feature (j) j2dialog: part A pre-filled with the old single value, part B typed by the user, a live total A + B,
 * Save sends exactly the typed parts (never pro-rata) with the row version; a refusal stays inside the dialog.
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) =>
    params === undefined ? key : `${key} ${JSON.stringify(params)}`,
}));

const saveCellSplits = vi.fn();
vi.mock('@/features/permits/history/api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/permits/history/api')>()),
  saveCellSplits: (...args: unknown[]) => saveCellSplits(...args) as unknown,
}));

afterEach(() => {
  cleanup();
  saveCellSplits.mockReset();
});

const target = { documentId: 3, periodKey: 202602, tableInstanceId: 41, tableDefId: 701, sheetCopyId: null, rowKey: 'R1', columnCode: 'Feb' };

function open(onClose = vi.fn()): { onClose: typeof onClose; dialog: HTMLElement } {
  const mark = permitGridMarksOf(historyOf(seaWaterRow()), 701, null).cells.get('R1:Feb') ?? null;
  renderWithQuery(
    <CellSplitDialog
      target={target}
      mark={mark}
      historyPending={false}
      rowLabel="Sea Water Intake"
      unit="thousand m³"
      baseVersion="AAAB"
      seen="12.4000000000"
      onClose={onClose}
    />,
  );

  return { onClose, dialog: screen.getByRole('dialog') };
}

function parts(dialog: HTMLElement): HTMLInputElement[] {
  return within(dialog).getAllByRole('textbox') as HTMLInputElement[];
}

describe('CellSplitDialog (j2)', () => {
  it('names the row and month, explains why, labels each part with its permit and days', () => {
    const { dialog } = open();

    expect(screen.getByText(/permits\.split\.title .*"row":"Sea Water Intake"/)).toBeTruthy();
    expect(dialog.querySelector('[data-split-why]')?.textContent).toContain('"date":"15.02.2026"');
    const [a, b] = parts(dialog);
    expect(a?.getAttribute('aria-describedby')).toBeTruthy();
    expect(within(dialog).getByLabelText(/KZ04TST00000004/)).toBe(a);
    expect(within(dialog).getByLabelText(/KZ05TST00000005/)).toBe(b);
    expect(dialog.textContent).toContain('"days":"01.02–14.02.2026","count":14');
  });

  it('part A starts with the old value 12.4, B empty; the total waits for B, then shows A + B live', () => {
    const { dialog } = open();
    const [a, b] = parts(dialog);

    expect(a?.value).toBe('12.4');
    expect(b?.value).toBe('');
    expect(dialog.querySelector('[data-split-total]')?.textContent).toContain('permits.split.totalPending');

    fireEvent.change(a!, { target: { value: '5.8' } });
    fireEvent.change(b!, { target: { value: '6.6' } });

    const total = dialog.querySelector('[data-split-total]')?.textContent ?? '';
    expect(total).toContain('"parts":"5.8 + 6.6"');
    expect(total).toContain('"total":"12.4"');
  });

  it('Save sends exactly the typed parts and the row version; closes on success', async () => {
    saveCellSplits.mockResolvedValue(historyOf());
    const { dialog, onClose } = open();
    const [a, b] = parts(dialog);
    fireEvent.change(a!, { target: { value: '5.8' } });
    fireEvent.change(b!, { target: { value: '6.6' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'permits.split.save' }));

    await waitFor(() => expect(onClose).toHaveBeenCalled());
    expect(saveCellSplits).toHaveBeenCalledWith(3, {
      periodKey: 202602,
      items: [{ tableInstanceId: 41, rowKey: 'R1', columnCode: 'Feb', baseVersion: 'AAAB', parts: ['5.8', '6.6'], expected: { value: '12.4' }, expectedParts: [null, null] }],
    });
  });

  describe('somebody saves the month while the dialog is open', () => {
    const cell = (parts: (string | null)[], total: string): SplitCellMark => {
      const mark = permitGridMarksOf(historyOf(seaWaterRow()), 701, null).cells.get('R1:Feb')!;

      return { ...mark, cell: { columnCode: 'Feb', total, parts, isSplit: parts.every((part) => part !== null), isCalculated: false } };
    };
    const ui = (mark: SplitCellMark, seen: string, onClose = vi.fn()): JSX.Element => (
      <CellSplitDialog target={target} mark={mark} historyPending={false} rowLabel="Sea Water Intake" unit={null} baseVersion="V" seen={seen} onClose={onClose} />
    );
    const save = (dialog: HTMLElement): HTMLButtonElement =>
      within(dialog).getByRole('button', { name: 'permits.split.save' });

    function typedThenChanged(): HTMLElement {
      const { rerender } = renderWithQuery(ui(cell([null, null], '12.4'), '12.4'));
      const dialog = screen.getByRole('dialog');
      fireEvent.change(parts(dialog)[0]!, { target: { value: '4' } });
      fireEvent.change(parts(dialog)[1]!, { target: { value: '8' } });
      rerender(ui(cell(['5.0000', '7.0000'], '12.0000'), '12.0000'));

      return dialog;
    }

    it('shows both sets, keeps what was typed and saves nothing until one is chosen', () => {
      const dialog = typedThenChanged();

      expect(dialog.querySelector('[data-split-conflict-saved]')?.textContent).toContain('"value":"5 + 7"');
      expect(dialog.querySelector('[data-split-conflict-mine]')?.textContent).toContain('"value":"4 + 8"');
      expect(parts(dialog).map((input) => input.value)).toEqual(['4', '8']);
      expect(save(dialog).disabled).toBe(true);
      fireEvent.submit(dialog.querySelector('form')!);
      expect(saveCellSplits).not.toHaveBeenCalled();
    });

    it('«Keep mine» saves the typed parts over the ones just shown', async () => {
      saveCellSplits.mockResolvedValue(historyOf());
      const dialog = typedThenChanged();
      fireEvent.click(within(dialog).getByRole('button', { name: 'permits.split.conflictKeepMine' }));
      fireEvent.click(save(dialog));

      await waitFor(() => expect(saveCellSplits).toHaveBeenCalled());
      expect(saveCellSplits.mock.calls[0]?.[1]).toMatchObject({
        items: [{ parts: ['4', '8'], expected: { value: '12.0000' }, expectedParts: ['5', '7'] }],
      });
    });

    it('«Take the saved values» puts them into the fields', () => {
      const dialog = typedThenChanged();
      fireEvent.click(within(dialog).getByRole('button', { name: 'permits.split.conflictTakeSaved' }));

      expect(parts(dialog).map((input) => input.value)).toEqual(['5', '7']);
      expect(dialog.querySelector('[data-split-conflict]')).toBeNull();
      expect(save(dialog).disabled).toBe(false);
    });

    it('the same values written differently are no conflict', () => {
      const { rerender } = renderWithQuery(ui(cell(['5', null], '12.4'), '12.4'));
      const dialog = screen.getByRole('dialog');
      fireEvent.change(parts(dialog)[1]!, { target: { value: '7' } });
      rerender(ui(cell(['5.0000', null], '12.4000'), '12.4000'));

      expect(dialog.querySelector('[data-split-conflict]')).toBeNull();
    });
  });

  it('a non-number blocks Save with a field error', () => {
    const { dialog } = open();
    fireEvent.change(parts(dialog)[1]!, { target: { value: 'abc' } });

    expect(dialog.textContent).toContain('permits.split.notNumber');
    expect((within(dialog).getByRole('button', { name: 'permits.split.save' }) as HTMLButtonElement).disabled).toBe(true);
  });

  /** The dialog over a cell that is re-read while it is open. */
  function openOver(first: { version: string | null; seen: unknown }): { save: () => void; reread: (next: { version: string | null; seen: unknown }) => void } {
    saveCellSplits.mockResolvedValue(historyOf());
    const mark = permitGridMarksOf(historyOf(seaWaterRow()), 701, null).cells.get('R1:Feb') ?? null;
    const at = (cell: { version: string | null; seen: unknown }) => (
      <CellSplitDialog target={target} mark={mark} historyPending={false} rowLabel="Sea Water Intake" unit="t" baseVersion={cell.version} seen={cell.seen} onClose={vi.fn()} />
    );
    const client = new QueryClient();
    const wrapped = (cell: { version: string | null; seen: unknown }) => (
      <MantineProvider theme={testTheme}><QueryClientProvider client={client}>{at(cell)}</QueryClientProvider></MantineProvider>
    );
    const { rerender } = render(wrapped(first));
    return {
      reread: (next) => rerender(wrapped(next)),
      save: () => fireEvent.click(screen.getByRole('button', { name: 'permits.split.save' })),
    };
  }
  const sentItem = (): unknown => (saveCellSplits.mock.calls[0]?.[1] as { items: unknown[] }).items[0];

  it('the row is not read yet (a page never loaded): Save waits for it instead of saying «the cell was empty»', async () => {
    const dialog = openOver({ version: null, seen: null });
    expect((screen.getByRole('button', { name: 'permits.split.save' }) as HTMLButtonElement).disabled).toBe(true);
    dialog.reread({ version: 'V1', seen: '12.4' });
    dialog.save();
    await waitFor(() => expect(saveCellSplits).toHaveBeenCalled());

    expect(sentItem()).toMatchObject({ baseVersion: 'V1', expected: { value: '12.4' } });
  });

  it('a refusal stays in the dialog (no close)', async () => {
    saveCellSplits.mockRejectedValue(
      new EcrApiError({ title: 'Bad', status: 422, errorCode: 'ECR-REQ-0422', correlationId: 'c', extensions2: { messageKey: 'err.ECR-REQ-0422.permitSplitInvalid' } }),
    );
    const { dialog, onClose } = open();
    fireEvent.change(parts(dialog)[1]!, { target: { value: '1' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'permits.split.save' }));

    await waitFor(() => expect(within(dialog).getByRole('alert')).toBeTruthy());
    expect(onClose).not.toHaveBeenCalled();
  });
});
