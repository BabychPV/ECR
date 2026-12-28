import { describe, expect, it } from 'vitest';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import type { CalculationIssue, FormulaErrorIssue, SourceIssue } from '@/features/calculationIssues/api';
import type { TableAttention } from '@/features/grid/rowAttentionStore';
import type { MonthUnmatchedRows, UnmatchedRows } from '../../useUnmatchedRows';
import { GateKeys, gateOf } from '../documentIssueGates';
import { buildDocumentIssues, type IssueNames, type IssueSources } from '../documentIssuesModel';

/**
 * ✎ P-1204-ISSUES-FINAL (issues-dedup-gates, аудит 04.12 знахідки 5 і 8): одна причина — один елемент; ворота документа — свій
 * вид, ціль і «чому»; лічильник = «Show N places»; поки йде перерахунок — без застарілої помилки з ручним «Перерахувати».
 */
function table(sheetCode: string, sheetOrdinal: number, tableDefId: number): DocumentTableDto {
  return {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode,
    sheetCopyId: null,
    sheetDefId: sheetOrdinal + 1,
    sheetNameL10n: { values: { en: `Sheet ${sheetCode}` } },
    sheetOrdinal,
    tableCode: `T${String(tableDefId)}`,
    tableDefId,
    tableInstanceId: tableDefId * 10,
    tableNameL10n: { values: { en: `Table ${String(tableDefId)}` } },
    tableOrdinal: 0,
  } as DocumentTableDto;
}

const A = table('A', 0, 1);
const B = table('B', 1, 2);
const Period = 202612;

const names: IssueNames = { rowName: (_i, rowKey) => `row ${rowKey}`, columnName: (_i, code) => `Col ${code}` };

function sources(partial: Partial<IssueSources>): IssueSources {
  return { tables: [A, B], periodKey: Period, yearLayout: false, messages: [], calc: [], needsInput: [], attention: [], edited: new Set(), names, ...partial };
}

function rows(partial: Partial<UnmatchedRows>): UnmatchedRows {
  return { issues: [], hints: [], formulaErrors: [], finishedAt: null, sourceIssues: [], ...partial };
}

const gate = (key: string | null, partial: Partial<ValidationFindingDto> = {}): ValidationFindingDto =>
  ({
    severity: 'Error',
    ruleCode: 'ECR-SUB-4221',
    message: `Server text for ${key ?? 'hidden'}`,
    tableDefId: 0,
    rowKey: null,
    columnCode: null,
    blocksSave: false,
    ...(key === null ? {} : { messageKey: key }),
    ...partial,
  }) as ValidationFindingDto;

function formulaError(rowKey: string, column: string, dependentCount = 0): FormulaErrorIssue {
  return {
    tableCode: 'T2',
    sheetCopyId: null,
    rowKey,
    rowNumber: 1,
    columnCode: column,
    columnHeaderL10n: null,
    kind: 'Error',
    errorCode: '#N/A',
    dependentCount,
    formula: 'ECW_EC_gsec_XXX_type3',
    inputs: [],
    since: '2026-12-01T00:00:00Z',
    source: null,
  } as unknown as FormulaErrorIssue;
}

const stepError = (rowKey: string): CalculationIssue =>
  ({ tableCode: 'T2', sheetCopyId: null, rowNumber: 1, rowKey, kind: 'StepError', methodologyCode: 'M1', detectedAt: '', step: 'S1', stepErrorCode: '#N/A', stepErrorCount: 1 }) as unknown as CalculationIssue;

const month = (partial: Partial<UnmatchedRows>, periodKey = Period): MonthUnmatchedRows => ({ periodKey, rows: rows(partial) });

const notApprovedSource: SourceIssue = {
  kind: 'SourceMonthNotApproved',
  monthNumber: 12,
  sourcePeriodKey: Period,
  sourceDocumentId: 42,
  sourceDocumentKey: 'HSE400-2026',
  sourceProjectCode: 'P1',
  sourceApprovedAt: null,
  approvedAt: null,
};

