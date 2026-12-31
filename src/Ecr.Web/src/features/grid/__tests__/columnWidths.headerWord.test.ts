import { describe, expect, it } from 'vitest';
import type { ColumnDto } from '@/api/types';
import { columnWidth, fitRowLabelWidth, stepRowLabelWidth, headerMarksWidth, headerWordMinWidth, wholeNumberMinWidth } from '../columnWidths';

describe('columnWidth: header word minimum (doc-header-1366-3)', () => {
  it('a month name fits a template width of 80 px: the column grows to the longest word', () => {
    expect(columnWidth(undefined, 80, 'September')).toBeGreaterThanOrEqual(headerWordMinWidth('September'));
    expect(columnWidth(undefined, 80, 'September')).toBeGreaterThan(80);
  });

  it('the user width wins; a wide template width and an empty name are untouched', () => {
    expect(columnWidth(60, 80, 'September')).toBe(60);
    expect(columnWidth(undefined, 300, 'September')).toBe(300);
    expect(columnWidth(undefined, null, undefined)).toBe(140);
  });

  it('grows with the text of the page, so a heading that fitted is not cut; the width of the user stays', () => {
    const usual = columnWidth(undefined, 80, 'Running total');
    expect(columnWidth(undefined, 80, 'Running total', 0, 1.3)).toBeGreaterThanOrEqual(usual * 1.3);
    expect(columnWidth(undefined, 260, 'Running total', 0, 1.3)).toBe(338);
    expect(columnWidth(undefined, null, undefined, 0, 1.3)).toBe(182);
    expect(columnWidth(90, 80, 'Running total', 0, 1.3)).toBe(90);
  });

  it('an asterisk and a counter have room beside the word, also beside the longest one; nothing for a column that is not required', () => {
    expect(headerMarksWidth(false, true)).toBe(0);
    expect(headerMarksWidth(true, false)).toBeGreaterThan(0);
    expect(headerMarksWidth(true, true)).toBeGreaterThanOrEqual(headerMarksWidth(true, false) + 28);
    expect(headerWordMinWidth('Hours', 39)).toBe(headerWordMinWidth('Hours') + 39);
    expect(headerWordMinWidth('x'.repeat(80), 39)).toBe(199);
    expect(headerWordMinWidth('', 39)).toBe(0);
  });

  it('a very long word is capped', () => {
    expect(headerWordMinWidth('x'.repeat(80))).toBe(160);
  });
});

describe('a column of whole numbers has room for the number of rows of the table', () => {
  const column = (dataType: string, scale: number | null = null): ColumnDto => ({ code: 'NO', header: 'No', dataType, scale }) as unknown as ColumnDto;

  it('grows with the rows, for a whole number of either type', () => {
    expect(wholeNumberMinWidth(column('Int'), 99)).toBeLessThan(wholeNumberMinWidth(column('Int'), 12_345));
    expect(wholeNumberMinWidth(column('Decimal', 0), 1_200)).toBeGreaterThan(46);
    expect(columnWidth(undefined, 46, 'No', wholeNumberMinWidth(column('Int'), 12_345))).toBeGreaterThan(46);
  });

  it('nothing for a fraction, a text or an empty table; the width the user chose wins', () => {
    expect([wholeNumberMinWidth(column('Decimal', 2), 9_999), wholeNumberMinWidth(column('String'), 9_999), wholeNumberMinWidth(column('Int'), 0)]).toEqual([0, 0, 0]);
    expect(columnWidth(50, 46, 'No', 90)).toBe(50);
  });
});

describe('row-name column resize helpers (doc-header-1366-4, AC-4)', () => {
  it('keyboard step is 16 px, never below 30 px and never above 60 % of the grid', () => {
    expect(stepRowLabelWidth(260, 1, 1200)).toBe(276);
    expect(stepRowLabelWidth(276, -1, 1200)).toBe(260);
    expect(stepRowLabelWidth(90, 1, 1200)).toBe(106);
    expect(stepRowLabelWidth(34, -1, 1200)).toBe(30);
    expect(stepRowLabelWidth(716, 1, 1200)).toBe(720);
  });

  it('auto-fit takes the longest name plus padding inside [260, 60 % of the grid]', () => {
    expect(fitRowLabelWidth(100, 1200)).toBe(260);
    expect(fitRowLabelWidth(400, 1200)).toBe(456);
    expect(fitRowLabelWidth(2000, 1000)).toBe(600);
  });
});
