import { describe, expect, it } from 'vitest';
import { validateMonths } from '../validateMonths';

/**
 * ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-0): тиха перевірка проходить КОЖЕН місяць збережених комірок — по одному,
 * за зростанням, без повторів; помилка одного не зупиняє решту.
 */
describe('validateMonths', () => {
  it('місяці без повторів, за зростанням, послідовно (наступний не стартує, доки не завершився попередній)', async () => {
    const log: string[] = [];
    await validateMonths([202612, 202603, 202612], async (month) => {
      log.push(`start ${String(month)}`);
      await Promise.resolve();
      log.push(`end ${String(month)}`);
    });

    expect(log).toEqual(['start 202603', 'end 202603', 'start 202612', 'end 202612']);
  });

  it('помилка місяця не зупиняє решту; після всіх кидається перша помилка', async () => {
    const done: number[] = [];
    const run = validateMonths([202601, 202612], async (month) => {
      if (month === 202601) throw new Error('429');
      done.push(month);
    });

    await expect(run).rejects.toThrow('429');
    expect(done).toEqual([202612]);
  });

  it('порожній перелік — нічого не викликається', async () => {
    let calls = 0;
    await validateMonths([], async () => {
      calls += 1;
    });

    expect(calls).toBe(0);
  });
});
