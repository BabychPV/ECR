import { afterEach, describe, expect, it, vi } from 'vitest';
import type { components } from '@/api/schema';
import { expandCompactTarget, fetchSubmissionTarget } from '../api';

/**
 * ✎ perf-doc93: the compact answer `submission-targets/compact` (the month state once per month) is expanded into THE SAME
 * target the server would return in full form: the columns of the `monthTables` tables, in the order of `monthColumnCodes`, with the state of their
 * month; the columns of other tables (without state) and months without state - only in `monthColumnCodes`.
 */
const apiFetchMock = vi.fn();

vi.mock('@/api/client', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/api/client')>();

  return { ...original, apiFetch: (...args: unknown[]) => apiFetchMock(...args) as Promise<unknown> };
});

type Compact = components['schemas']['CompactSubmissionTargetDto'];

const compact: Compact = {
  targetPeriodKey: 202602,
  nextPeriodKey: 202603,
  periods: [],
  monthStates: [
    { periodKey: 202601, sheetStatus: 'Approved', canDecide: false, canRecall: false, canReturn: true, unapprovedSourcePeriodKey: null },
    { periodKey: 202602, sheetStatus: 'Submitted', canDecide: true, canRecall: true, canReturn: false, unapprovedSourcePeriodKey: 202601, unapprovedSourcePeriodKind: 'Quarterly' },
  ],
  monthTables: [10],
  anchorUnapprovedSourcePeriodKey: 202602,
  anchorUnapprovedSourcePeriodKind: 'Quarterly',
  monthColumnCodes: [
    { tableDefId: 10, columnCode: 'M01', monthNumber: 1 },
    { tableDefId: 10, columnCode: 'M02', monthNumber: 2 },
    { tableDefId: 10, columnCode: 'M03', monthNumber: 3 },
    { tableDefId: 11, columnCode: 'X01', monthNumber: 1 },
  ],
} as Compact;

describe('expandCompactTarget', () => {
  afterEach(() => apiFetchMock.mockReset());

  it('стан місяця — у кожній колонці свого місяця таблиць monthTables, у порядку monthColumnCodes', () => {
    const target = expandCompactTarget(compact);

    expect(target.monthColumns).toEqual([
      {
        tableDefId: 10, columnCode: 'M01', monthNumber: 1, periodKey: 202601, sheetStatus: 'Approved',
        canDecide: false, canRecall: false, canReturn: true, unapprovedSourcePeriodKey: null, unapprovedSourcePeriodKind: null,
      },
      {
        tableDefId: 10, columnCode: 'M02', monthNumber: 2, periodKey: 202602, sheetStatus: 'Submitted',
        canDecide: true, canRecall: true, canReturn: false, unapprovedSourcePeriodKey: 202601, unapprovedSourcePeriodKind: 'Quarterly',
      },
    ]);
    expect(target.monthColumnCodes).toEqual(compact.monthColumnCodes);
    expect(target).toMatchObject({ anchorUnapprovedSourcePeriodKey: 202602, anchorUnapprovedSourcePeriodKind: 'Quarterly' });
    expect(target.targetPeriodKey).toBe(202602);
    expect(target.nextPeriodKey).toBe(202603);
  });

  it('пакет читає компактний маршрут; повна ціль (full) — як є', async () => {
    apiFetchMock.mockImplementation(async (url: string) => {
      expect(url).toContain('/submission-targets/compact?');
      return [
        { sheetDefId: 1, sheetCopyId: null, target: compact },
        { sheetDefId: 2, sheetCopyId: null, target: null, full: { ...expandCompactTarget(compact), targetPeriodKey: 202612 } },
      ];
    });

    const [first, second] = await Promise.all([
      fetchSubmissionTarget(96, 1, 202601),
      fetchSubmissionTarget(96, 2, 202601),
    ]);

    expect(first.monthColumns).toHaveLength(2);
    expect(second.targetPeriodKey).toBe(202612);
    expect(apiFetchMock).toHaveBeenCalledTimes(1);
  });
});
