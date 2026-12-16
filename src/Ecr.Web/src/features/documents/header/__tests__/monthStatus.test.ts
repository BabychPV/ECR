import { describe, expect, it } from 'vitest';
import { LegendStates, monthCellOf } from '../monthStatus';

/** ✎ doc-header-redesign AC-1 (макет v5): одна палітра стану. Роль × стан — `headModel.test.ts` (макет A″). */
describe('monthCellOf — одна палітра (AC-1)', () => {
  it('кожен стан — своя клітинка; сірий (draft) — лише Draft', () => {
    expect(['Draft', 'Submitted', 'Rejected', 'Approved'].map(monthCellOf)).toEqual(['draft', 'submitted', 'returned', 'approved']);
    expect(monthCellOf('Whatever')).toBe('unknown');
    expect(monthCellOf(null)).toBe('unknown');
    expect(new Set(LegendStates.map(monthCellOf)).size).toBe(LegendStates.length);
  });
});
