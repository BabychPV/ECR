import { describe, it, expect } from 'vitest';
import { consistencyFindingText } from '@/features/consistency/consistencyFindingText';
import { ruleLabel } from '@/features/consistency/consistencyRules';

/**
 * F329: a year that is only partly in the archive. The catalog in the test is empty, so `t()` returns the marker `⟦key (parameters)⟧`.
 * Mutation: remove the `ARCHIVE_PART_OF_YEAR` branch from one of the two `switch` - red.
 */
describe('consistencyFindingText: ARCHIVE_PART_OF_YEAR', () => {
  it('translates the finding with the months of both sides and the call, and names the rule', () => {
    const raw = JSON.stringify({
      k: 'consistency.finding.ARCHIVE_PART_OF_YEAR',
      p: { year: '2087', archived: '208701', live: '208702, 208703', call: 'EXEC x;' },
    });

    expect(consistencyFindingText(raw)).toMatchObject({
      translated: true,
      text: '⟦consistency.finding.ARCHIVE_PART_OF_YEAR (year=2087, archived=208701, live=208702, 208703, call=EXEC x;)⟧',
    });
    expect(ruleLabel('ARCHIVE_PART_OF_YEAR')).toBe('⟦consistency.rule.ARCHIVE_PART_OF_YEAR⟧');
  });
});
