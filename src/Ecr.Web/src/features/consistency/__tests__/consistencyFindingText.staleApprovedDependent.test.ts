import { describe, it, expect } from 'vitest';
import { consistencyFindingText } from '@/features/consistency/consistencyFindingText';

/**
 * ✎ B80 N4: a `STALE_APPROVED_DEPENDENT` finding (an approved month of a consumer whose source changed) arrives
 * as the envelope `consistency.finding.STALE_APPROVED_DEPENDENT`; the seed has one text for both reasons. The catalog in the test
 * is empty, so `t()` returns the marker `⟦key (parameters)⟧`.
 * Mutation: remove the branch from the `switch` — raw JSON (`translated: false`), red.
 */
describe('consistencyFindingText: STALE_APPROVED_DEPENDENT', () => {
  it.each(['notApproved', 'reapproved'])('перекладає конверт (reason=%s), а не показує сирий JSON', (reason) => {
    const raw = JSON.stringify({
      k: 'consistency.finding.STALE_APPROVED_DEPENDENT',
      p: { documentId: '96', periodKey: '202603', sourceDocumentId: '412', sourcePeriodKey: '202603', reason },
    });

    const result = consistencyFindingText(raw);

    expect(result.translated).toBe(true);
    expect(result.text).toBe(
      `⟦consistency.finding.STALE_APPROVED_DEPENDENT (documentId=96, periodKey=202603, sourceDocumentId=412, sourcePeriodKey=202603, reason=${reason})⟧`,
    );
  });
});
