import { describe, expect, it } from 'vitest';
import { formatMonthName, formatMonthYear } from '@/shared/format/period';
import { periodRanges } from '@/features/documents/periodRanges';

const month = (key: number): string => formatMonthYear(Math.trunc(key / 100), key % 100);
const quarter = (key: number): string => `Q${String(key % 100)} ${String(Math.trunc(key / 100))}`;
const range = (from: string, to: string): string => `⟦documents.migratePeriodRange (from=${from}, to=${to})⟧`;

describe('periodRanges', () => {
  it('names a run of months by its ends and the others one by one', () => {
    expect(periodRanges([202601, 202602, 202603, 202605], month)).toBe(`${range(formatMonthName(1), formatMonthName(3))}, ${formatMonthName(5)}`);
  });

  it('names two months in a row both', () => {
    expect(periodRanges([202601, 202602], month)).toBe(`${formatMonthName(1)}, ${formatMonthName(2)}`);
  });

  it('says the year when the months are of several, and does not join December with January', () => {
    expect(periodRanges([202611, 202612, 202701], month)).toBe([month(202611), month(202612), month(202701)].join(', '));
  });

  it('names quarters as quarters', () => {
    expect(periodRanges([202601, 202602, 202603], quarter)).toBe(range('Q1 2026', 'Q3 2026'));
  });
});
