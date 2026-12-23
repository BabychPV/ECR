import { describe, expect, it } from 'vitest';
import type { DocumentTableDto } from '@/api/types';
import type { CalculationIssue, CalculationIssues } from '@/features/calculationIssues/api';
import { countByTable, issuesOfSheet } from '@/features/calculationIssues/calculationIssuesModel';
import { lockedMonthKey, lockedMonthNumberKey } from '@/features/calculationIssues/lockedMonths';
import { lockedMonthsOf } from '@/features/calculationIssues/useLockedMonths';
import type { MonthUnmatchedRows } from '../../useUnmatchedRows';
import { buildDocumentIssues, issueTotals, type IssueNames, type IssueSources } from '../documentIssuesModel';

/**
 * ✎ integ-required-inputs-submit-gap AC-3 (людина 02.12: «якщо в мене не працювало обладнення в цьому місяці — тоді я подав і
 * попереджень не має бути, але якщо я повертаюся у чернетку — так, вони мають повернутися»): «Missing input» поданого чи
 * затвердженого місяця не показується й не рахується (Issues, лічильники аркуша й документа, бейдж таблиці); чернетка — як було.
 */
const T: DocumentTableDto = {
  allowsDynamicRows: false,
  copyOrdinal: 1,
  isCopyable: false,
  maxDynamicRows: null,
  sheetCode: 'S5',
  sheetCopyId: null,
  sheetDefId: 7,
  sheetNameL10n: { values: { en: '5.08 Tank farms' } },
  sheetOrdinal: 0,
  tableCode: 'T5',
  tableDefId: 5,
  tableInstanceId: 50,
  tableNameL10n: { values: { en: 'Table 5' } },
  tableOrdinal: 0,
} as DocumentTableDto;
const Tables = [T];
const Year = 202600;
const Oct = 202610;
const Nov = 202611;

const names: IssueNames = {
  rowName: (_instance, rowKey) => `row ${rowKey}`,
  columnName: (_instance, columnCode) => `Col ${columnCode}`,
};

function missing(monthNumber: number, rowKey = 'R1'): CalculationIssue {
  return {
    tableCode: 'T5',
    sheetCopyId: null,
    rowNumber: 1,
    rowKey,
    kind: 'MissingInputs',
    methodologyCode: 'M8',
    detectedAt: '',
    monthNumber,
    columns: [{ code: 'QTY', nameL10n: { values: { en: 'Quantity' } } }],
  } as CalculationIssue;
}

function month(periodKey: number, items: readonly CalculationIssue[]): MonthUnmatchedRows {
  return { periodKey, rows: { issues: items, hints: [], formulaErrors: [], finishedAt: null, sourceIssues: [] } };
}

function sources(partial: Partial<IssueSources>): IssueSources {
  return {
    tables: Tables,
    periodKey: Year,
    yearLayout: true,
    messages: [],
    calc: [month(Oct, [missing(10)]), month(Nov, [missing(11)])],
    needsInput: [],
    attention: [],
    edited: new Set(),
    names,
    ...partial,
  };
}

const status = (periodKey: number, monthNumber: number, sheetStatus: string) => ({
  tableDefId: 5,
  columnCode: `QTY_M${String(monthNumber)}`,
  monthNumber,
  periodKey,
  sheetStatus,
});

