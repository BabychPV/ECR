import { describe, expect, it } from 'vitest';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import type { FormulaErrorIssue, SourceIssue } from '@/features/calculationIssues/api';
import type { NeedsInputTable } from '@/features/grid/needsInputState';
import type { TableAttention } from '@/features/grid/rowAttentionStore';
import type { MonthUnmatchedRows, UnmatchedRows } from '../../useUnmatchedRows';
import { buildDocumentIssues, editedCellKey, issueTotals, type IssueNames, type IssueSources } from '../documentIssuesModel';

/**
 * ✎ D-584 (людина 28.11): одна модель проблем документа. Без фіксу червоні: модуля немає, кнопка рахувала лише
 * зауваження перевірки («у документі 56 проблем розрахунку, а Issues — без числа»).
 */
function table(sheetCode: string, sheetOrdinal: number, tableDefId: number, sheetCopyId: number | null = null): DocumentTableDto {
  return {
    allowsDynamicRows: false,
    copyOrdinal: sheetCopyId === null ? 1 : 2,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode,
    sheetCopyId,
    sheetDefId: sheetOrdinal + 1,
    sheetNameL10n: { values: { en: `Sheet ${sheetCode}` } },
    sheetOrdinal,
    tableCode: `T${String(tableDefId)}`,
    tableDefId,
    tableInstanceId: tableDefId * 10 + (sheetCopyId ?? 0),
    tableNameL10n: { values: { en: `Table ${String(tableDefId)}` } },
    tableOrdinal: 0,
  } as DocumentTableDto;
}

const A = table('A', 0, 1);
const B = table('B', 1, 2);
const Tables = [A, B];
const Period = 202606;

const names: IssueNames = {
  rowName: (_instance, rowKey, rowNumber) => (rowNumber === null ? `row ${rowKey}` : `row ${String(rowNumber)}`),
  columnName: (_instance, columnCode) => `Col ${columnCode}`,
};

function rows(partial: Partial<UnmatchedRows>): UnmatchedRows {
  return { issues: [], hints: [], formulaErrors: [], finishedAt: null, sourceIssues: [], ...partial };
}

