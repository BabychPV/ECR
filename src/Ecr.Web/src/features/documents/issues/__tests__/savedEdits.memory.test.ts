import { beforeEach, describe, expect, it } from 'vitest';
import {
  calcSavedCellsOf,
  clearCalcSavedCells,
  clearSavedCells,
  lastSavedAtOf,
  lastSavedSeq,
  noteSavedCells,
  resetSavedCells,
  savedCellsOf,
} from '../savedEdits';

/** I20: a tab that is open for days keeps the marks of the documents saved last; what was typed is on the server before a mark is made. */
describe('memory of the saved cells', () => {
  const Limit = 100;
  const save = (documentId: number, columnCode = 'C1'): void =>
    noteSavedCells(documentId, documentId * 10, 202601, [{ rowKey: 'R1', cells: [{ columnCode }] }]);

  beforeEach(resetSavedCells);

  it('20 cycles of 50 documents stay under the limit', () => {
    const documents = Array.from({ length: 1000 }, (_, i) => i + 1);
    for (let cycle = 0; cycle < 20; cycle += 1) {
      for (const id of documents.slice(cycle * 50, (cycle + 1) * 50)) save(id);
    }

    expect(documents.filter((id) => savedCellsOf(id).cells.length > 0).length).toBeLessThanOrEqual(Limit);
    expect(documents.filter((id) => calcSavedCellsOf(id).cells.length > 0).length).toBeLessThanOrEqual(Limit);
    expect(documents.filter((id) => lastSavedAtOf(id) !== null).length).toBeLessThanOrEqual(Limit);
    // The last ones are all there.
    expect(documents.slice(-50).every((id) => savedCellsOf(id).cells.length === 1 && lastSavedAtOf(id) !== null)).toBe(true);
  });

  it('nothing is kept of a document whose cells were checked and calculated', () => {
    save(1);
    clearSavedCells(1, lastSavedSeq());
    clearCalcSavedCells(1, lastSavedSeq());

    expect(savedCellsOf(1)).toBe(savedCellsOf(2));
    expect(calcSavedCellsOf(1)).toBe(calcSavedCellsOf(2));
  });

  it('a cell saved 20 times is one mark, and a check started before the last save does not take it away', () => {
    for (let cycle = 0; cycle < 19; cycle += 1) save(1);
    const started = lastSavedSeq();
    save(1);
    save(1, 'C2');
    expect(savedCellsOf(1).cells.map((cell) => cell.columnCode)).toEqual(['C1', 'C2']);
    expect(calcSavedCellsOf(1).cells).toHaveLength(2);

    clearSavedCells(1, started);
    clearCalcSavedCells(1, started);
    expect(savedCellsOf(1).cells).toHaveLength(2);
    expect(calcSavedCellsOf(1).cells).toHaveLength(2);
  });
});