describe('AC-0: ворота документа — свій вид, ціль і «чому»', () => {
  it('gateOf: вид за messageKey; без ключа — старе «приховане»; не-ворота — null', () => {
    expect(gateOf(gate(GateKeys.sourceMonth))).toBe('sourceMonth');
    expect(gateOf(gate(GateKeys.sourceProject))).toBe('sourceProject');
    expect(gateOf(gate(GateKeys.cascadePending))).toBe('recalcPending');
    expect(gateOf(gate(GateKeys.ownRecalculation))).toBe('recalcPending');
    expect(gateOf(gate(GateKeys.projectRecalculation))).toBe('recalcPending');
    expect(gateOf(gate(GateKeys.registryRecalculation))).toBe('recalcPending');
    expect(gateOf(gate(GateKeys.publishWaiting))).toBe('recalcPending');
    expect(gateOf(gate(GateKeys.orphans))).toBe('orphans');
    expect(gateOf(gate(GateKeys.hidden))).toBe('hidden');
    expect(gateOf(gate(null))).toBe('hidden');
    expect(gateOf(gate('err.ECR-SUB-4221.futureGate'))).toBe('other');
    expect(gateOf(gate(GateKeys.sourceMonth, { tableDefId: 1 }))).toBeNull();
  });

  it('a recalculation that cannot be queued does not pass by itself: it is an item with the text of the server', () => {
    for (const key of [
      'publishFailing', 'publishFailingNoRight', 'publishSourceFailing', 'publishSourceFailingHidden', 'publishNotPrepared',
      'publishFailingHidden', 'publishSourceFailingMonthsHidden',
      'queueFailing', 'queueSourceFailing', 'openedMonthFailing', 'openedMonthFailingNoRight', 'openedMonthFailingHidden',
    ]) {
      const messageKey = `err.ECR-SUB-4221.${key}`;
      const { items, calcState } = buildDocumentIssues(sources({ messages: [gate(messageKey)] }));

      expect(calcState).not.toBe('pending');
      expect(items).toHaveLength(1);
      expect(items[0]).toMatchObject({ severity: 'error', problem: `Server text for ${messageKey}` });
    }
  });

  it('місяць джерела не затверджено (без живого пункту): не «Document header» — вид «source», ціль HSE400, своє «чому»', () => {
    const [item, ...rest] = buildDocumentIssues(sources({ messages: [gate(GateKeys.sourceMonth, { periodKey: Period })] })).items;

    expect(rest).toHaveLength(0);
    expect(item).toMatchObject({
      kind: 'source',
      sheetKey: null,
      targetLabel: 'openSource',
      target: { type: 'sourceDocument', periodKey: Period, templateCode: null },
      problem: 'Server text for err.ECR-SUB-4221.sourceMonthNotApproved',
    });
    expect(item?.why).toContain('inspector.issues.why.gateSourceMonth');
    expect(item?.why).not.toContain('inspector.issues.why.hidden');
  });

  it('source month of a document the reader may not open: the server text, nothing to open, one item with the live cause', () => {
    const [item, ...rest] = buildDocumentIssues(sources({ messages: [gate(GateKeys.sourceMonthHidden, { periodKey: Period })] })).items;

    expect(gateOf(gate(GateKeys.sourceMonthHidden))).toBe('sourceMonthHidden');
    expect(rest).toHaveLength(0);
    expect(item).toMatchObject({
      kind: 'source',
      targetLabel: 'goTo',
      target: null,
      problem: 'Server text for err.ECR-SUB-4221.sourceMonthNotApprovedHidden',
    });
    expect(item?.why).toContain('inspector.issues.why.blocksSubmit');
  });

  it('проєкт без документа-джерела — вид «source», ціль HSE400, своє «чому»', () => {
    const [item] = buildDocumentIssues(sources({ messages: [gate(GateKeys.sourceProject)] })).items;

    expect(item).toMatchObject({ kind: 'source', targetLabel: 'openSource', target: { type: 'sourceDocument', periodKey: Period, templateCode: null } });
    expect(item?.why).toContain('inspector.issues.why.gateSourceProject');
  });

  /**
   * The month was calculated from source data that has changed since: the way out is "Recalculate", not a place to go to. The gate
   * of the saved check and the live cause are one item, not two.
   */
  it('outdated source data: "Recalculate"; the live cause absorbs the gate of the same month', () => {
    const stored = gate(GateKeys.sourceOutdated);
    expect(gateOf(stored)).toBe('sourceOutdated');

    const [byGate] = buildDocumentIssues(sources({ messages: [stored] })).items;
    expect(byGate).toMatchObject({ kind: 'source', severity: 'error', target: null, targetLabel: 'recalculate' });
    expect(byGate?.why).toContain('inspector.issues.calc.sourceOutdated.why');

    const live = month({ sourceIssues: [{ ...notApprovedSource, kind: 'SourceChangedAfterCalculation' }] });
    const { items } = buildDocumentIssues(sources({ messages: [stored], calc: [live] }));
    expect(items).toHaveLength(1);
    expect(items[0]).toMatchObject({
      causeKind: 'sourceOutdated', severity: 'error', target: null, targetLabel: 'recalculate', secondary: { type: 'source', documentId: 42 },
    });
    expect(items[0]?.problem).toContain('inspector.issues.calc.sourceOutdated.problem');
  });

  /** Closed after the end of the project window: "Recalculate" would be refused, so it is not offered, and nothing is blocked. */
  it('outdated source data in a closed month: a warning with its own way out, no "Recalculate"', () => {
    const live = month({ sourceIssues: [{ ...notApprovedSource, kind: 'SourceChangedInClosedMonth' }] });
    const [item] = buildDocumentIssues(sources({ calc: [live] })).items;

    expect(item).toMatchObject({ causeKind: 'sourceOutdatedClosed', severity: 'warning', targetLabel: 'openSource' });
    expect(item?.why).toContain('inspector.issues.calc.sourceOutdatedClosed.why');
  });

  /** One sheet is approved, the month is not: the item names the sheet to reopen, and the same month without it keeps the text of the month. */
  it('a source changed under an approved sheet of an open month: the text names the sheet, not the month', () => {
    const changed = { ...notApprovedSource, kind: 'SourceChangedAfterApproval', sourceChangedAt: '2026-12-05T11:00:00Z' };
    const [bySheet] = buildDocumentIssues(sources({ calc: [month({ sourceIssues: [{ ...changed, approvedSheets: [A.sheetNameL10n, B.sheetNameL10n] }] })] })).noted ?? [];
    expect(bySheet?.problem).toContain('inspector.issues.calc.sourceChangedSheet.problem');
    expect(bySheet?.problem).toContain('sheets=Sheet A, Sheet B');
    expect(bySheet?.why).toContain('inspector.issues.calc.sourceChangedSheet.why');

    const [byMonth] = buildDocumentIssues(sources({ calc: [month({ sourceIssues: [changed] })] })).noted ?? [];
    expect(byMonth?.problem).toContain('inspector.issues.calc.sourceChangedData.problem');
    expect(byMonth?.why).toContain('inspector.issues.calc.sourceChanged.why');
  });

  it('сироти без живих рядків сіток — вид «link» зі своїм «чому»; «приховане» лишається «приховане» (не шапка)', () => {
    const { items } = buildDocumentIssues(sources({ messages: [gate(GateKeys.orphans), gate(null)] }));

    const orphans = items.find((item) => item.id === 'gate:orphans');
    expect(orphans).toMatchObject({ kind: 'link', sheetKey: null });
    expect(orphans?.why).toContain('inspector.issues.why.gateOrphans');
    const hidden = items.find((item) => item.kind === 'gate');
    expect(hidden?.why).toContain('inspector.issues.why.hidden');
    expect(items.some((item) => item.kind === 'header')).toBe(false);
  });

  it('невідомий ключ воріт — вид «gate» з текстом сервера, без вигаданої причини', () => {
    const [item] = buildDocumentIssues(sources({ messages: [gate('err.ECR-SUB-4221.futureGate')] })).items;

    expect(item).toMatchObject({ kind: 'gate', problem: 'Server text for err.ECR-SUB-4221.futureGate' });
    expect(item?.why).toContain('inspector.issues.why.blocksSubmit');
  });

  it('a recalculation that is not queued yet is a state; one that waits too long is a warning that does not block', () => {
    const waiting = buildDocumentIssues(sources({ messages: [gate(GateKeys.notQueued)] }));
    expect(waiting.items).toHaveLength(0);
    expect(waiting.calcState).toBe('pending');

    const [item] = buildDocumentIssues(sources({ messages: [gate(GateKeys.overdue, { severity: 'Warning' })] })).items;
    expect(item).toMatchObject({ kind: 'gate', severity: 'warning' });
    expect(item?.why).toContain('inspector.issues.why.gateOverdue');
  });

  it('«іде перерахунок» — не пункт, а стан pending', () => {
    const issues = buildDocumentIssues(sources({ messages: [gate(GateKeys.ownRecalculation), gate(GateKeys.cascadePending)] }));

    expect(issues.items).toHaveLength(0);
    expect(issues.calcState).toBe('pending');
  });
});