function hse400Error(rowKey: string, rowNumber: number): FormulaErrorIssue {
  return {
    tableCode: 'T2',
    sheetCopyId: null,
    rowKey,
    rowNumber,
    columnCode: 'CO2',
    columnHeaderL10n: null,
    kind: 'Error',
    errorCode: '#N/A',
    dependentCount: 0,
    formula: "LAND_HSE400_COMPOSITION('X')",
    inputs: [],
    since: '2026-06-30T00:00:00Z',
    source: null,
  } as unknown as FormulaErrorIssue;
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

const finding = (partial: Partial<ValidationFindingDto>): ValidationFindingDto => ({
  severity: 'Error',
  ruleCode: 'CAP',
  message: 'Fuel is over the cap',
  tableDefId: 1,
  rowKey: 'R1',
  columnCode: 'C1',
  blocksSave: false,
  ...partial,
});

describe('buildDocumentIssues', () => {
  it('стенд doc 3 (червень): 56 комірок без складу HSE400 — ОДИН пункт «56 …» з «Open HSE400», навіть без перевірки', () => {
    const errors = Array.from({ length: 56 }, (_, i) => hse400Error(`R${String(i + 1)}`, i + 1));
    const month: MonthUnmatchedRows = { periodKey: Period, rows: rows({ formulaErrors: errors, formulaErrorTotal: 56 }) };
    const issues = buildDocumentIssues(sources({ messages: null, calc: [month] }));

    expect(issues.checked).toBe(false);
    expect(issues.items).toHaveLength(1);
    const [item] = issues.items;
    expect(item).toMatchObject({ kind: 'calc', sheetKey: 'B', count: 56, targetLabel: 'openHse400', severity: 'error' });
    expect(item?.problem).toContain('inspector.issues.calc.hse400.problem');
    expect(item?.why).not.toBeNull();
    expect(item?.target).toEqual({ type: 'hse400', periodKey: Period });
    // Друга дія — показати комірки в сітці; розгортання — 56 місць.
    expect(item?.secondary).toMatchObject({ type: 'cell', tableInstanceId: B.tableInstanceId, rowKey: 'R1' });
    expect(item?.entries).toHaveLength(56);
    expect(issueTotals(issues, 'A')).toMatchObject({ sheet: 0, document: 56 });
    expect(issueTotals(issues, 'B')).toMatchObject({ sheet: 56, document: 56 });
  });

  it('зауваження перевірки: однакове правило колонки — один пункт «N rows» з місцями; прихована таблиця — нічого', () => {
    const issues = buildDocumentIssues(
      sources({
        messages: [
          finding({ rowKey: 'R1', message: 'Fuel 5 is over the cap' }),
          finding({ rowKey: 'R2', message: 'Fuel 9 is over the cap' }),
          finding({ tableDefId: 99, message: 'Secret' }),
        ],
      }),
    );

    expect(issues.items).toHaveLength(1);
    const [item] = issues.items;
    expect(item).toMatchObject({ kind: 'rule', count: 2, unit: 'rows', sheetKey: 'A' });
    expect(item?.entries.map((entry) => entry.where)).toEqual(['Row R1', 'Row R2']);
    expect(item?.entries[1]?.text).toBe('Fuel 9 is over the cap');
    expect(item?.details[0]).toContain('inspector.issues.ruleCode');
    expect(JSON.stringify(issues)).not.toContain('Secret');
  });

  it('живі обов’язкові комірки змонтованої таблиці замінюють застарілі ECR-CELL-0422 цієї таблиці', () => {
    const live: NeedsInputTable = {
      tableInstanceId: A.tableInstanceId,
      tableDefId: 1,
      periodKey: Period,
      order: 1,
      labelOffset: 0,
      cells: [
        { rowKey: 'R3', columnCode: 'FUEL', level: 'block', source: 'template', methodologies: [], rowIndex: 2, columnIndex: 1 },
        { rowKey: 'R4', columnCode: 'FUEL', level: 'warn', source: 'calcIssue', methodologies: [], rowIndex: 3, columnIndex: 1 },
      ],
    };
    const issues = buildDocumentIssues(
      sources({
        needsInput: [live],
        messages: [
          finding({ ruleCode: 'ECR-CELL-0422', rowKey: 'R1', columnCode: 'FUEL', message: 'FUEL is required' }),
          finding({ ruleCode: 'ECR-CELL-0422', tableDefId: 2, rowKey: 'R1', columnCode: 'FUEL', message: 'FUEL is required' }),
        ],
      }),
    );

    const required = issues.items.filter((item) => item.kind === 'required');
    expect(required).toHaveLength(2);
    // Таблиця A — жива модель (R3), а не застаріле R1; рядок «calcIssue» — не тут.
    expect(required.find((item) => item.sheetKey === 'A')).toMatchObject({ count: 1 });
    expect(required.find((item) => item.sheetKey === 'A')?.problem).toContain('inspector.issues.required.problem');
    expect(required.find((item) => item.sheetKey === 'A')?.entries[0]?.target).toMatchObject({ rowKey: 'R3', columnCode: 'FUEL' });
    // Таблиця B не змонтована — зауваження перевірки.
    expect(required.find((item) => item.sheetKey === 'B')?.count).toBe(1);
  });

  it('правлена після перевірки комірка — «перевіряється знову», у лічильник не йде', () => {
    const issues = buildDocumentIssues(
      sources({
        messages: [finding({ rowKey: 'R1' }), finding({ rowKey: 'R2' })],
        edited: new Set([editedCellKey(1, 'R1', 'C1'), editedCellKey(1, 'R1', null)]),
      }),
    );

    const [item] = issues.items;
    expect(item?.count).toBe(1);
    expect(item?.entries.map((entry) => entry.pending)).toEqual([true, false]);
    expect(issueTotals(issues, 'A').document).toBe(1);
  });

  it('FORMULA-ERROR перевірки не дублює проблеми розрахунку; шапка й джерело — рівня документа', () => {
    const source: SourceIssue = {
      kind: 'SourceMonthNotApproved',
      monthNumber: 6,
      sourcePeriodKey: Period,
      sourceDocumentId: 42,
      sourceDocumentKey: 'HSE400-2026',
      sourceProjectCode: 'P1',
      sourceApprovedAt: null,
      approvedAt: null,
    };
    const issues = buildDocumentIssues(
      sources({
        messages: [
          finding({ ruleCode: 'FORMULA-ERROR' }),
          finding({ ruleCode: 'ECR-HDR-0422', tableDefId: 0, rowKey: null, columnCode: 'OWNER', message: 'Owner is required' }),
        ],
        calc: [{ periodKey: Period, rows: rows({ sourceIssues: [source] }) }],
      }),
    );

    expect(issues.items.map((item) => item.kind).sort()).toEqual(['header', 'source']);
    const sourceItem = issues.items.find((item) => item.kind === 'source');
    expect(sourceItem).toMatchObject({ sheetKey: null, target: { type: 'source', documentId: 42, periodKey: Period } });
    // Рівень документа рахується і для аркуша.
    expect(issueTotals(issues, 'B').sheet).toBe(issueTotals(issues, 'B').document);
  });

  it('рядки «inactive» — не проблема; рядок з утраченим посиланням — пункт з причиною', () => {
    const attention: TableAttention = {
      tableInstanceId: A.tableInstanceId,
      tableDefId: 1,
      periodKey: Period,
      rows: [{ key: '10:R7', tableInstanceId: A.tableInstanceId, periodKey: Period, rowKey: 'R7', rowLabel: 'Sea Water Intake', reason: 'The fuel record was deleted' }],
      lockedMonths: null,
    };
    const issues = buildDocumentIssues(
      sources({
        attention: [attention],
        calc: [
          {
            periodKey: Period,
            rows: rows({ issues: [{ tableCode: 'T1', sheetCopyId: null, rowNumber: 1, rowKey: 'R1', kind: 'RowInactive', methodologyCode: 'M', detectedAt: '' }] }),
          },
        ],
      }),
    );

    expect(issues.items).toHaveLength(1);
    expect(issues.items[0]).toMatchObject({ kind: 'link', why: 'The fuel record was deleted', focusKeys: ['10:R7'] });
  });

  it('однакова причина двох місяців документа «рік» — один пункт із місяцями', () => {
    const month = (periodKey: number): MonthUnmatchedRows => ({
      periodKey,
      rows: rows({ formulaErrors: [hse400Error('R1', 1)], formulaErrorTotal: 1 }),
    });
    const issues = buildDocumentIssues(sources({ yearLayout: true, calc: [month(202605), month(202606)] }));

    expect(issues.items).toHaveLength(1);
    expect(issues.items[0]).toMatchObject({ count: 2, calcMonths: [202605, 202606] });
    expect(issues.items[0]?.entries).toHaveLength(2);
  });
});
