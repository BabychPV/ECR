import { describe, it, expect } from 'vitest';
import { consistencyFindingText } from '@/features/consistency/consistencyFindingText';

/** Every reason why a table stays a copy per month has a text of its own. Remove a branch of the `switch`: raw JSON, red. */
describe('consistencyFindingText: MONTHS_IN_ROWS', () => {
  it.each([
    'NOT_RECORDED',
    'TYPED',
    'PERIOD_FORMULA',
    'METHODOLOGY',
    'MANUAL',
    'ARCHIVED',
    'DIFFERS',
    'NOT_COMPARED',
    'NOT_PROVEN',
    'NOT_SHOWN',
  ])('%s is translated', (reason) => {
    const key = `consistency.finding.MONTHS_IN_ROWS_${reason}`;

    const result = consistencyFindingText(JSON.stringify({ k: key, p: { table: 'T1' } }));

    expect(result).toEqual({ translated: true, text: `⟦${key} (table=T1)⟧` });
  });
});