describe('AC-1: ворота відкидаються, коли є живий пункт тієї самої причини', () => {
  it('місяць джерела не затверджено + живий пункт джерела того ж місяця — ОДИН пункт (джерело)', () => {
    const issues = buildDocumentIssues(
      sources({
        messages: [gate(GateKeys.sourceMonth, { periodKey: Period })],
        calc: [month({ sourceIssues: [notApprovedSource] })],
      }),
    );

    expect(issues.items).toHaveLength(1);
    expect(issues.items[0]).toMatchObject({ kind: 'source', causeKind: 'sourceNotApproved' });
  });

  it('живий пункт ІНШОГО місяця ворота не відкидає', () => {
    const issues = buildDocumentIssues(
      sources({
        yearLayout: true,
        messages: [gate(GateKeys.sourceMonth, { periodKey: 202611 })],
        calc: [month({ sourceIssues: [notApprovedSource] }, Period)],
      }),
    );

    expect(issues.items.map((item) => item.id).sort()).toEqual(['calc:doc|source:sourceNotApproved:42', 'gate:sourceMonth']);
  });

  it('сироти + живий пункт «рядок з утраченим посиланням» — ОДИН пункт (link)', () => {
    const attention: TableAttention = {
      tableInstanceId: A.tableInstanceId,
      tableDefId: 1,
      periodKey: Period,
      rows: [{ key: '10:R7', tableInstanceId: A.tableInstanceId, periodKey: Period, rowKey: 'R7', rowLabel: 'Sea Water', reason: 'The fuel record was deleted' }],
      lockedMonths: null,
    };
    const issues = buildDocumentIssues(sources({ messages: [gate(GateKeys.orphans)], attention: [attention] }));

    expect(issues.items).toHaveLength(1);
    expect(issues.items[0]).toMatchObject({ kind: 'link', id: `link:${String(A.tableInstanceId)}` });
  });
});

