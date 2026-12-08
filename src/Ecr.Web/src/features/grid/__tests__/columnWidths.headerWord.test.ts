import { describe, expect, it } from 'vitest';
import { columnWidth, headerWordMinWidth } from '../columnWidths';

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
