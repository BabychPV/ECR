import { afterEach, describe, expect, it, vi } from 'vitest';
import { focusedCell, lastFocusedSlice, publishFocus, resetFocus, subscribeFocus } from '../focusStore';

/**
 * Focus cell store (`UI-08`).
 *
 * ⛔ It exists precisely so that cursor movement does NOT repaint the grid:
 * `DocumentGrid` rebuilds the column description on each of its renders
 * (`gridColumns`, up to 60 closures) and the row model. So what is checked here is not
 * "the value is stored" but two specific rules, without which the store would cost
 * more than state: the key is the slice, and a repeat wakes nobody.
 */

afterEach(() => {
  resetFocus();
});

describe('focusStore', () => {
  it('фокус належить ЗРІЗУ, а не модулю', () => {
    /*
     * ⛔ Several grids are mounted on a sheet at once (`SheetTables.tsx`
     * mounts them on scroll). A focus shared by the whole module would mean that
     * a click in one table moves the formula bar in all of them.
     */
    publishFocus(1, 202609, { rowIndex: 3, columnIndex: 2 });

    expect(focusedCell(1, 202609)).toEqual({ rowIndex: 3, columnIndex: 2 });
    expect(focusedCell(2, 202609)).toBeNull();

    // ⚠ The same table instance in ANOTHER period is also another slice.
    expect(focusedCell(1, 202512)).toBeNull();
  });

  it('повторна публікація тієї самої комірки нікого не будить', () => {
    /*
     * ⛔ RevoGrid sends `focuscell` even when the coordinates did not change:
     * a repeated click on the same cell, leaving the editor. Without this
     * check each such notification would repaint the formula bar with
     * no change on screen.
     */
    const listener = vi.fn();
    const stop = subscribeFocus(listener);

    publishFocus(1, 202609, { rowIndex: 0, columnIndex: 0 });
    expect(listener).toHaveBeenCalledTimes(1);

    publishFocus(1, 202609, { rowIndex: 0, columnIndex: 0 });
    expect(listener).toHaveBeenCalledTimes(1);

    publishFocus(1, 202609, { rowIndex: 0, columnIndex: 1 });
    expect(listener).toHaveBeenCalledTimes(2);

    stop();
  });

  it('скидання фокуса зрізу теж сповіщає — і лише один раз', () => {
    const listener = vi.fn();
    const stop = subscribeFocus(listener);

    publishFocus(1, 202609, { rowIndex: 0, columnIndex: 0 });
    publishFocus(1, 202609, null);

    expect(focusedCell(1, 202609)).toBeNull();
    expect(listener).toHaveBeenCalledTimes(2);

    // ⚠ Resetting an already reset one is not an event.
    publishFocus(1, 202609, null);
    expect(listener).toHaveBeenCalledTimes(2);

    stop();
  });

  it('після відписки слухача не чіпають — інакше знята сітка лишала б витік', () => {
    const listener = vi.fn();
    subscribeFocus(listener)();

    publishFocus(1, 202609, { rowIndex: 1, columnIndex: 1 });

    expect(listener).not.toHaveBeenCalled();
  });

  it('знімок СТАБІЛЬНИЙ за посиланням, доки фокус не змінювався', () => {
    // ⛔ `useSyncExternalStore` compares snapshots by reference: a new object
    // on each call gives "getSnapshot should be cached" and endless
    // repainting.
    publishFocus(1, 202609, { rowIndex: 2, columnIndex: 2 });

    expect(focusedCell(1, 202609)).toBe(focusedCell(1, 202609));
  });

  it('N3-02: «останній зріз» — той, де курсор ставили останнім, навіть на ту саму комірку', () => {
    publishFocus(1, 202609, { rowIndex: 0, columnIndex: 0 });
    publishFocus(2, 202609, { rowIndex: 0, columnIndex: 0 });
    expect(lastFocusedSlice()).toBe('2:202609');

    // A click back into the first grid on the same cell: the coordinates did not change, the slice did.
    publishFocus(1, 202609, { rowIndex: 0, columnIndex: 0 });
    expect(lastFocusedSlice()).toBe('1:202609');

    // Resetting the focus (a click in the inspector) does not change the "last" one.
    publishFocus(1, 202609, null);
    expect(lastFocusedSlice()).toBe('1:202609');
  });
});
