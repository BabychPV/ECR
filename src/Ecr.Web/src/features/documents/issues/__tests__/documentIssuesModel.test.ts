import { describe, expect, it } from 'vitest';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import type { FormulaErrorIssue, SourceIssue } from '@/features/calculationIssues/api';
import type { NeedsInputTable } from '@/features/grid/needsInputState';
import { attentionRowCount, type TableAttention } from '@/features/grid/rowAttentionStore';
import type { MonthUnmatchedRows, UnmatchedRows } from '../../useUnmatchedRows';
import { buildDocumentIssues, editedCellKey, issueOnSheet, issueTotals, type IssueNames, type IssueSources } from '../documentIssuesModel';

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
    formula: "DOCVALUE('SRC_COMPOSITION', 'X')",
    sourceTemplateCode: 'SRC_COMPOSITION',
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
  it('F12: "and 37 more numbers are not listed" counts as 37, as in the document list', () => {
    const { items } = buildDocumentIssues(
      sources({
        messages: [
          finding({ ruleCode: 'UNIT-LIMIT' }),
          finding({ ruleCode: 'UNIT-LIMIT', rowKey: null, columnCode: null, messageKey: 'validation.unit.more', numbers: 37 }),
        ],
      }),
    );

    expect(items.map((item) => item.count).sort((a, b) => a - b)).toEqual([1, 37]);
    expect(issueTotals(buildDocumentIssues(sources({ messages: [finding({ rowKey: null, columnCode: null, numbers: 37 })] })), null).documentErrors).toBe(37);
  });

  it('fx-approved-month-mark: numbers of an approved month that would be others today — one WARNING, counted by cells, apart from errors', () => {
    const mark = (rowKey: string, rowNumber: number): FormulaErrorIssue => ({
      ...hse400Error(rowKey, rowNumber),
      kind: 'Blocked',
      errorCode: '#APPROVED',
      sourceTemplateCode: null,
      source: { tableCode: 'T2', rowKey: 'R1', columnCode: 'M05', periodKey: 202605 },
    });
    const waiting: FormulaErrorIssue = { ...mark('R3', 3), errorCode: '#DIV/0', dependentCount: 1 };
    const issues = buildDocumentIssues(
      sources({ calc: [{ periodKey: Period, rows: rows({ formulaErrors: [mark('R1', 1), mark('R2', 2), waiting], formulaErrorTotal: 3 }) }] }),
    );

    expect(issues.items.map((item) => [item.causeKind, item.severity, item.count, item.entries.length, item.atLeast])).toEqual([
      ['blocked', 'error', 1, 1, false],
      ['approvedNumber', 'warning', 2, 2, false],
    ]);
    const item = issues.items[1]!;
    expect(item.problem).toContain('inspector.issues.calc.approvedNumber.problem');
    expect(item.why).toContain('inspector.issues.calc.approvedNumber.why');
    // The code of the mark is no error code.
    expect(item.details.join()).not.toContain('errorCode');
    expect(item.technical[0]?.rows.formulaErrors.map((error) => error.errorCode)).toEqual(['#APPROVED', '#APPROVED']);
  });

  it('a number all months share — a warning of its own', () => {
    const shared: FormulaErrorIssue = { ...hse400Error('R1', 1), kind: 'Blocked', errorCode: '#YEARAPPROVED', sourceTemplateCode: null };
    const issues = buildDocumentIssues(
      sources({ calc: [{ periodKey: Period, rows: rows({ formulaErrors: [shared], formulaErrorTotal: 1 }) }] }),
    );

    expect(issues.items.map((item) => [item.causeKind, item.severity, item.count])).toEqual([['yearNumber', 'warning', 1]]);
    expect(issues.items[0]!.why).toContain('inspector.issues.calc.yearNumber.why');
  });

  it('a number all months share names no month: the first one is only where it is stored', () => {
    const shared: FormulaErrorIssue = { ...hse400Error('R1', 1), kind: 'Blocked', errorCode: '#YEARAPPROVED', sourceTemplateCode: null };
    const issues = buildDocumentIssues(
      sources({ yearLayout: true, calc: [{ periodKey: Period, rows: rows({ formulaErrors: [shared], formulaErrorTotal: 1 }) }] }),
    );

    expect(issues.items[0]!.periods).toEqual([]);
  });

  it('numbers an approved month never had — a warning of their own, not "approved numbers" and not an error', () => {
    const empty: FormulaErrorIssue = { ...hse400Error('R1', 1), kind: 'Blocked', errorCode: '#NOTCALCULATED', sourceTemplateCode: null };
    const issues = buildDocumentIssues(
      sources({ calc: [{ periodKey: Period, rows: rows({ formulaErrors: [empty], formulaErrorTotal: 1 }) }] }),
    );

    expect(issues.items.map((item) => [item.causeKind, item.severity, item.count])).toEqual([['notCalculated', 'warning', 1]]);
    expect(issues.items[0]!.why).toContain('inspector.issues.calc.notCalculated.why');
  });

  it('стенд doc 3 (червень): 56 комірок без складу HSE400 — ОДИН пункт «56 …» з «Open HSE400», навіть без перевірки', () => {
    const errors = Array.from({ length: 56 }, (_, i) => hse400Error(`R${String(i + 1)}`, i + 1));
    const month: MonthUnmatchedRows = { periodKey: Period, rows: rows({ formulaErrors: errors, formulaErrorTotal: 56 }) };
    const issues = buildDocumentIssues(sources({ messages: null, calc: [month] }));

    expect(issues.checked).toBe(false);
    expect(issues.items).toHaveLength(1);
    const [item] = issues.items;
    expect(item).toMatchObject({ kind: 'calc', sheetKey: 'B', count: 56, targetLabel: 'openSource', severity: 'error' });
    expect(item?.problem).toContain('inspector.issues.calc.hse400.problem');
    expect(item?.why).not.toBeNull();
    expect(item?.target).toEqual({ type: 'sourceDocument', periodKey: Period, templateCode: 'SRC_COMPOSITION' });
    // ✎ docvalue-missing-message (2): людський рядок причини, код помилки — другим (технічним) рядком.
    expect(item?.details[0]).toContain('grid.calcError.cause.notAvailable');
    expect(item?.details[1]).toContain('inspector.issues.errorCode (code=#N/A)');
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

  /** ✎ land-gas-silent-zero: попередження (не помилка) з рядками; без доступу до джерела перехід — до рядка. */
  it.each([
    [42, { type: 'source', documentId: 42, periodKey: Period }],
    [null, { type: 'cell', tableInstanceId: A.tableInstanceId, rowKey: 'R7', columnCode: null }],
  ])('місяць HSE400 без складу (джерело %s) — попередження з рядком', (documentId, target) => {
    const source: SourceIssue = {
      kind: 'SourceMonthEmpty',
      monthNumber: 6,
      sourcePeriodKey: Period,
      sourceDocumentId: documentId,
      sourceDocumentKey: documentId === null ? null : 'HSE400-2026',
      sourceProjectCode: documentId === null ? null : 'P1',
      sourceApprovedAt: null,
      approvedAt: null,
      rows: [{ tableCode: 'T1', sheetCopyId: null, rowKey: 'R7' }],
    };
    const issues = buildDocumentIssues(sources({ calc: [{ periodKey: Period, rows: rows({ sourceIssues: [source] }) }] }));

    expect(issues.items).toHaveLength(1);
    expect(issues.items[0]).toMatchObject({ kind: 'source', causeKind: 'sourceEmptyMonth', severity: 'warning', target });
    expect(issues.items[0]?.problem).toContain('inspector.issues.calc.sourceEmptyMonth.problem');
    expect(issues.items[0]?.why).toContain('inspector.issues.calc.sourceEmptyMonth.why');
    expect(issues.items[0]?.entries.map((entry) => entry.target)).toEqual([
      { type: 'cell', tableInstanceId: A.tableInstanceId, rowKey: 'R7', columnCode: null },
    ]);
  });

  /** ✎ fx-source-stream-ambiguous-text. Мутації: вид у `sourceKindOf` або перехід «спершу джерело» — червоне. */
  it('неоднозначна умова таблиці — свій текст, попередження, перехід до рядка формули навіть з доступом до джерела', () => {
    const source: SourceIssue = {
      kind: 'SourceStreamAmbiguous',
      monthNumber: 6,
      sourcePeriodKey: Period,
      sourceDocumentId: 42,
      sourceDocumentKey: 'HSE400-2026',
      sourceProjectCode: 'P1',
      sourceApprovedAt: null,
      approvedAt: null,
      rows: [{ tableCode: 'T1', sheetCopyId: null, rowKey: 'R7' }],
    };
    const issues = buildDocumentIssues(sources({ calc: [{ periodKey: Period, rows: rows({ sourceIssues: [source] }) }] }));

    expect(issues.items).toHaveLength(1);
    expect(issues.items[0]).toMatchObject({
      kind: 'source',
      causeKind: 'sourceAmbiguous',
      severity: 'warning',
      targetLabel: 'goTo',
      target: { type: 'cell', tableInstanceId: A.tableInstanceId, rowKey: 'R7', columnCode: null },
    });
    expect(issues.items[0]?.problem).toContain('inspector.issues.calc.sourceAmbiguous.problem');
    expect(issues.items[0]?.why).toContain('inspector.issues.calc.sourceAmbiguous.why');
  });

  /** ✎ integ-issues-source-this-sheet AC-1..AC-3: проблема джерела з відомими рядками — лише на аркушах цих рядків. */
  it('проблема джерела: «This sheet» лише на аркушах її рядків, без відомих аркушів — на всіх; «Whole document» без змін', () => {
    const source = (rowsOf: { tableCode: string; sheetCopyId: number | null; rowKey: string }[]): SourceIssue => ({
      kind: 'SourceMonthEmpty',
      monthNumber: 6,
      sourcePeriodKey: Period,
      sourceDocumentId: 42,
      sourceDocumentKey: 'HSE400-2026',
      sourceProjectCode: 'P1',
      sourceApprovedAt: null,
      approvedAt: null,
      rows: rowsOf,
    });
    const known = buildDocumentIssues(
      sources({ calc: [{ periodKey: Period, rows: rows({ sourceIssues: [source([{ tableCode: 'T1', sheetCopyId: null, rowKey: 'R7' }])] }) }] }),
    );
    const [item] = known.items;
    expect(item?.sheetKey).toBeNull();
    expect(item?.sheetKeys).toEqual(['A']);
    expect(issueOnSheet(item!, 'A')).toBe(true);
    expect(issueOnSheet(item!, 'B')).toBe(false);
    // Лічильник «N on this sheet» = перелік «This sheet»; документ — без змін.
    expect(issueTotals(known, 'A')).toMatchObject({ sheet: 1, document: 1 });
    expect(issueTotals(known, 'B')).toMatchObject({ sheet: 0, document: 1 });

    const unknown = buildDocumentIssues(sources({ calc: [{ periodKey: Period, rows: rows({ sourceIssues: [source([])] }) }] }));
    expect(unknown.items[0]?.sheetKeys).toEqual([]);
    expect(issueTotals(unknown, 'A').sheet).toBe(1);
    expect(issueTotals(unknown, 'B').sheet).toBe(1);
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

  it('a long table: rows with a lost reference that are only counted are in the number, and it is said that the first ones are listed', () => {
    const row = (rowKey: string): TableAttention['rows'][number] => ({ key: `10:${rowKey}`, tableInstanceId: A.tableInstanceId, periodKey: Period, rowKey, rowLabel: rowKey, reason: 'gone' });
    const attention: TableAttention = { tableInstanceId: A.tableInstanceId, periodKey: Period, rows: [row('R1'), row('R2')], lostTotal: 300, lockedMonths: null };
    const [item] = buildDocumentIssues(sources({ attention: [attention] })).items;

    expect(item).toMatchObject({ kind: 'link', count: 300 });
    expect(item?.entries).toHaveLength(2);
    expect(item?.details).toEqual(['⟦inspector.issues.link.firstListed (listed=2, count=300)⟧']);
    expect(attentionRowCount([attention], Period)).toBe(300);
  });

  it('a long table whose lost references could not be read says so, also when no loaded row has one', () => {
    const attention: TableAttention = { tableInstanceId: A.tableInstanceId, periodKey: Period, rows: [], lostTotal: 0, lostUnread: true, lockedMonths: null };
    const issues = buildDocumentIssues(sources({ attention: [attention] }));

    expect(issues.items).toHaveLength(1);
    expect(issues.items[0]).toMatchObject({ severity: 'warning', count: 1, target: null, problem: '⟦inspector.issues.link.unread⟧', why: '⟦inspector.issues.link.unreadWhy⟧' });
    expect(issueTotals(issues, 'A')).toMatchObject({ sheet: 1 });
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

  it('живий прохід 28.11: рядок із порожньою обов’язковою коміркою — ОДИН пункт; «правило не підійшло» цього рядка не рахується окремо', () => {
    const live: NeedsInputTable = {
      tableInstanceId: A.tableInstanceId,
      tableDefId: 1,
      periodKey: Period,
      order: 1,
      labelOffset: 0,
      cells: [{ rowKey: 'R1', columnCode: 'STATUS', level: 'block', source: 'template', methodologies: [], rowIndex: 0, columnIndex: 1 }],
    };
    const unmatched = (rowKey: string, rowNumber: number) => ({
      tableCode: 'T1', sheetCopyId: null, rowNumber, rowKey, kind: 'NoMatchingRule', methodologyCode: 'M', detectedAt: '',
    });
    const issues = buildDocumentIssues(
      sources({ needsInput: [live], calc: [{ periodKey: Period, rows: rows({ issues: [unmatched('R1', 1), unmatched('R9', 9)] }) }] }),
    );

    const required = issues.items.filter((item) => item.kind === 'required');
    const calc = issues.items.filter((item) => item.kind === 'calc');
    expect(required).toHaveLength(1);
    // Рядок R1 — наслідок порожньої обов'язкової комірки: лише R9 лишився пунктом розрахунку.
    expect(calc).toHaveLength(1);
    expect(calc[0]?.count).toBe(1);
    expect(calc[0]?.entries.map((entry) => entry.target)).toEqual([expect.objectContaining({ rowKey: 'R9' })]);
    // Пункт обов'язкового значення каже, що рядок без нього не розраховується.
    expect(required[0]?.why).toContain('inspector.issues.required.notCalculated');
    expect(issueTotals(issues, 'A').document).toBe(2);
  });

  it('✎ fx-doc-workflow-ux AC-3 (A-08): «правило не підійшло» називає допустимі коди з підказки таблиці; без підказки — загальний текст', () => {
    const unmatched = { tableCode: 'T1', sheetCopyId: null, rowNumber: 2, rowKey: 'R2', kind: 'NoMatchingRule', methodologyCode: 'M', detectedAt: '' };
    const hint = {
      tableCode: 'T1',
      sheetCopyId: null,
      columns: [{ code: 'KIND', nameL10n: { values: { en: 'Kind' } } }],
      methodologies: [],
      options: [['Gas'], ['Liquid'], ['']],
    };
    const withHint = buildDocumentIssues(
      sources({ calc: [{ periodKey: Period, rows: rows({ issues: [unmatched] as never, hints: [hint] as never }) }] }),
    );
    const why = withHint.items.find((item) => item.kind === 'calc')?.why ?? '';
    expect(why).toContain('inspector.issues.calc.unmatched.whyCodes');
    expect(why).toContain('codes=Gas, Liquid');

    const noHint = buildDocumentIssues(sources({ calc: [{ periodKey: Period, rows: rows({ issues: [unmatched] as never }) }] }));
    expect(noHint.items.find((item) => item.kind === 'calc')?.why).toContain('inspector.issues.calc.unmatched.why');
    expect(noHint.items.find((item) => item.kind === 'calc')?.why).not.toContain('whyCodes');
  });
  it('збережене зауваження входу методології — той самий заголовок колонки й те саме «чому», що й живий перелік', () => {
    const stored = buildDocumentIssues(
      sources({
        messages: [
          finding({ ruleCode: 'ECR-CALC-0437', severity: 'Warning', columnCode: 'Land_Status', columnHeader: 'Status', methodologies: ['ECW_C06_01'], message: 'Column "Status" is required for methodology ECW_C06_01.' }),
        ],
      }),
    );
    const live = buildDocumentIssues(
      sources({
        names: { ...names, columnName: () => 'Status' },
        needsInput: [
          {
            tableInstanceId: A.tableInstanceId,
            tableDefId: 1,
            periodKey: Period,
            order: 1,
            labelOffset: 0,
            cells: [{ rowKey: 'R1', columnCode: 'Land_Status', level: 'warn', source: 'methodology', methodologies: ['ECW_C06_01'], rowIndex: 0, columnIndex: 1 }],
          },
        ],
      }),
    );

    const [before] = stored.items;
    const [after] = live.items;
    expect(before?.kind).toBe('required');
    expect(before?.problem).toBe(after?.problem);
    expect(before?.problem).toContain('column=Status');
    expect(before?.why).toBe(after?.why);
    expect(before?.why).toContain('grid.needsInput.hintMethodologyWarn');
    expect(before?.unit).toBe(after?.unit);
    expect(before?.details).toEqual([]);
    expect(before?.entries[0]?.text).toBeNull();
  });
});
