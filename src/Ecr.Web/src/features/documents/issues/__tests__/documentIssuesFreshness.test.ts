import { describe, expect, it } from 'vitest';
import type { DocumentTableDto } from '@/api/types';
import type { CalculationIssue, CalculationIssues } from '@/features/calculationIssues/api';
import { countByTable, issuesOfSheet } from '@/features/calculationIssues/calculationIssuesModel';
import type { NeedsInputTable } from '@/features/grid/needsInputState';
import type { MonthUnmatchedRows } from '../../useUnmatchedRows';
import {
  buildDocumentIssues,
  calcFreshnessOf,
  calcSavedCellKey,
  issueTotals,
  type IssueNames,
  type IssueSources,
} from '../documentIssuesModel';

/**
 * ✎ integ-issues-freshness (людина 29.11, doc 96 7b.Water): «позаповнював обов'язкові, але помилки ще висять» і жовте
 * «1» біля таблиці поруч із «Nothing to fix». Без фіксу червоні: (AC-2) бейдж рахував RowInactive; (AC-0) «Missing input»
 * збереженої заповненої комірки лишався до кінця перерахунку; (AC-0/3) Issues не казав, що перелік оновлюється.
 */
function table(tableDefId: number, tableOrdinal: number): DocumentTableDto {
  return {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode: 'S7B',
    sheetCopyId: null,
    sheetDefId: 7,
    sheetNameL10n: { values: { en: '7b.Water' } },
    sheetOrdinal: 0,
    tableCode: `T${String(tableDefId)}`,
    tableDefId,
    tableInstanceId: tableDefId * 10,
    tableNameL10n: { values: { en: `Table ${String(tableDefId)}` } },
    tableOrdinal,
  } as DocumentTableDto;
}

const T7b = table(1, 0);
const T7c = table(2, 1);
const Tables = [T7b, T7c];
const Period = 202601;

const names: IssueNames = {
  rowName: (_instance, rowKey) => `row ${rowKey}`,
  columnName: (_instance, columnCode) => `Col ${columnCode}`,
};

function issue(partial: Partial<CalculationIssue>): CalculationIssue {
  return {
    tableCode: 'T1',
    sheetCopyId: null,
    rowNumber: 1,
    rowKey: 'R1',
    kind: 'MissingInputs',
    methodologyCode: 'M',
    detectedAt: '',
    ...partial,
  } as CalculationIssue;
}

function month(items: readonly CalculationIssue[]): MonthUnmatchedRows {
  return { periodKey: Period, rows: { issues: items, hints: [], formulaErrors: [], finishedAt: null, sourceIssues: [] } };
}

function sources(partial: Partial<IssueSources>): IssueSources {
  return {
    tables: Tables,
    periodKey: Period,
    yearLayout: false,
    messages: [],
    calc: [],
    needsInput: [],
    attention: [],
    edited: new Set(),
    names,
    ...partial,
  };
}

/** Сітка таблиці T1 змонтована; порожні — лише перелічені комірки. */
function live(cells: readonly { rowKey: string; columnCode: string }[]): NeedsInputTable {
  return {
    tableInstanceId: T7b.tableInstanceId,
    tableDefId: T7b.tableDefId,
    periodKey: Period,
    order: 0,
    labelOffset: 0,
    cells: cells.map((cell, index) => ({
      ...cell,
      level: 'warn',
      source: 'calcIssue',
      methodologies: ['M'],
      rowIndex: index,
      columnIndex: 1,
    })),
  };
}

const missingQtyAndHours = issue({ rowKey: 'R1', columns: [{ code: 'QTY', nameL10n: { values: { en: 'Quantity' } } }, { code: 'HRS', nameL10n: { values: { en: 'Hours' } } }] });

describe('AC-2: бейдж навігатора і Issues — одне правило (isPersonFacingIssue)', () => {
  it('7b: лише RowInactive (рядок «Volume…» без статусу) — бейджа немає, і в Issues нічого', () => {
    const data: CalculationIssues = { items: [issue({ kind: 'RowInactive', rowKey: 'R3', rowNumber: 3 })] } as CalculationIssues;

    expect(countByTable(issuesOfSheet(data, Tables, null)).get('T1')).toBeUndefined();
    const issues = buildDocumentIssues(sources({ calc: [month(data.items)] }));
    expect(issues.items).toHaveLength(0);
    expect(issueTotals(issues, 'S7B').sheet).toBe(0);
  });

  /*
   * ✎ Рішення координатора 29.11 (Q2): СТОРОЖ — число бейджа таблиці = числу пунктів Issues, що ведуть у цю таблицю
   * (не сирих рядків): «1» біля таблиці поруч із «3» у переліку не буває. RowInactive не дає ні того, ні іншого.
   */
  it('для кожної таблиці число бейджа = числу пунктів Issues цієї таблиці', () => {
    const data: CalculationIssues = {
      items: [
        issue({ kind: 'RowInactive', rowKey: 'R3', rowNumber: 3 }),
        issue({ kind: 'StepError', rowKey: 'R4', rowNumber: 4, stepCode: 'S', errorCode: '#N/A', affectedCount: 3 }),
        issue({ kind: 'StepError', rowKey: 'R5', rowNumber: 5, stepCode: 'S', errorCode: '#N/A' }),
        issue({ kind: 'CategoryRuleRejected', rowKey: 'R6', rowNumber: 6 }),
        issue({ kind: 'NoMatchingRule', tableCode: 'T2', rowKey: 'X1' }),
        issue({ kind: 'NoMatchingRule', tableCode: 'T2', rowKey: 'X2' }),
        issue({ kind: 'MissingInputs', tableCode: 'T2', rowKey: 'X3', columns: [{ code: 'QTY', nameL10n: { values: { en: 'Quantity' } } }] }),
      ],
    } as CalculationIssues;

    const badges = countByTable(issuesOfSheet(data, Tables, null));
    const issues = buildDocumentIssues(sources({ calc: [month(data.items)] }));
    for (const t of Tables) {
      const items = issues.items.filter((item) =>
        item.entries.some((entry) => entry.target?.type === 'cell' && entry.target.tableInstanceId === t.tableInstanceId),
      ).length;
      expect(badges.get(t.tableCode) ?? 0, t.tableCode).toBe(items);
    }
    // T1: «помилка кроку» (2 рядки) і «відхилено правилом» — 2 пункти; T2: «без правила» і «бракує входів» — 2.
    expect(badges.get('T1')).toBe(2);
    expect(badges.get('T2')).toBe(2);
  });
});

