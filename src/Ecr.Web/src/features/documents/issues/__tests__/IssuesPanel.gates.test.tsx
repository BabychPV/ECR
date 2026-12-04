import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { testTheme } from '@/test/render';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import type { FormulaErrorIssue } from '@/features/calculationIssues/api';
import { buildDocumentIssues, issueTotals, type IssueNames } from '../documentIssuesModel';
import { IssuesPanel } from '../IssuesPanel';

/**
 * ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-0/AC-3): панель показує ворота документа в розділі «gate» (не «Document header»),
 * а лічильник — кількість комірок «Show N places»; залежні підписані окремо.
 */
const T = {
  allowsDynamicRows: false,
  copyOrdinal: 1,
  isCopyable: false,
  maxDynamicRows: null,
  sheetCode: 'A',
  sheetCopyId: null,
  sheetDefId: 1,
  sheetNameL10n: { values: { en: 'Sheet A' } },
  sheetOrdinal: 0,
  tableCode: 'T1',
  tableDefId: 1,
  tableInstanceId: 10,
  tableNameL10n: { values: { en: 'Table 1' } },
  tableOrdinal: 0,
} as DocumentTableDto;

const names: IssueNames = { rowName: (_i, rowKey) => `row ${rowKey}`, columnName: (_i, code) => `Col ${code}` };

const error = (rowKey: string, dependentCount: number): FormulaErrorIssue =>
  ({ tableCode: 'T1', sheetCopyId: null, rowKey, rowNumber: 1, columnCode: 'CO2', columnHeaderL10n: null, kind: 'Error', errorCode: '#N/A', dependentCount, formula: 'F()', inputs: [], since: '2026-12-01T00:00:00Z', source: null }) as unknown as FormulaErrorIssue;

function show(messages: ValidationFindingDto[], formulaErrors: FormulaErrorIssue[]): void {
  const issues = buildDocumentIssues({
    tables: [T],
    periodKey: 202612,
    yearLayout: false,
    messages,
    calc: [{ periodKey: 202612, rows: { issues: [], hints: [], formulaErrors, finishedAt: null, sourceIssues: [] } }],
    needsInput: [],
    attention: [],
    edited: new Set(),
    names,
  });
  render(
    <MantineProvider theme={testTheme}>
      <IssuesPanel
        issues={issues}
        totals={issueTotals(issues, 'A')}
        activeSheet="A"
        activeSheetName="Sheet A"
        onGo={() => undefined}
        onSplit={() => undefined}
        checkedPeriod="December 2026"
        checkedAt={null}
      />
    </MantineProvider>,
  );
}

afterEach(cleanup);

describe('IssuesPanel: ворота й залежні', () => {
  it('«приховане» — у розділі «gate», а не «Document header»', () => {
    const hidden = { severity: 'Error', ruleCode: 'ECR-SUB-4221', message: 'hidden', tableDefId: 0, rowKey: null, columnCode: null, blocksSave: false } as ValidationFindingDto;
    show([hidden], []);

    expect(document.querySelector('[data-issues-kind="gate"]')?.textContent).toContain('inspector.issues.kind.gate');
    expect(document.querySelector('[data-issues-kind="header"]')).toBeNull();
  });

  it('2 комірки, по 3 залежні: бейдж = 2 (як «Show 2 places»), залежні — окремим підписом 6', () => {
    show([], [error('R1', 3), error('R2', 3)]);

    expect(document.querySelector('[data-issue-count]')?.getAttribute('data-issue-count')).toBe('2');
    expect(document.querySelector('[data-issue-expand]')?.textContent).toContain('count=2');
    expect(document.querySelector('[data-issue-dependent]')?.getAttribute('data-issue-dependent')).toBe('6');
    expect(document.querySelector('[data-issue-dependent]')?.textContent).toContain('inspector.issues.dependent');
  });

  it('без залежних — підпису немає', () => {
    show([], [error('R1', 0), error('R2', 0)]);

    expect(document.querySelector('[data-issue-dependent]')).toBeNull();
  });
});
