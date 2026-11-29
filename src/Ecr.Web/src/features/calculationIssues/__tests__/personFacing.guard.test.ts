import { describe, expect, it, vi } from 'vitest';
import type { DocumentTableDto } from '@/api/types';
import type { CalculationIssues } from '../api';
import { countByTable, issuesOfSheet } from '../calculationIssuesModel';
import { buildDocumentIssues } from '@/features/documents/issues/documentIssuesModel';

/**
 * ✎ integ-issues-freshness AC-2 — СТОРОЖ: «чи показувати проблему розрахунку людині» вирішує ОДНА функція
 * (`isPersonFacingIssue`), і її кличуть ОБИДВА споживачі: бейдж таблиці навігатора (`countByTable`) і Issues
 * (`buildDocumentIssues`). Пакет C змінить правило лише там. Підміна функції на «нічого не показувати» мусить погасити
 * обидва — якщо хтось знову відфільтрує по-своєму (чи не відфільтрує), тест червоніє.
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
