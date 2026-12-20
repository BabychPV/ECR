import { describe, it, expect } from 'vitest';
import { consistencyFindingText } from '@/features/consistency/consistencyFindingText';

/**
 * B70: a finding of direct archive editing (`ARCHIVE_CHECKSUM`, entity `arc.Period`) arrives as an envelope with the key
 * `consistency.finding.ARCHIVE_TAMPER`. The catalog in the test is empty, so `t()` returns the marker `⟦key (parameters)⟧`.
 * Mutation: remove the `ARCHIVE_TAMPER` branch from the `switch` — raw JSON is returned (`translated: false`), red.
 */
describe('consistencyFindingText: ARCHIVE_TAMPER', () => {
  it('перекладає конверт прямої правки архіву, а не показує сирий JSON', () => {
    const raw = JSON.stringify({
      k: 'consistency.finding.ARCHIVE_TAMPER',
      p: { period: '202706', runId: '15', cellsThen: '2', cellsNow: '1' },
    });

    const result = consistencyFindingText(raw);

    expect(result.translated).toBe(true);
    expect(result.text).toBe('⟦consistency.finding.ARCHIVE_TAMPER (period=202706, runId=15, cellsThen=2, cellsNow=1)⟧');
  });
});
