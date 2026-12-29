import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { testTheme } from '@/test/render';
import type { DocumentIssues, IssueItem, IssueTarget } from '../documentIssuesModel';
import { issueTotals } from '../documentIssuesModel';
import { IssuesPanel, triggerLabel } from '../IssuesPanel';

/**
 * ✎ D-584 (людина 28.11): Issues — «This sheet (N) | Whole document (M)»; за замовчуванням аркуш, а коли на ньому 0, а в
 * документі є — документ; пункт — ЩО · ДЕ · ЧОМУ · «Go to»; «N rows» розгортається до місць; кнопка над сіткою
 * не каже «0», коли проблеми є деінде в документі.
 */
function item(partial: Partial<IssueItem>): IssueItem {
  return {
    id: 'i',
    sheetKey: 'A',
    sheetName: 'Sheet A',
    kind: 'rule',
    severity: 'error',
    problem: 'Fuel is over the cap',
    where: 'Table 1 · Fuel',
    why: 'Fix it',
    count: 1,
    unit: 'rows',
    atLeast: false,
    entries: [],
    target: { type: 'cell', tableInstanceId: 10, rowKey: 'R1', columnCode: 'FUEL' },
    targetLabel: 'goTo',
    secondary: null,
    details: [],
    calcMonths: [],
    technical: [],
    causeKind: null,
    tableDefId: 1,
    periods: [],
    focusKeys: [],
    order: 0,
    ...partial,
  };
}

const target = (rowKey: string): IssueTarget => ({ type: 'cell', tableInstanceId: 20, rowKey, columnCode: null });

const Issues: DocumentIssues = {
  checked: true,
  items: [
    item({ id: 'a1' }),
    item({
      id: 'b1',
      sheetKey: 'B',
      sheetName: 'Sheet B',
      kind: 'calc',
      problem: 'No HSE400 gas composition for June 2026',
      count: 3,
      entries: ['R1', 'R2', 'R3'].map((rowKey) => ({ key: rowKey, where: `Row ${rowKey}`, text: null, target: target(rowKey), pending: false })),
      target: { type: 'sourceDocument', periodKey: 202606, templateCode: 'SRC_COMPOSITION' },
      targetLabel: 'openSource',
    }),
  ],
};

function show(activeSheet: string, onGo: (target: IssueTarget) => void = () => undefined): void {
  render(
    <MantineProvider theme={testTheme}>
      <IssuesPanel
        issues={Issues}
        totals={issueTotals(Issues, activeSheet)}
        activeSheet={activeSheet}
        activeSheetName={activeSheet === 'A' ? 'Sheet A' : 'Sheet C'}
        onGo={onGo}
        onSplit={() => undefined}
        checkedPeriod="June 2026"
        checkedAt={null}
      />
    </MantineProvider>,
  );
}

afterEach(cleanup);

describe('IssuesPanel: свіжість проблем розрахунку (integ-issues-freshness AC-0/AC-3)', () => {
  const render2 = (calcState: NonNullable<DocumentIssues['calcState']> | null): void => {
    const issues: DocumentIssues = { ...Issues, calcState };
    render(
      <MantineProvider theme={testTheme}>
        <IssuesPanel
          issues={issues}
          totals={issueTotals(issues, 'A')}
          activeSheet="A"
          activeSheetName="Sheet A"
          onGo={() => undefined}
          onSplit={() => undefined}
          checkedPeriod="June 2026"
          checkedAt={null}
        />
      </MantineProvider>,
    );
  };

  it('перерахунок іде — «Recalculating… issues will update» (живий регіон); застаріло — «may be outdated»; свіже — нічого', () => {
    render2('pending');
    const note = document.querySelector('[data-issues-calc-state]');
    expect(note?.getAttribute('data-issues-calc-state')).toBe('pending');
    expect(note?.getAttribute('role')).toBe('status');
    expect(screen.getByText('⟦inspector.issues.calcPending⟧')).toBeTruthy();
    cleanup();

    render2('stale');
    expect(screen.getByText('⟦inspector.issues.calcStale⟧')).toBeTruthy();
    cleanup();

    render2(null);
    expect(document.querySelector('[data-issues-calc-state]')).toBeNull();
  });
});

/**
 * D-616: what the list of documents does not count is shown below the counted lines and counted nowhere.
 * Mutations: `noted` drawn above the sections, or with its number - the first is red; `noted` not in `single` - the second.
 */
