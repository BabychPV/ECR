import { describe, expect, it } from 'vitest';
import { columnWidth, headerTwoLineMinWidth, headerWordMinWidth } from '../columnWidths';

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

  it('a very long word is capped', () => {
    expect(headerWordMinWidth('x'.repeat(80))).toBe(160);
  });
});

describe('columnWidth: long bilingual header goes to two lines (doc-header-1366-4)', () => {
  const water = 'Остаток на начало года, м3 / Rest of water from previous year, m3';

  it('a long name widens the column to the two-line width (capped at 200 px); a short one does not', () => {
    expect(headerTwoLineMinWidth(water)).toBe(200);
    expect(columnWidth(undefined, 108, water)).toBe(200);
    expect(headerTwoLineMinWidth('January')).toBe(0);
    expect(columnWidth(undefined, 108, 'January')).toBe(108);
  });

  it('the user width still wins over the long name', () => {
    expect(columnWidth(90, 108, water)).toBe(90);
  });
});
