import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, renderHook, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { testTheme } from '@/test/render';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import { buildDocumentIssues, issueTotals, type DocumentIssues, type IssueItem, type IssueNames, type IssueSources } from '../documentIssuesModel';
import { IssuesPanel } from '../IssuesPanel';
import { publishIssueRecalcAction, useIssueRecalcAction, type IssueRecalcAction } from '../issueRecalcAction';

/**
 * ✎ issue-recalc-action (P-1204-ISSUE-RECALC-ACTION, людина 04.12): у Issues зауваження аркуша «результати методологій
 * застаріли» (без комірки) мало «Go to», що нікуди не веде. Тепер — «Recalculate» (дія рядка дій сторінки); решта без
 * комірки не має мертвого «Go to»; із коміркою — «Go to» як було.
 */
const table = {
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

const StaleFinding = finding({
  ruleCode: 'ECR-SUB-4221',
  message: 'The sheet cannot be submitted: methodology results are stale — document inputs changed after the calculation run. Recalculate before submitting.',
  rowKey: null,
  columnCode: null,
});

function build(messages: ValidationFindingDto[]): DocumentIssues {
  const sources: IssueSources = {
    tables: [table],
    periodKey: 202606,
    yearLayout: false,
    messages,
    calc: [],
    needsInput: [],
    attention: [],
    edited: new Set(),
    names,
  };

  return buildDocumentIssues(sources);
}

function show(issues: DocumentIssues, recalc: IssueRecalcAction | null, activeSheet = 'A'): void {
  render(
    <MantineProvider theme={testTheme}>
      <IssuesPanel
        issues={issues}
        totals={issueTotals(issues, activeSheet)}
        activeSheet={activeSheet}
        activeSheetName={`Sheet ${activeSheet}`}
        onGo={() => undefined}
        onSplit={() => undefined}
        recalc={recalc}
        checkedPeriod="June 2026"
        checkedAt={null}
      />
    </MantineProvider>,
  );
}

const action = (partial: Partial<IssueRecalcAction> = {}): IssueRecalcAction => ({
  loading: false,
  running: false,
  blockedReason: null,
  run: vi.fn(),
  ...partial,
});

afterEach(() => {
  cleanup();
  publishIssueRecalcAction(null);
});

describe('модель: зауваження «results are stale» (AC-0)', () => {
  it('зауваження аркуша без комірки, відмова подання — дія «recalculate», переходу немає', () => {
    const [item] = build([StaleFinding]).items;

    expect(item).toMatchObject({ sheetKey: 'A', kind: 'rule', targetLabel: 'recalculate', target: null });
  });

  it('те саме правило, але з коміркою чи інше правило без комірки — «goTo» як було (AC-2)', () => {
    expect(build([finding({})]).items[0]).toMatchObject({ targetLabel: 'goTo' });
    expect(build([finding({ ruleCode: 'ECR-SUB-4221', rowKey: 'R1', columnCode: 'C1' })]).items[0]).toMatchObject({ targetLabel: 'goTo' });
    expect(build([finding({ rowKey: null, columnCode: null })]).items[0]).toMatchObject({ targetLabel: 'goTo' });
  });
});

describe('IssuesPanel: «Recalculate» замість «Go to»', () => {
  it('AC-0: пункт «results are stale» — кнопка «Recalculate», «Go to» немає; натиск викликає дію сторінки', () => {
    const recalc = action();
    show(build([StaleFinding]), recalc);

    expect(document.querySelector('[data-issue-go]')).toBeNull();
    const button = document.querySelector('[data-issue-recalculate]') as HTMLButtonElement;
    expect(button.textContent).toBe('⟦inspector.issues.recalculate⟧');
    fireEvent.click(button);
    expect(recalc.run).toHaveBeenCalledTimes(1);
  });

  it('AC-0: перерахунок іде — кнопка недоступна, підпис «Recalculating…»', () => {
    show(build([StaleFinding]), action({ running: true }));

    const button = document.querySelector('[data-issue-recalculate]') as HTMLButtonElement;
    expect(button.disabled).toBe(true);
    expect(button.textContent).toBe('⟦workflow.recalcRunning⟧');
  });

  it('AC-0: перерахунок заблоковано (затверджено/закрито) — клік не запускає дію, причина показана', () => {
    const recalc = action({ blockedReason: 'Sheet approved' });
    show(build([StaleFinding]), recalc);

    const button = document.querySelector('[data-issue-recalculate]') as HTMLButtonElement;
    expect(button.getAttribute('aria-disabled')).toBe('true');
    fireEvent.click(button);
    expect(recalc.run).not.toHaveBeenCalled();
  });

  it('AC-1: пункт без місця й без дії — ні «Go to», ні «Recalculate»', () => {
    const issues: DocumentIssues = {
      checked: true,
      items: [{ id: 'x', sheetKey: 'A', sheetName: 'Sheet A', kind: 'rule', severity: 'error', problem: 'No place', where: '', why: null, count: 1, unit: 'issues', atLeast: false, entries: [], target: null, targetLabel: 'goTo', secondary: null, details: [], calcMonths: [], technical: [], causeKind: null, tableDefId: null, periods: [], focusKeys: [], order: 0 } satisfies IssueItem],
    };
    show(issues, action());

    expect(document.querySelector('[data-issue-go]')).toBeNull();
    expect(document.querySelector('[data-issue-recalculate]')).toBeNull();
  });

  it('AC-1: пункт «застаріло» на ІНШОМУ аркуші (перелік документа) — «Recalculate» не пропонується (дія — цього аркуша)', () => {
    // Активний аркуш B, на ньому чисто — перелік сам відкриває документ.
    show(build([StaleFinding]), action(), 'B');
    expect(screen.getByText(/methodology results are stale/)).toBeTruthy();
    expect(document.querySelector('[data-issue-recalculate]')).toBeNull();
    expect(document.querySelector('[data-issue-go]')).toBeNull();
  });

  it('AC-2: зауваження з коміркою — «Go to», без «Recalculate»', () => {
    show(build([finding({})]), action());

    expect(document.querySelector('[data-issue-go]')).not.toBeNull();
    expect(document.querySelector('[data-issue-recalculate]')).toBeNull();
  });

  it('AC-3: права перерахунку немає (дія `null`) — кнопки немає, «Go to» теж', () => {
    show(build([StaleFinding]), null);

    expect(document.querySelector('[data-issue-recalculate]')).toBeNull();
    expect(document.querySelector('[data-issue-go]')).toBeNull();
    expect(screen.getByText(/methodology results are stale/)).toBeTruthy();
  });
});

describe('issueRecalcAction: дія рядка дій доходить до Issues', () => {
  it('публікація — підписник бачить знімок; стабільний run кличе ОСТАННІЙ обробник; null — дії немає', () => {
    const { result } = renderHook(() => useIssueRecalcAction());
    expect(result.current).toBeNull();

    const first = vi.fn();
    const second = vi.fn();
    act(() => publishIssueRecalcAction({ loading: false, running: false, blockedReason: null, run: first }));
    const published = result.current;
    expect(published).not.toBeNull();

    act(() => publishIssueRecalcAction({ loading: false, running: false, blockedReason: null, run: second }));
    expect(result.current).toBe(published);
    published?.run();
    expect(first).not.toHaveBeenCalled();
    expect(second).toHaveBeenCalledTimes(1);

    act(() => publishIssueRecalcAction({ loading: true, running: false, blockedReason: null, run: second }));
    expect(result.current).not.toBe(published);
    expect(result.current?.loading).toBe(true);

    act(() => publishIssueRecalcAction(null));
    expect(result.current).toBeNull();
  });
});