describe('IssuesPanel: lines that are not counted', () => {
  const changed = item({ id: 'n1', sheetKey: null, sheetName: '', sheetKeys: [], kind: 'source', severity: 'warning', problem: 'Changed since the approval', count: 4, unit: 'months' });
  const showNoted = (issues: DocumentIssues): void => {
    render(
      <MantineProvider theme={testTheme}>
        <IssuesPanel
          issues={issues}
          totals={issueTotals(issues, 'A')}
          activeSheet="A"
          activeSheetName="Sheet A"
          onGo={() => undefined}
          onSplit={() => undefined}
          checkedPeriod="June 2026"
          checkedAt={null}
        />
      </MantineProvider>,
    );
  };

  it('stand below the counted ones, without a number, and add nothing to the totals', () => {
    const issues: DocumentIssues = { checked: true, items: [item({ id: 'a1' })], noted: [changed] };
    showNoted(issues);

    expect([...document.querySelectorAll('[data-issue-id]')].map((row) => row.getAttribute('data-issue-id'))).toEqual(['a1', 'n1']);
    expect(document.querySelector('[data-issues-noted] [data-issue-id="n1"]')).not.toBeNull();
    expect(document.querySelector('[data-issue-id="n1"] [data-issue-count]')).toBeNull();
    expect(document.querySelector('[data-issue-id="a1"] [data-issue-count]')).not.toBeNull();
    expect(issueTotals(issues, 'A')).toMatchObject({ sheet: 1, document: 1 });
  });

  it('are shown next to "nothing to fix"; one of another sheet is reached by "Whole document"', () => {
    showNoted({ checked: true, items: [], noted: [changed, { ...changed, id: 'n2', sheetKeys: ['B'] }] });

    expect(document.querySelector('[data-issues-empty]')).not.toBeNull();
    expect(document.querySelector('[data-issue-id="n1"]')).not.toBeNull();
    expect(document.querySelector('[data-issue-id="n2"]')).toBeNull();
    fireEvent.click(screen.getByText(/scopeDocument/));
    expect(document.querySelector('[data-issue-id="n2"]')).not.toBeNull();
  });
});

describe('IssuesPanel: проблема джерела лише на своїх аркушах (integ-issues-source-this-sheet)', () => {
  const sourceIssue = (sheetKeys: string[]): IssueItem =>
    item({ id: 's1', sheetKey: null, sheetName: '', sheetKeys, kind: 'source', problem: 'No gas composition in November 2026', count: 3 });

  const showSource = (sheetKeys: string[], activeSheet: string): void => {
    const issues: DocumentIssues = { checked: true, items: [sourceIssue(sheetKeys), item({ id: 'a1' })] };
    render(
      <MantineProvider theme={testTheme}>
        <IssuesPanel
          issues={issues}
          totals={issueTotals(issues, activeSheet)}
          activeSheet={activeSheet}
          activeSheetName={`Sheet ${activeSheet}`}
          onGo={() => undefined}
          onSplit={() => undefined}
          checkedPeriod="June 2026"
          checkedAt={null}
        />
      </MantineProvider>,
    );
  };

  it('відомі аркуші рядків: на чужому аркуші пункту немає, лічильник = перелік; «Whole document» — усі', () => {
    showSource(['B', 'C'], 'A');
    expect(document.querySelectorAll('[data-issue-id]')).toHaveLength(1);
    expect(screen.getByText('⟦inspector.issues.scopeSheet (count=1)⟧')).toBeTruthy();
    expect(screen.getByText('⟦inspector.issues.scopeDocument (count=4)⟧')).toBeTruthy();
    fireEvent.click(screen.getByText('⟦inspector.issues.scopeDocument (count=4)⟧'));
    expect(document.querySelectorAll('[data-issue-id]')).toHaveLength(2);
  });

  it('свій аркуш — пункт є; аркуші невідомі — на кожному аркуші, як і доти', () => {
    showSource(['B', 'C'], 'B');
    expect(document.querySelectorAll('[data-issue-id]')).toHaveLength(1);
    expect(screen.getByText('⟦inspector.issues.scopeSheet (count=3)⟧')).toBeTruthy();
    cleanup();

    showSource([], 'A');
    expect(document.querySelectorAll('[data-issue-id]')).toHaveLength(2);
    expect(document.querySelector('[data-issues-scope]')).toBeTruthy();
  });
});

