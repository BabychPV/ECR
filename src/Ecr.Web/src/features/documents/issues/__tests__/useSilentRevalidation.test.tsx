import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { noteSavedCells, resetSavedCells, savedCellsOf } from '../savedEdits';
import { RevalidateDelayMs, useSilentRevalidation } from '../useSilentRevalidation';

/**
 * ✎ D-584 (людина 28.11: «виправив → пункт зник, без ручного Validate»): після збереження — тиха перевірка з паузою,
 * одна на серію правок; її результат (чи відмова) знімає позначки «перевіряється знову».
 */
beforeEach(() => {
  vi.useFakeTimers();
  resetSavedCells();
});

afterEach(() => {
  vi.useRealTimers();
});

const save = (rowKey: string): void =>
  act(() => noteSavedCells(1, 10, 202606, [{ rowKey, cells: [{ columnCode: 'FUEL' }] }]));

describe('useSilentRevalidation', () => {
  it('серія збережень — одна перевірка після паузи; позначки знято', async () => {
    const run = vi.fn(async () => undefined);
    renderHook(() => useSilentRevalidation(1, run));

    save('R1');
    act(() => vi.advanceTimersByTime(RevalidateDelayMs - 100));
    save('R2');
    act(() => vi.advanceTimersByTime(RevalidateDelayMs - 100));
    expect(run).not.toHaveBeenCalled();
    expect(savedCellsOf(1).cells).toHaveLength(2);

    await act(async () => {
      vi.advanceTimersByTime(200);
      await Promise.resolve();
    });
    expect(run).toHaveBeenCalledTimes(1);
    expect(savedCellsOf(1).cells).toHaveLength(0);
  });

  it('AC-0 (рік): перевіряються МІСЯЦІ збережених комірок — грудневу правку перевіряє грудень, а не лише якір екрана', async () => {
    const run = vi.fn(async (_months: readonly number[]) => undefined);
    renderHook(() => useSilentRevalidation(1, run));

    act(() => noteSavedCells(1, 10, 202612, [{ rowKey: 'R1', cells: [{ columnCode: 'FUEL' }] }]));
    act(() => noteSavedCells(1, 10, 202603, [{ rowKey: 'R2', cells: [{ columnCode: 'FUEL' }] }]));
    act(() => noteSavedCells(1, 11, 202612, [{ rowKey: 'R3', cells: [{ columnCode: 'GAS' }] }]));
    await act(async () => {
      vi.advanceTimersByTime(RevalidateDelayMs);
      await Promise.resolve();
    });

    expect(run).toHaveBeenCalledTimes(1);
    expect(run).toHaveBeenCalledWith([202603, 202612]);
  });

  it('відмова перевірки теж знімає позначки (показано попередній результат), без винятку назовні', async () => {
    const run = vi.fn(async () => {
      throw new Error('429');
    });
    renderHook(() => useSilentRevalidation(1, run));

    save('R1');
    await act(async () => {
      vi.advanceTimersByTime(RevalidateDelayMs);
      await Promise.resolve();
    });
    expect(run).toHaveBeenCalledTimes(1);
    expect(savedCellsOf(1).cells).toHaveLength(0);
  });

  it('без перевірки (`null`) — нічого не запускається; інший документ не чіпається', () => {
    renderHook(() => useSilentRevalidation(1, null));
    act(() => noteSavedCells(2, 10, 202606, [{ rowKey: 'R1', cells: [{ columnCode: 'FUEL' }] }]));
    act(() => vi.advanceTimersByTime(RevalidateDelayMs * 2));
    expect(savedCellsOf(2).cells).toHaveLength(1);
  });
});
