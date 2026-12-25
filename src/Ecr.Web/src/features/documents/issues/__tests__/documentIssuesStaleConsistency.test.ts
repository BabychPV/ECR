import { describe, expect, it } from 'vitest';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import { buildDocumentIssues, submitBlockedWhy, type IssueNames, type IssueSources } from '../documentIssuesModel';

/**
 * ✎ integ-issues-stale-consistency AC-2 (P-1204-VALIDATION-ISSUES-IDEAL): причина `ECR-SUB-4221` за видом відмови —
 * «результати застарілі» не показує текст «приховано».
 */
const Tbl = {
  allowsDynamicRows: false,
  copyOrdinal: 1,
  isCopyable: false,
  maxDynamicRows: null,
  sheetCode: 'S1',
  sheetCopyId: null,
  sheetDefId: 7,
  sheetNameL10n: { values: { en: 'Sheet' } },
  sheetOrdinal: 0,
  tableCode: 'T1',
  tableDefId: 1,
  tableInstanceId: 10,
  tableNameL10n: { values: { en: 'Table' } },
  tableOrdinal: 0,
} as DocumentTableDto;

const names: IssueNames = { rowName: (_i, rowKey) => rowKey, columnName: (_i, code) => code };

function finding(partial: Partial<ValidationFindingDto>): ValidationFindingDto {
  return {
    blocksSave: false,
    columnCode: null,
    message: 'm',
    rowKey: null,
    ruleCode: 'ECR-SUB-4221',
    severity: 'Error',
    tableDefId: 1,
    ...partial,
  } as ValidationFindingDto;
}

function sources(messages: readonly ValidationFindingDto[]): IssueSources {
  return { tables: [Tbl], periodKey: 202601, yearLayout: false, messages, calc: [], needsInput: [], attention: [], edited: new Set(), names };
}

describe('AC-2: причина ECR-SUB-4221 за видом відмови', () => {
  it('«результати застарілі» (на таблиці) — свій текст; «приховане» (tableDefId 0) — hidden', () => {
    const stale = buildDocumentIssues(sources([finding({ tableDefId: 1 })])).items[0];
    expect(stale?.why).toContain('inspector.issues.why.staleResults');
    expect(stale?.why).not.toContain('inspector.issues.why.hidden');

    const hidden = buildDocumentIssues(sources([finding({ tableDefId: 0 })])).items[0];
    expect(hidden?.why).toContain('inspector.issues.why.hidden');
  });

  it.each(['err.ECR-SUB-4221.neverCalculated', 'err.ECR-SUB-4221.neverCalculatedNoRight'])(
    'a month never calculated (%s): its own reason, cured by "Recalculate"',
    (messageKey) => {
      const item = buildDocumentIssues(sources([finding({ messageKey })])).items[0];
      expect(item?.why).toContain('inspector.issues.why.neverCalculated');
      expect(item?.targetLabel).toBe('recalculate');
      expect(item?.target).toBeNull();
    },
  );

  it.each(['err.ECR-SUB-4221.staleSourceSheet', 'err.ECR-SUB-4221.staleSources', 'err.ECR-SUB-4221.staleSourcesNoRight'])(
    'results of another sheet are out of date (%s): its own reason and no "Recalculate" for this sheet, which would not help',
    (messageKey) => {
      const item = buildDocumentIssues(sources([finding({ messageKey })])).items[0];
      expect(item?.why).toContain('inspector.issues.why.staleSource');
      expect(item?.targetLabel).not.toBe('recalculate');
      expect(item?.target).toBeNull();
    },
  );

  it.each([
    'err.ECR-SUB-4221.staleSourceMonths',
    'err.ECR-SUB-4221.staleSourceMonthsNoRight',
    'err.ECR-SUB-4221.staleSourceMonthsHidden',
  ])(
    'numbers of other months are out of date (%s): its own reason and no "Recalculate" for this sheet, which would not help',
    (messageKey) => {
      const item = buildDocumentIssues(sources([finding({ messageKey })])).items[0];
      expect(item?.why).toContain('inspector.issues.why.staleSourceMonths');
      expect(item?.targetLabel).not.toBe('recalculate');
      expect(item?.target).toBeNull();
    },
  );

  it('submitBlockedWhy відрізняє види', () => {
    const id = (key: string) => key;
    expect(submitBlockedWhy(true, id)).toBe('inspector.issues.why.staleResults');
    expect(submitBlockedWhy(false, id)).toBe('inspector.issues.why.hidden');
  });
});
