import { describe, expect, it } from 'vitest';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import { buildDocumentIssues, issueSummary, issueTableCounts, type DocumentIssues, type IssueSources } from '../documentIssuesModel';

/** F361: the issues of one table are the items of Issues, so the tables of a sheet add up to the sheet. */
function table(sheetCode: string, def: number, instance = def * 10, copy: number | null = null): DocumentTableDto {
  return {
    allowsDynamicRows: false, copyOrdinal: copy === null ? 1 : 2, isCopyable: copy !== null, maxDynamicRows: null, sheetCode, sheetCopyId: copy,
    sheetDefId: 1, sheetNameL10n: { values: { en: sheetCode } }, sheetOrdinal: sheetCode === 'A' ? 0 : 1, tableCode: `T${String(def)}`, tableDefId: def,
    tableInstanceId: instance, tableNameL10n: { values: { en: `Table ${String(def)}` } }, tableOrdinal: def,
  } as DocumentTableDto;
}
const finding = (tableDefId: number, rowKey: string | null, over: Partial<ValidationFindingDto> = {}): ValidationFindingDto => ({
  severity: 'Error', ruleCode: 'CAP', message: 'Over the cap', tableDefId, rowKey, columnCode: 'C1', blocksSave: false, ...over,
});
const build = (tables: DocumentTableDto[], over: Partial<IssueSources> = {}): DocumentIssues =>
  buildDocumentIssues({
    tables, periodKey: 209901, yearLayout: false, messages: [], calc: [], needsInput: [], attention: [], edited: new Set(),
    names: { rowName: (_instance, rowKey) => rowKey, columnName: (_instance, code) => code }, ...over,
  });

const A1 = table('A', 1);
const A2 = table('A', 2);
const B3 = table('B', 3);

describe('issueTableCounts', () => {
  it('an error on one sheet and a warning on the other: each table its own, the sum is the document', () => {
    // The stand: Info said "2 errors, 0 warnings", Issues had one error here and one warning there.
    const issues = build([A1, A2, B3], {
      messages: [finding(1, 'r1'), finding(1, 'r1', { ruleCode: 'FORMULA-ERROR' }), finding(3, 'r2', { severity: 'Warning' })],
    });

    expect([A1, A2, B3].map((own) => issueTableCounts(issues, own))).toEqual([
      { errors: 1, warnings: 0 },
      { errors: 0, warnings: 0 },
      { errors: 0, warnings: 1 },
    ]);
    expect(issueSummary(issues, 'A')).toEqual({ sheet: { errors: 1, warnings: 0 }, document: { errors: 1, warnings: 1 } });
  });

  it('a finding of the whole table counts, one of a hidden table does not', () => {
    const issues = build([A1], { messages: [finding(1, null, { columnCode: null }), finding(99, 'r1')] });
    expect(issueTableCounts(issues, A1)).toEqual({ errors: 1, warnings: 0 });
  });

  it('a copy of the sheet does not take the findings of the original', () => {
    const copy = table('A', 1, 77, 5);
    const issues = build([A1, copy], { messages: [finding(1, 'r1')] });
    expect([issueTableCounts(issues, A1), issueTableCounts(issues, copy)]).toEqual([{ errors: 1, warnings: 0 }, { errors: 0, warnings: 0 }]);
  });

  it('an item over two tables gives each its own places; its first table does not take them all', () => {
    const cell = (tableInstanceId: number, key: string, pending = false): object => ({
      key, where: key, text: null, pending, target: { type: 'cell', tableInstanceId, rowKey: key, columnCode: null },
    });
    const item = { kind: 'calc', severity: 'warning', sheetKey: 'A', tableDefId: 1, count: 3, entries: [cell(20, 'a'), cell(20, 'b'), cell(10, 'c'), cell(10, 'd', true)] };
    const issues = { items: [item], checked: true } as unknown as DocumentIssues;
    expect([issueTableCounts(issues, A1), issueTableCounts(issues, A2)]).toEqual([{ errors: 0, warnings: 1 }, { errors: 0, warnings: 2 }]);
  });
});
