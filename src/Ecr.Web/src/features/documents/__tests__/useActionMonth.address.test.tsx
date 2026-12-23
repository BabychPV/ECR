import { act, renderHook } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { chooseMarkedMonth, clearDecisionTarget, pickDecisionMonth } from '@/features/workflow/decisionTarget';
import { useActionMonth } from '../useActionMonth';

/**
 * fx-month-link-selects-month: the month of a yearly document comes from the address of the page. A month nobody can decide stays chosen, so the
 * bar offers nothing about another one; every other choice goes into the address, there is no second copy of it.
 */
type Actions = Parameters<typeof useActionMonth>[2];
const Doc = 71;
const month = (m: number): number => 203100 + m;

/** Two sheets of different templates: other months wait on each. */
const Sheets = [
  { sheet: 4, waiting: [month(1), month(2)], approved: [] as number[] },
  { sheet: 9, waiting: [month(5)], approved: [month(3)] },
] as const;

const actionsOf = (waiting: readonly number[], approved: readonly number[]): Actions =>
  ({
    submit: null,
    approve: waiting.length === 0 ? null : { options: waiting, periodKey: waiting[0] },
    reopen: approved.length === 0 ? null : { options: approved, periodKey: approved[0] },
    recall: [],
    monthStates: Array.from({ length: 12 }, (_, i) => ({ periodKey: month(i + 1), status: 'Draft' })),
  }) as unknown as Actions;

describe.each(Sheets)('month from the address, sheet $sheet', ({ sheet, waiting, approved }) => {
  const show = (chosen: number | null, choose = vi.fn()) => ({
    choose,
    ...renderHook(({ m }) => useActionMonth(Doc, sheet, actionsOf(waiting, approved), null, { month: m, choose }), { initialProps: { m: chosen } }),
  });

  it('a month without any decision stays chosen, not the oldest one that waits', () => {
    const { result, choose } = show(month(11));
    expect(result.current.selected).toBe(month(11));
    expect(choose).not.toHaveBeenCalled();
    clearDecisionTarget(Doc, sheet);
  });

  it('no month in the address, or one this person does not have: the oldest one that waits', () => {
    const { result, rerender } = show(null);
    expect(result.current.selected).toBe(waiting[0]);
    rerender({ m: 203113 });
    expect(result.current.selected).toBe(waiting[0]);
    clearDecisionTarget(Doc, sheet);
  });

  it('a choice in the strip and by the mark of a column goes into the address', () => {
    const { result, choose } = show(month(11));
    act(() => result.current.choose(month(7)));
    expect(choose).toHaveBeenLastCalledWith(month(7));
    act(() => pickDecisionMonth(Doc, sheet, month(8), 'Submitted'));
    expect(choose).toHaveBeenLastCalledWith(month(8));
    expect(result.current.selected, 'the address decides').toBe(month(11));
    clearDecisionTarget(Doc, sheet);
  });

  it('the first mark on another sheet works too: the bar lives on when the sheet changes', () => {
    const other = sheet + 100;
    const { choose, rerender } = ((spy = vi.fn()) => ({
      choose: spy,
      ...renderHook(({ on }) => useActionMonth(Doc, on, actionsOf(waiting, approved), null, { month: month(11), choose: spy }), { initialProps: { on: Number(sheet) } }),
    }))();
    act(() => chooseMarkedMonth(Doc, sheet, waiting[0]!, 'Submitted'));
    rerender({ on: other });
    act(() => pickDecisionMonth(Doc, other, waiting[0]!, 'Submitted'));
    choose.mockClear();
    act(() => chooseMarkedMonth(Doc, other, waiting[0]!, 'Submitted'));
    expect(choose).toHaveBeenCalledExactlyOnceWith(waiting[0]);
    clearDecisionTarget(Doc, sheet);
    clearDecisionTarget(Doc, other);
  });

  it('the mark of the month that is the target already works while another month is shown, every time', () => {
    const { choose } = show(month(11));
    act(() => pickDecisionMonth(Doc, sheet, waiting[0]!, 'Submitted'));
    choose.mockClear();
    act(() => chooseMarkedMonth(Doc, sheet, waiting[0]!, 'Submitted'));
    expect(choose).toHaveBeenCalledExactlyOnceWith(waiting[0]);
    act(() => chooseMarkedMonth(Doc, sheet, waiting[0]!, 'Submitted'));
    expect(choose).toHaveBeenCalledTimes(2);
    clearDecisionTarget(Doc, sheet);
  });
});
