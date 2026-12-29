import { beforeEach, describe, expect, it } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { outOfWindowMarksOf, recordOutOfWindow, resetOutOfWindowMarks, useOutOfWindowMarks } from '../outOfWindowMarks';

/** I20: a tab that is open for days keeps the marks of the tables written last; the slice brings the others from the server. */
describe('memory of the marks outside the window', () => {
  const Limit = 100;

  beforeEach(resetOutOfWindowMarks);

  it('20 cycles of 50 tables stay under the limit', () => {
    const tables = Array.from({ length: 1000 }, (_, i) => i + 1);
    for (let cycle = 0; cycle < 20; cycle += 1) {
      for (const id of tables.slice(cycle * 50, (cycle + 1) * 50)) recordOutOfWindow(id, 202601, ['R1:C1']);
    }

    expect(tables.filter((id) => outOfWindowMarksOf(id, 202601).size > 0).length).toBeLessThanOrEqual(Limit);
    expect(tables.slice(-50).every((id) => outOfWindowMarksOf(id, 202601).size === 1)).toBe(true);
  });

  it('a table on the screen keeps its marks however many others are written', () => {
    const { result, unmount } = renderHook(() => useOutOfWindowMarks(1, 202601));
    act(() => {
      for (let id = 1; id <= 500; id += 1) recordOutOfWindow(id, 202601, ['R1:C1']);
    });
    expect([...result.current]).toEqual(['R1:C1']);

    unmount();
    recordOutOfWindow(501, 202601, ['R1:C1']);
    expect(outOfWindowMarksOf(1, 202601).size).toBe(0);
  });
});