describe('IssuesPanel', () => {
  it('за замовчуванням — цей аркуш; перемикач показує обидва числа; «Whole document» — розділи за аркушами', () => {
    show('A');

    expect(document.querySelector('[data-issues-scope]')?.getAttribute('data-issues-scope')).toBe('sheet');
    expect(document.querySelectorAll('[data-issue-id]')).toHaveLength(1);
    expect(screen.getByText('⟦inspector.issues.scopeSheet (count=1)⟧')).toBeTruthy();
    expect(screen.getByText('⟦inspector.issues.scopeDocument (count=4)⟧')).toBeTruthy();

    fireEvent.click(screen.getByText('⟦inspector.issues.scopeDocument (count=4)⟧'));
    expect(document.querySelectorAll('[data-issue-id]')).toHaveLength(2);
    expect(Array.from(document.querySelectorAll('.ecr-issues-sheet')).map((node) => node.textContent)).toEqual(['Sheet A1', 'Sheet B3']);
  });

  it('на цьому аркуші 0, у документі є — одразу «Whole document»', () => {
    show('C');

    expect(document.querySelector('[data-issues-scope]')?.getAttribute('data-issues-scope')).toBe('document');
    expect(document.querySelectorAll('[data-issue-id]')).toHaveLength(2);
  });

  it('пункт: ЩО · ДЕ · ЧОМУ; «Open HSE400» і місця рядків ведуть туди', () => {
    const onGo = vi.fn();
    show('C', onGo);

    const hse = document.querySelector<HTMLElement>('[data-issue-id="b1"]') as HTMLElement;
    expect(hse.querySelector('[data-issue-problem]')?.textContent).toBe('No HSE400 gas composition for June 2026');
    expect(hse.querySelector('[data-issue-count]')?.textContent).toContain('inspector.issues.rows');
    fireEvent.click(hse.querySelector<HTMLElement>('[data-issue-go]') as HTMLElement);
    expect(onGo).toHaveBeenLastCalledWith({ type: 'sourceDocument', periodKey: 202606, templateCode: 'SRC_COMPOSITION' });

    fireEvent.click(hse.querySelector<HTMLElement>('[data-issue-expand]') as HTMLElement);
    const places = hse.querySelectorAll<HTMLElement>('[data-issue-place]');
    expect(places).toHaveLength(3);
    fireEvent.click(places[1] as HTMLElement);
    expect(onGo).toHaveBeenLastCalledWith(target('R2'));
  });

  it('кнопка над сіткою: «N on this sheet · M in document», одне число на одному аркуші, «No issues» лише при 0', () => {
    expect(triggerLabel(issueTotals(Issues, 'A'), true, false)).toBe('⟦inspector.issues.trigger (sheet=1, document=4)⟧');
    expect(triggerLabel(issueTotals(Issues, 'A'), true, true)).toContain('document.issuesCount');
    expect(triggerLabel(issueTotals({ checked: true, items: [] }, 'A'), true, false)).toBe('⟦inspector.noIssues⟧');
    // Не перевіряли і нічого не відомо — «Issues», а не «No issues».
    expect(triggerLabel(issueTotals({ checked: false, items: [] }, 'A'), false, false)).toBe('⟦inspector.tabIssues⟧');
  });
});

describe('IssuesPanel: підпис групи «рядки не в розрахунку» (validation-after-recalc AC-3)', () => {
  const countOf = (calcMonths: number[]): string => {
    const issues: DocumentIssues = {
      checked: true,
      items: [item({ id: 'u1', kind: 'calc', unit: 'rows', count: 7, calcMonths, causeKind: 'unmatched' })],
    };
    render(
      <MantineProvider theme={testTheme}>
        <IssuesPanel
          issues={issues}
          totals={issueTotals(issues, 'A')}
          activeSheet="A"
          activeSheetName="Sheet A"
          onGo={() => undefined}
          onSplit={() => undefined}
          checkedPeriod="June 2026"
          checkedAt={null}
        />
      </MantineProvider>,
    );
    const text = document.querySelector('[data-issue-count]')?.textContent ?? '';
    cleanup();
    return text;
  };

  it('рядок у кількох місяцях — «рядко-місяці», один місяць — «рядки»', () => {
    expect(countOf([202601, 202602, 202603])).toContain('inspector.issues.rowMonths');
    expect(countOf([202601])).toContain('inspector.issues.rows');
    expect(countOf([202601])).not.toContain('rowMonths');
  });
});