describe('AC-0: «Missing input» збереженої заповненої комірки зникає одразу', () => {
  it('обидві колонки збережено й заповнено — пункт зникає; лічильник аркуша 0', () => {
    const before = buildDocumentIssues(sources({ calc: [month([missingQtyAndHours])], needsInput: [live([{ rowKey: 'R1', columnCode: 'QTY' }, { rowKey: 'R1', columnCode: 'HRS' }])] }));
    expect(issueTotals(before, 'S7B').sheet).toBe(1);

    const after = buildDocumentIssues(
      sources({
        calc: [month([missingQtyAndHours])],
        needsInput: [live([])],
        calcSaved: new Set([calcSavedCellKey(T7b.tableInstanceId, 'R1', 'QTY'), calcSavedCellKey(T7b.tableInstanceId, 'R1', 'HRS')]),
      }),
    );
    expect(after.items).toHaveLength(0);
    expect(issueTotals(after, 'S7B').sheet).toBe(0);
  });

  it('одну колонку заповнено — пункт лишається й називає лише другу', () => {
    const after = buildDocumentIssues(
      sources({
        calc: [month([missingQtyAndHours])],
        needsInput: [live([{ rowKey: 'R1', columnCode: 'HRS' }])],
        calcSaved: new Set([calcSavedCellKey(T7b.tableInstanceId, 'R1', 'QTY')]),
      }),
    );
    expect(after.items).toHaveLength(1);
    const technical = JSON.stringify(after.items[0]?.technical);
    expect(technical).toContain('HRS');
    expect(technical).not.toContain('"QTY"');
  });

  it('збережену комірку очистили (у сітці знову порожня) — пункт лишається', () => {
    const after = buildDocumentIssues(
      sources({
        calc: [month([missingQtyAndHours])],
        needsInput: [live([{ rowKey: 'R1', columnCode: 'QTY' }, { rowKey: 'R1', columnCode: 'HRS' }])],
        calcSaved: new Set([calcSavedCellKey(T7b.tableInstanceId, 'R1', 'QTY'), calcSavedCellKey(T7b.tableInstanceId, 'R1', 'HRS')]),
      }),
    );
    expect(after.items).toHaveLength(1);
  });

  it('незбережене (лише в сітці) і інші види проблем не чіпаються', () => {
    const step = issue({ kind: 'StepError', rowKey: 'R1', stepCode: 'S', errorCode: '#N/A' });
    const after = buildDocumentIssues(sources({ calc: [month([missingQtyAndHours, step])], needsInput: [live([])] }));
    expect(after.items.length).toBeGreaterThanOrEqual(1);
    expect(after.items.some((item) => item.causeKind === 'stepError')).toBe(true);
    expect(after.items.some((item) => item.causeKind === 'missingInputs')).toBe(true);
  });
});

describe('AC-0/AC-3: calcFreshnessOf — «Recalculating… issues will update» / «may be outdated»', () => {
  it('задача є — pending; застаріло й є збережене після прогону — pending; застаріло без нього — stale; актуально — null', () => {
    expect(calcFreshnessOf(undefined, 3)).toBeNull();
    expect(calcFreshnessOf({ activeJobs: [{}], resultsStale: false, staleMonths: [] }, 0)).toBe('pending');
    expect(calcFreshnessOf({ activeJobs: [], resultsStale: true, staleMonths: [] }, 2)).toBe('pending');
    expect(calcFreshnessOf({ activeJobs: [], resultsStale: true, staleMonths: [] }, 0)).toBe('stale');
    expect(calcFreshnessOf({ activeJobs: [], resultsStale: false, staleMonths: [{ recalculable: false }] }, 0)).toBeNull();
    expect(calcFreshnessOf({ activeJobs: [], resultsStale: false, staleMonths: [{ recalculable: true }] }, 0)).toBe('stale');
    expect(calcFreshnessOf({ activeJobs: [], resultsStale: false, staleMonths: [] }, 5)).toBeNull();
  });

  it('F199: a calculation owed without a job can wait for hours: the issues may be old, they are not being recalculated', () => {
    const owed = { jobId: 'owed', kind: 'owed' };
    expect(calcFreshnessOf({ activeJobs: [owed], resultsStale: false, staleMonths: [] }, 0)).toBe('stale');
    expect(calcFreshnessOf({ activeJobs: [owed], resultsStale: true, staleMonths: [] }, 0)).toBe('stale');
    expect(calcFreshnessOf({ activeJobs: [owed, { jobId: 'j', kind: 'auto' }], resultsStale: true, staleMonths: [] }, 0)).toBe('pending');
  });
});
