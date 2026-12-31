import { describe, expect, it } from 'vitest';
import type { DocumentTableDto } from '@/api/types';
import type { CalculationIssues } from '@/features/calculationIssues/api';
import { registryNoteText } from '@/features/calculationIssues/registryNotes';
import { distinctNotes, registryNoteIssues, type RegistryNote } from '../registryNoteIssues';
import { readSeedEnCatalog } from '@/test/seedSql';

const note = (periodKey: number, kind: string, tableCode: string, rows: number, sheetCopyId: number | null = null): RegistryNote =>
  ({ periodKey, note: kind, tableCode, rows, sheetCopyId });
const table = (tableCode: string, sheetCopyId: number | null = null): DocumentTableDto =>
  ({ tableCode, sheetCopyId, sheetCode: 'S1', tableNameL10n: { values: { en: `Table ${tableCode}` } } }) as unknown as DocumentTableDto;

describe('notes of a calculation in Issues', () => {
  it('are one line for each note, with its rows and the tables of the page', () => {
    const items = registryNoteIssues(
      [note(203101, 'Ended', 'T1', 2), note(203101, 'Ended', 'T2', 3), note(203101, 'NotChosen', 'T1', 1), note(203101, 'Draft', 'Hidden', 9)],
      [table('T1'), table('T2')],
      false,
    );

    expect(items.map((item) => [item.problem, item.count, item.where])).toEqual([
      [expect.stringContaining('registryNote.ended'), 5, 'Table T1 · Table T2'],
      [expect.stringContaining('registryNote.notChosen'), 1, 'Table T1'],
    ]);
  });

  it('name the months of a year document', () => {
    const [item] = registryNoteIssues([note(203102, 'Ended', 'T1', 2), note(203101, 'Ended', 'T1', 2)], [table('T1')], true, (month) => String(month));

    expect(item).toMatchObject({ periods: [203101, 203102], where: 'Table T1 · 203101, 203102', count: 4 });
  });

  it('the same answer read twice is one note, a copy of the sheet is another', () => {
    const answer = (notes: RegistryNote[]) => ({ items: [], notes }) as unknown as CalculationIssues;

    expect(distinctNotes([answer([note(203101, 'Ended', 'T1', 2)]), answer([note(203101, 'Ended', 'T1', 2), note(203101, 'Ended', 'T1', 1, 7)]), null])).toHaveLength(2);
  });

  it('every note of the server has a text in the catalog', () => {
    for (const kind of ['Draft', 'Ended', 'NotYet', 'PartOfMonth', 'NotChosen', 'NoRow', 'Unclear', 'HistoryNotRead', 'RowsOff', 'NoTable']) {
      expect(registryNoteText(kind), kind).not.toBe(kind);
      expect(readSeedEnCatalog(), kind).toContain(`calculation.registryNote.${kind[0]!.toLowerCase()}${kind.slice(1)}`);
    }
  });
});