describe('AC-2: StepError поглинається формульною причиною того ж рядка й місяця (doc 96 202612, LTD-A36)', () => {
  const others = Array.from({ length: 23 }, (_, i) => formulaError(`R${String(i + 1)}`, 'CO2'));

  it('рядок LTD-A36: помилка формули #N/A + крок, що впав, — ОДИН елемент (формула); решта 23 рядки — ті самі комірки', () => {
    const issues = buildDocumentIssues(
      sources({ calc: [month({ formulaErrors: [formulaError('LTD-A36', 'CO2'), ...others], issues: [stepError('LTD-A36')] })] }),
    );

    expect(issues.items.map((item) => item.causeKind)).toEqual(['formula']);
    expect(issues.items[0]).toMatchObject({ count: 24 });
    expect(issues.items[0]?.entries).toHaveLength(24);
  });

  it('рядок, де власної помилки формули немає, зі StepError лишається окремим пунктом', () => {
    const issues = buildDocumentIssues(
      sources({ calc: [month({ formulaErrors: [formulaError('R1', 'CO2')], issues: [stepError('LTD-A36')] })] }),
    );

    expect(issues.items.map((item) => item.causeKind).sort()).toEqual(['formula', 'stepError']);
  });

  it('помилка формули ІНШОГО місяця рядок не поглинає (поглинання — у межах місяця)', () => {
    const issues = buildDocumentIssues(
      sources({
        yearLayout: true,
        calc: [month({ formulaErrors: [formulaError('LTD-A36', 'CO2')] }, 202611), month({ issues: [stepError('LTD-A36')] }, Period)],
      }),
    );

    expect(issues.items.map((item) => item.causeKind).sort()).toEqual(['formula', 'stepError']);
  });
});

describe('AC-3: лічильник = кількість у «Show N places»; залежні — окремо', () => {
  it('2 комірки з помилкою й по 3 залежні кожна: count 2 = entries, dependent 6 (раніше «8»)', () => {
    const issues = buildDocumentIssues(
      sources({ calc: [month({ formulaErrors: [formulaError('R1', 'CO2', 3), formulaError('R2', 'CO2', 3)] })] }),
    );

    const [item] = issues.items;
    expect(item).toMatchObject({ causeKind: 'formula', count: 2, dependent: 6 });
    expect(item?.entries).toHaveLength(2);
    expect(item?.count).toBe(item?.entries.length);
  });

  it('без залежних — dependent 0, лічильник як було', () => {
    const [item] = buildDocumentIssues(sources({ calc: [month({ formulaErrors: [formulaError('R1', 'CO2')] })] })).items;

    expect(item).toMatchObject({ count: 1, dependent: 0 });
  });
});

describe('AC-4: поки йде перерахунок — без «результати застаріли» з ручним Recalculate', () => {
  const stale = {
    severity: 'Error',
    ruleCode: 'ECR-SUB-4221',
    message: 'methodology results are stale',
    tableDefId: 1,
    rowKey: null,
    columnCode: null,
    blocksSave: false,
    messageKey: GateKeys.staleResults,
  } as ValidationFindingDto;

  it('calcState pending — пункту «застаріло» немає; stale/без стану — «Recalculate» як було', () => {
    expect(buildDocumentIssues(sources({ messages: [stale], calcState: 'pending' })).items).toHaveLength(0);

    for (const calcState of ['stale', null] as const) {
      const [item] = buildDocumentIssues(sources({ messages: [stale], calcState })).items;
      expect(item).toMatchObject({ targetLabel: 'recalculate' });
    }
  });

  it('іншу знахідку аркуша pending не ховає', () => {
    const cap = { ...stale, ruleCode: 'CAP', rowKey: 'R1', columnCode: 'C1', messageKey: null } as ValidationFindingDto;

    expect(buildDocumentIssues(sources({ messages: [stale, cap], calcState: 'pending' })).items).toHaveLength(1);
  });
});
