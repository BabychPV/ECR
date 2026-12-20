import { describe, expect, it, vi } from 'vitest';
import type { DocumentTableDto } from '@/api/types';
import type { CalculationIssues } from '../api';
import { countByTable, issuesOfSheet } from '../calculationIssuesModel';
import { buildDocumentIssues } from '@/features/documents/issues/documentIssuesModel';

/**
 * ✎ integ-issues-freshness AC-2 — GUARD: "whether to show a calculation issue to the person" is decided by ONE function
 * (`isPersonFacingIssue`), and it is called by BOTH consumers: the navigator table badge (`countByTable`) and Issues
 * (`buildDocumentIssues`). Package C will change the rule only there. Replacing the function with "show nothing" must silence
 * both — if someone filters in their own way again (or does not filter), the test goes red.
 */
vi.mock('@/features/calculationIssues/personFacing', () => ({ isPersonFacingIssue: () => false, RowInactiveIssueKind: 'RowInactive' }));

const T1 = {
  allowsDynamicRows: false,
  copyOrdinal: 1,
  isCopyable: false,
  maxDynamicRows: null,
  sheetCode: 'S',
  sheetCopyId: null,
  sheetDefId: 1,
  sheetNameL10n: { values: { en: 'S' } },
  sheetOrdinal: 0,
  tableCode: 'T1',
  tableDefId: 1,
  tableInstanceId: 10,
  tableNameL10n: { values: { en: 'T1' } },
  tableOrdinal: 0,
} as DocumentTableDto;

const data = {
  items: [{ tableCode: 'T1', sheetCopyId: null, rowNumber: 1, rowKey: 'R1', kind: 'StepError', methodologyCode: 'M', detectedAt: '', stepCode: 'S', errorCode: '#N/A' }],
} as CalculationIssues;

describe('isPersonFacingIssue — єдине правило бейджа й Issues', () => {
  it('підмінене правило гасить і бейдж навігатора, і пункт Issues', () => {
    expect(countByTable(issuesOfSheet(data, [T1], null)).size).toBe(0);

    const issues = buildDocumentIssues({
      tables: [T1],
      periodKey: 202601,
      yearLayout: false,
      messages: [],
      calc: [{ periodKey: 202601, rows: { issues: data.items, hints: [], formulaErrors: [], finishedAt: null, sourceIssues: [] } }],
      needsInput: [],
      attention: [],
      edited: new Set(),
      names: { rowName: (_i, rowKey) => rowKey, columnName: (_i, code) => code },
    });
    expect(issues.items).toHaveLength(0);
  });
});
