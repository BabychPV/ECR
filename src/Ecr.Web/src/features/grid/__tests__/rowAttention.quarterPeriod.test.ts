import { describe, expect, it } from 'vitest';
import type { TableSliceDto } from '@/api/types';
import { defaultValidFrom } from '@/features/permits/history/AddRowPermitForm';
import { lockedRowsOf, rowLookupProblemsOf, tableAttentionOf } from '../rowAttention';

/** Quarter 2 of a project of quarters: its key ends with 02 like that of February, its days are April to June. */
const Quarter2 = { periodKey: 202602, kind: 'Quarterly', start: '2026-04-01', end: '2026-06-30' };

const Slice = {
  tableInstanceId: 7,
  periodKey: 202602,
  columns: [{ code: 'PERMIT', header: 'Permit', dataType: 'Lookup', lookupRegistryDefId: 50 }],
  rows: [{ rowKey: 'R1', label: 'Row 1', isOrphaned: true, cells: { PERMIT: 5 } }],
  cellPermissions: { 'R1:PERMIT': 'PeriodClosed' },
} as unknown as TableSliceDto;

const problemsWith = (validFrom: string | null, validTo: string | null) =>
  rowLookupProblemsOf(Slice, () => ({ label: 'KZ1', validFrom, validTo }), () => true, Quarter2);

describe('quarter 2 is April to June, not February', () => {
  it('a new permit is offered from the first day of the quarter, or from the day after the present one ends in it', () => {
    expect(defaultValidFrom(202602, null, Quarter2)).toBe('2026-04-01');
    expect(defaultValidFrom(202602, '2026-02-14', Quarter2)).toBe('2026-04-01');
    expect(defaultValidFrom(202602, '2026-05-14', Quarter2)).toBe('2026-05-15');
  });

  it('a permit of the quarter is no problem of the row, a permit that ended before it is one', () => {
    expect(problemsWith('2026-05-01', null).size).toBe(0);
    expect(problemsWith('2026-01-01', '2026-03-01').size).toBe(1);
  });

  it('a closed row names the months of the quarter', () => {
    expect(lockedRowsOf(Slice, undefined, undefined, Quarter2)[0]?.months).toEqual([4, 5, 6]);
    expect(lockedRowsOf(Slice, undefined, undefined, Quarter2)[0]?.periodKeys).toEqual([202602]);
  });

  it('the marks of the same rows and the same period are worked out once', () => {
    const marks = () => tableAttentionOf(Slice, undefined, undefined, 300, undefined, undefined, Quarter2);
    expect(marks()).toBe(marks());
  });

  it('a month stays a month', () => {
    expect(defaultValidFrom(202602, null)).toBe('2026-02-01');
    expect(defaultValidFrom(202602, '2026-02-14')).toBe('2026-02-15');
    expect(lockedRowsOf(Slice)[0]?.months).toEqual([2]);
  });
});
