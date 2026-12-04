import { describe, expect, it } from 'vitest';
import { monthsOfSaved, ownerMonthOf, validateMonths, type MonthColumnRef, type TableRef } from '../validateMonths';

/**
 * ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-0): правка грудня в документі «рік» іде PATCH-ем у період ЯКОРЯ (січень), а
 * результат перевірки сервер пише по місяцях — тож місяць комірки береться з її місячної колонки.
 */
describe('місяць збереженої комірки документа «рік»', () => {
  const tables: TableRef[] = [
    { tableInstanceId: 10, tableDefId: 1, sheetDefId: 7, sheetCopyId: null },
    { tableInstanceId: 20, tableDefId: 2, sheetDefId: 8, sheetCopyId: 5 },
  ];
  const monthColumns: Record<string, MonthColumnRef[]> = {
    '7|null': [
      { tableDefId: 1, columnCode: 'Jan', periodKey: 202601 },
      { tableDefId: 1, columnCode: 'Dec', periodKey: 202612 },
      { tableDefId: 9, columnCode: 'Dec', periodKey: 202601 },
    ],
    '8|5': [{ tableDefId: 2, columnCode: 'Dec', periodKey: 202612 }],
  };
  const lookup = (sheetDefId: number, copyId: number | null): MonthColumnRef[] | undefined => monthColumns[`${String(sheetDefId)}|${String(copyId)}`];

  it('місячна колонка — її місяць (таблиця й копія аркуша враховані); не місячна чи без відповіді — null', () => {
    expect(ownerMonthOf({ tableInstanceId: 10, columnCode: 'Dec' }, tables, lookup)).toBe(202612);
    expect(ownerMonthOf({ tableInstanceId: 20, columnCode: 'Dec' }, tables, lookup)).toBe(202612);
    expect(ownerMonthOf({ tableInstanceId: 10, columnCode: 'Total' }, tables, lookup)).toBeNull();
    expect(ownerMonthOf({ tableInstanceId: 99, columnCode: 'Dec' }, tables, lookup)).toBeNull();
    expect(ownerMonthOf({ tableInstanceId: 10, columnCode: 'Dec' }, tables, () => undefined)).toBeNull();
  });

  it('збережені в період якоря комірки грудня (двічі) і не місячної колонки — місяці [якір, грудень]; без місяця колонки — період збереження', () => {
    const anchor = 202601;
    const cells = [
      { tableInstanceId: 10, columnCode: 'Dec', periodKey: anchor },
      { tableInstanceId: 10, columnCode: 'Dec', periodKey: anchor },
      { tableInstanceId: 10, columnCode: 'Total', periodKey: anchor },
    ];

    expect(monthsOfSaved(cells, (cell) => ownerMonthOf(cell, tables, lookup))).toEqual([anchor, 202612]);
    expect(monthsOfSaved([], () => null)).toEqual([]);
  });
});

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
