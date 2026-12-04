import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { noteSavedCells, resetSavedCells, savedCellsOf, type SavedCell } from '../savedEdits';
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

  it('AC-0 (рік): перевірці віддаються ЗБЕРЕЖЕНІ комірки (сторінка називає їхні місяці), одна перевірка на серію', async () => {
    const run = vi.fn(async (_cells: readonly SavedCell[]) => undefined);
    renderHook(() => useSilentRevalidation(1, run));

    act(() => noteSavedCells(1, 10, 202601, [{ rowKey: 'R1', cells: [{ columnCode: 'Dec' }] }]));
    act(() => noteSavedCells(1, 10, 202601, [{ rowKey: 'R2', cells: [{ columnCode: 'Mar' }] }]));
    act(() => noteSavedCells(2, 11, 202601, [{ rowKey: 'R3', cells: [{ columnCode: 'Other' }] }]));
    await act(async () => {
      vi.advanceTimersByTime(RevalidateDelayMs);
      await Promise.resolve();
    });

    expect(run).toHaveBeenCalledTimes(1);
    const cells = run.mock.calls[0]?.[0] ?? [];
    expect(cells.map((cell) => `${String(cell.tableInstanceId)}:${cell.columnCode}`)).toEqual(['10:Dec', '10:Mar']);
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
