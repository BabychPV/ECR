import { beforeEach, describe, expect, it } from 'vitest';
import { lastSavedAtOf, noteDocumentChanged, resetSavedCells } from '../../issues/savedEdits';
import { jobSeenAfterSaveOf, markRecalcSeenAfterSave } from '../useDocumentCalcStatus';

/** I20: a tab that is open for days knows the job of the last save only for the documents saved last. */
describe('memory of the jobs seen after a save', () => {
  const Limit = 100;

  beforeEach(resetSavedCells);

  it('20 cycles of 50 documents stay under the limit', () => {
    const documents = Array.from({ length: 1000 }, (_, i) => i + 1);
    for (let cycle = 0; cycle < 20; cycle += 1) {
      for (const id of documents.slice(cycle * 50, (cycle + 1) * 50)) {
        noteDocumentChanged(id);
        markRecalcSeenAfterSave(id, lastSavedAtOf(id));
      }
    }

    expect(documents.filter((id) => jobSeenAfterSaveOf(id) !== null).length).toBeLessThanOrEqual(Limit);
    expect(documents.slice(-50).every((id) => jobSeenAfterSaveOf(id) === lastSavedAtOf(id))).toBe(true);
  });
});