describe('AC-3: «Missing input» поданого/затвердженого місяця — не в Issues і не в лічильниках', () => {
  it('жовтень подано, листопад — чернетка: лишається лише листопад; лічильники аркуша й документа рахують один', () => {
    const locked = lockedMonthsOf([{ monthColumns: [status(Oct, 10, 'Submitted'), status(Nov, 11, 'Draft')] as never }]);
    const issues = buildDocumentIssues(sources({ lockedMonths: locked }));

    expect(issues.items).toHaveLength(1);
    expect(issues.items[0]?.count).toBe(1);
    expect(issueTotals(issues, 'S5')).toMatchObject({ sheet: 1, document: 1 });
  });

  it('обидва місяці подано/затверджено — порожньо, лічильники 0', () => {
    const locked = lockedMonthsOf([{ monthColumns: [status(Oct, 10, 'Submitted'), status(Nov, 11, 'Approved')] as never }]);
    const issues = buildDocumentIssues(sources({ lockedMonths: locked }));

    expect(issues.items).toHaveLength(0);
    expect(issueTotals(issues, 'S5')).toMatchObject({ sheet: 0, document: 0 });
  });

  it('повернули в чернетку (немає замка) — попередження повертаються без жодної дії (збережені проблеми не видалялись)', () => {
    const locked = lockedMonthsOf([{ monthColumns: [status(Oct, 10, 'Draft'), status(Nov, 11, 'Rejected')] as never }]);
    expect(locked.size).toBe(0);
    const issues = buildDocumentIssues(sources({ lockedMonths: locked }));

    expect(issueTotals(issues, 'S5')).toMatchObject({ sheet: 2, document: 2 });
  });

  it('бейдж таблиці (навігатор) = пунктам Issues: заблокований місяць не дає «1»', () => {
    const data = { items: [missing(10), missing(11)] } as CalculationIssues;
    const locked = lockedMonthsOf([{ monthColumns: [status(Oct, 10, 'Approved'), status(Nov, 11, 'Approved')] as never }]);

    expect(countByTable(issuesOfSheet(data, Tables, null, locked)).get('T5')).toBeUndefined();
    expect(countByTable(issuesOfSheet(data, Tables, null)).get('T5')).toBe(1);
    expect(countByTable(issuesOfSheet(data, Tables, null, lockedMonthsOf([{ monthColumns: [status(Oct, 10, 'Submitted')] as never }]))).get('T5')).toBe(1);
  });

  it('інші види проблем поданого місяця не ховаються (лише «бракує входів»)', () => {
    const rule = { ...missing(10), kind: 'NoMatchingRule', columns: null } as CalculationIssue;
    const locked = lockedMonthsOf([{ monthColumns: [status(Oct, 10, 'Submitted')] as never }]);
    const issues = buildDocumentIssues(sources({ calc: [month(Oct, [rule])], lockedMonths: locked }));

    expect(issueTotals(issues, 'S5').sheet).toBe(1);
  });

  it('ключі замка: таблиця × період і таблиця × номер місяця; відповідь без переліку пропускається', () => {
    const locked = lockedMonthsOf([{ monthColumns: [status(Oct, 10, 'Submitted')] as never }, null, {} as never]);
    expect([...locked].sort()).toEqual([lockedMonthKey(5, Oct), lockedMonthNumberKey(5, 10)].sort());
  });
});

/**
 * fx-doc-list-year-issue-counts (review MED): the monthly layout follows the same rule for SAVED findings: "missing input" of a
 * submitted sheet is neither shown nor counted, everything else of that sheet stays. The document list counts the same way.
 */
describe('monthly layout: saved "missing input" findings of a submitted sheet', () => {
  const saved = (ruleCode: string, rowKey: string) =>
    ({ severity: 'Warning', ruleCode, message: ruleCode, tableDefId: 5, rowKey, columnCode: 'QTY', blocksSave: false }) as never;
  const monthly = (submitted: readonly number[]) =>
    sources({
      periodKey: Oct,
      yearLayout: false,
      calc: [],
      messages: [saved('ECR-CALC-0437', 'R1'), saved('ECR-CALC-0437', 'R2'), saved('CAP', 'R3')],
      ...{ submittedTables: new Set(submitted) },
    });

  it('submitted: only the other finding is left', () => {
    expect(issueTotals(buildDocumentIssues(monthly([5])), 'S5').document).toBe(1);
  });

  it('draft, or another sheet submitted: all three', () => {
    expect(issueTotals(buildDocumentIssues(monthly([])), 'S5').document).toBe(3);
    expect(issueTotals(buildDocumentIssues(monthly([6])), 'S5').document).toBe(3);
  });
});
