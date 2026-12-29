import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { renderWithQuery } from '@/test/render';
import { CellSplitDialog } from '../CellSplitDialog';
import { withPermitMarks } from '../gridPermitMarks';
import { permitGridMarksOf, type PermitGridMarks, type SplitCellValue } from '../splitModel';
import type { TableSliceDto } from '@/api/types';
import { historyOf, seaWaterRow } from './historyFixture';

/**
 * F200: a calculated number of a shared month may be divided too. The parts must give it exactly, ECR fills in only the rest the person asks
 * for, and parts of an earlier number are shown as out of date - never as «Split needed».
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) => (params === undefined ? key : `${key} ${JSON.stringify(params)}`),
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

function marksOf(cell: Partial<SplitCellValue>, asked: string[] = []): PermitGridMarks {
  const month = seaWaterRow().splitMonths[0]!;
  const value: SplitCellValue = { columnCode: 'Feb', total: '12.4000', parts: [null, null], isSplit: false, isCalculated: true, ...cell };

  return permitGridMarksOf(historyOf(seaWaterRow({ splitMonths: [{ ...month, columnCodes: asked, cells: [value] }] })), 701, null);
}

function open(cell: Partial<SplitCellValue> = {}): { dialog: HTMLElement; inputs: HTMLInputElement[]; save: HTMLButtonElement } {
  const marks = marksOf(cell);
  renderWithQuery(
    <CellSplitDialog
      target={target}
      mark={marks.cells.get('R1:Feb') ?? marks.calculated.get('R1:Feb') ?? null}
      historyPending={false}
      rowLabel="Sea Water Intake"
      unit={null}
      baseVersion="V"
      seen="12.4000"
      onClose={vi.fn()}
    />,
  );
  const dialog = screen.getByRole('dialog');

  return {
    dialog,
    inputs: within(dialog).getAllByRole('textbox') as HTMLInputElement[],
    save: within(dialog).getByRole('button', { name: 'permits.split.save' }),
  };
}

describe('a calculated number divided between permits', () => {
  it('starts empty: the number belongs to nobody until the person divides it', () => {
    const { inputs, save } = open();

    expect(inputs.map((input) => input.value)).toEqual(['', '']);
    expect(save.disabled).toBe(true);
  });

  it('is saved only while the parts give it exactly; «the rest» is filled in when asked for', async () => {
    saveCellSplits.mockResolvedValue(historyOf());
    const { dialog, inputs, save } = open();
    fireEvent.change(inputs[0]!, { target: { value: '5.1234567890123456' } });
    fireEvent.change(inputs[1]!, { target: { value: '7' } });

    expect(save.disabled).toBe(true);
    expect(dialog.querySelector('[data-divide-difference]')?.textContent).toContain('"difference":"0.2765432109876544"');

    fireEvent.click(within(dialog).getByRole('button', { name: /permits\.divide\.rest/ }));
    expect(inputs.map((input) => input.value)).toEqual(['5.1234567890123456', '7.2765432109876544']);
    expect(dialog.querySelector('[data-divide-difference]')).toBeNull();
    fireEvent.click(save);

    await waitFor(() => expect(saveCellSplits).toHaveBeenCalled());
    expect(saveCellSplits.mock.calls[0]?.[1]).toMatchObject({ items: [{ parts: ['5.1234567890123456', '7.2765432109876544'], expectedParts: [null, null] }] });
  });

  it('emptied parts are saved as «not divided» when there was a division', async () => {
    saveCellSplits.mockResolvedValue(historyOf());
    const { inputs, save } = open({ parts: ['5.4000', '7.0000'], isSplit: true });
    expect(inputs.map((input) => input.value)).toEqual(['5.4', '7']);
    for (const input of inputs) fireEvent.change(input, { target: { value: '' } });
    fireEvent.click(save);

    await waitFor(() => expect(saveCellSplits).toHaveBeenCalled());
    expect(saveCellSplits.mock.calls[0]?.[1]).toMatchObject({ items: [{ parts: [null, null], expectedParts: ['5.4', '7'] }] });
  });

  it('parts of an earlier number are named, and wait for a new division', () => {
    const { dialog, save } = open({ parts: ['5', '6'], isSplit: false });

    expect(dialog.querySelector('[data-divide-out-of-date]')?.textContent).toContain('"entered":"11"');
    expect(save.disabled).toBe(true);
  });

  it('an empty number or a zero is nothing to divide', () => {
    expect([marksOf({ total: null }), marksOf({ total: '0.0000' })].map((marks) => marks.calculated.size)).toEqual([0, 0]);
    expect(marksOf({}).calculated.size).toBe(1);
  });

  it('in the table: the number itself with a mark; «Split needed» only for a manual number, and never called divided', () => {
    const slice = { columns: [{ code: 'Feb', dataType: 'Formula', expression: 'x' }] } as unknown as TableSliceDto;
    const h = ((tag: string, props: Record<string, unknown>, children: unknown) => ({ tag, props, children })) as never;
    const show = (cell: Partial<SplitCellValue>, asked: string[] = []): { state: unknown; title: string; text: string } => {
      const [column] = withPermitMarks([{ prop: 'Feb' }], slice, marksOf(cell, asked), () => 'R1');
      const props = { model: {}, value: '12.4' } as never;
      const node = column!.cellTemplate!(h, props) as unknown as { props?: Record<string, unknown> } | string;

      return {
        state: typeof node === 'string' ? null : node.props?.['data-split-cell'],
        title: String((column!.cellProperties!(props) as Record<string, unknown>)['title']),
        text: JSON.stringify(node),
      };
    };

    expect(show({}).state).toBeNull();
    expect(show({}).title).toContain('permits.cell.credited');
    const divided = show({ parts: ['5.4', '7'], isSplit: true });
    expect([divided.state, divided.title]).toEqual(['split', expect.stringContaining('permits.divide.divided')]);
    const old = show({ parts: ['5', '6'] });
    expect([old.state, old.title]).toEqual(['out-of-date', expect.stringContaining('permits.divide.outOfDate')]);
    expect(old.text).toContain('12.4');
    // F04: the server asks to divide what a person put in place of the formula's number. That number is not calculated, and it isn't called so.
    const manual = show({}, ['Feb']);
    expect(manual.title).toContain('permits.divide.typedOver');
    expect(manual.title).not.toContain('permits.divide.why');
    expect(manual.title).not.toContain('permits.divide.divided');
  });
});
