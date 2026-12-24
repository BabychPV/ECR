import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import type { DocumentTableDto } from '@/api/types';
import { waitingCellKey, waitingTableKey } from '@/features/grid/waitingMarks';
import { buildDocumentIssues, issueTotals, type DocumentIssues, type IssueNames } from '../documentIssuesModel';
import { IssuesPanel } from '../IssuesPanel';
import type { IssueReopenAction } from '../issueReopenAction';
import { distinctWaiting, waitingMarksOf } from '../waitingIssues';
import type { WaitingIssue, WaitingIssueValue, WaitingValuesPage } from '../waitingValuesApi';

const decide = vi.hoisted(() => vi.fn<(documentId: number, decision: unknown) => Promise<void>>(() => Promise.resolve()));
const nextPage = vi.hoisted(() => vi.fn<(documentId: number, periodKey: number, issue: unknown, skip: number) => Promise<WaitingValuesPage>>());
vi.mock('@/features/documents/issues/waitingValuesApi', () => ({ decideWaitingValues: decide, getWaitingValues: nextPage }));

/** Two templates that share no name: a yearly sheet, and a sheet with a copy per month. */
const Templates = [
  { sheet: 'S-ALPHA', table: 'T-ALPHA', column: 'C-ALPHA', year: true, period: 202601, month: 202605 },
  { sheet: 'LIST_9', table: 'BLOCK_4', column: 'F17', year: false, period: 203111, month: 203111 },
] as const;
type Template = (typeof Templates)[number];

const table = (template: Template, sheetCode: string = template.sheet, tableInstanceId = 10): DocumentTableDto =>
  ({
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode,
    sheetCopyId: null,
    sheetDefId: 1,
    sheetNameL10n: { values: { en: `Name of ${sheetCode}` } },
    sheetOrdinal: 0,
    tableCode: template.table,
    tableDefId: tableInstanceId,
    tableInstanceId,
    tableNameL10n: { values: { en: 'Table' } },
    tableOrdinal: 0,
  }) as DocumentTableDto;

const names: IssueNames = { rowName: (_i, rowKey) => `row ${rowKey}`, columnName: (_i, code) => `column ${code}` };

const valueOf = (template: Template, rowKey: string, partial: Partial<WaitingIssueValue> = {}): WaitingIssueValue => ({
  sheetCode: template.sheet,
  tableCode: template.table,
  sheetCopyId: null,
  periodKey: template.period,
  shared: template.year,
  rowKey,
  columnCode: template.column,
  dataType: 'Decimal',
  scale: 2,
  rowExists: true,
  approved: '5',
  source: '6',
  sourceName: 'Meter',
  reason: 'ApprovedMonth',
  leftAt: null,
  leftBy: null,
  ...partial,
});

const heldBy = (template: Template, periodKey: number, partial: Partial<WaitingIssue['blocking'][number]> = {}): WaitingIssue['blocking'][number] => ({
  sheetCode: template.sheet, sheetDefId: 1, sheetCopyId: null, periodKey, canDecide: true, ...partial,
});

const issueOf = (template: Template, partial: Partial<WaitingIssue> = {}): WaitingIssue => ({
  blocking: [heldBy(template, template.month)],
  otherSheet: false,
  state: 'Waiting',
  left: false,
  count: 4,
  since: '2026-12-21T08:00:00Z',
  stamp: 'SEEN',
  leftAt: null,
  leftBy: null,
  hiddenCount: 0,
  values: [valueOf(template, 'a'), valueOf(template, 'b', { source: null }), valueOf(template, 'c', { rowExists: false, approved: null }), valueOf(template, 'd')],
  ...partial,
});

const build = (template: Template, waiting: readonly WaitingIssue[]): DocumentIssues =>
  buildDocumentIssues({
    tables: [table(template), table(template, 'OTHER', 20)],
    periodKey: template.period,
    yearLayout: template.year,
    messages: [],
    calc: [],
    needsInput: [],
    attention: [],
    edited: new Set(),
    names,
    waiting,
  });

function show(template: Template, issues: DocumentIssues, options: { readonly sheet?: string; readonly reopen?: IssueReopenAction | null; readonly onGoSheet?: (key: string) => void } = {}): void {
  const sheet = options.sheet ?? template.sheet;
  render(
    <QueryClientProvider client={new QueryClient()}>
      <MantineProvider theme={testTheme}>
        <IssuesPanel
          issues={issues}
          totals={issueTotals(issues, sheet)}
          activeSheet={sheet}
          activeSheetName={sheet}
          onGo={vi.fn()}
          onGoSheet={options.onGoSheet}
          onSplit={vi.fn()}
          reopen={options.reopen ?? null}
          waiting={{ documentId: 7, periodKey: template.period, tables: [table(template), table(template, 'OTHER', 20)] }}
          checkedPeriod=""
          checkedAt={null}
        />
      </MantineProvider>
    </QueryClientProvider>,
  );
}

const row = (): HTMLElement => document.querySelector<HTMLElement>('[data-issue-kind="waiting"]')!;
const action = (name: string): HTMLElement | null => document.querySelector<HTMLElement>(`[data-waiting-${name}]`);

afterEach(() => {
  cleanup();
  decide.mockClear();
  nextPage.mockReset();
});

describe.each(Templates)('values that wait for an approved month, template $sheet', (template) => {
  it('counts the values, marks the cells and the month, and shows both numbers', () => {
    const issues = build(template, [issueOf(template)]);
    expect(issueTotals(issues, template.sheet)).toMatchObject({ sheet: 4, document: 4, documentErrors: 0 });
    const marks = waitingMarksOf(issues.items);
    expect(marks.months.get(template.month)).toBe(4);
    expect(marks.cells.get(waitingTableKey(template.sheet, template.table, null))?.has(waitingCellKey('a', template.column))).toBe(true);

    show(template, issues);
    const rows = within(row()).getAllByRole('row').slice(1);
    expect(rows).toHaveLength(3);
    expect(rows[0]!.textContent).toBe(`Row a, column ${template.column}5.006.00`);
    expect(rows[1]!.textContent).toContain('issues.waiting.empty');
    expect(rows[2]!.textContent).toContain('issues.waiting.newRow');
    fireEvent.click(document.querySelector('[data-waiting-all]')!);
    expect(within(row()).getAllByRole('row')).toHaveLength(5);
  });

  it('offers both answers and sends what the person has seen', async () => {
    const ask = vi.fn();
    show(template, build(template, [issueOf(template)]), { reopen: { months: [template.month], ask } });
    fireEvent.click(action('reopen')!);
    expect(ask).toHaveBeenCalledWith(template.month);

    fireEvent.click(action('leave')!);
    await waitFor(() =>
      expect(decide).toHaveBeenCalledWith(7, { sheetDefId: 1, periodKey: template.month, sheetCopyId: null, stamp: 'SEEN', left: true }),
    );
  });

  it('a decided group is no issue and has no marks, and can be taken back', async () => {
    const left = issueOf(template, { left: true, leftBy: 'A. Person', leftAt: '2026-12-23T12:05:00Z' });
    const issues = build(template, [left]);
    expect(issues.items).toHaveLength(0);
    expect(waitingMarksOf(issues.items).cells.size).toBe(0);

    show(template, issues);
    expect(action('take-back')).toBeNull();
    fireEvent.click(document.querySelector('[data-waiting-left-toggle]')!);
    expect(screen.getAllByRole('row')).toHaveLength(4);
    fireEvent.click(action('take-back')!);
    await waitFor(() => expect(decide).toHaveBeenCalledWith(7, expect.objectContaining({ left: false, stamp: 'SEEN' })));
  });
});

describe.each(Templates)('which values were left as approved, template $sheet', (template) => {
  const leftValue = (rowKey: string, partial: Partial<WaitingIssueValue> = {}): WaitingIssueValue =>
    valueOf(template, rowKey, { leftBy: 'A. Person', leftAt: '2026-12-23T12:05:00Z', ...partial });
  const openLeft = (partial: Partial<WaitingIssue>): void => {
    show(template, build(template, [issueOf(template, { left: true, leftBy: 'B. Other', leftAt: '2026-12-24T09:00:00Z', ...partial })]));
    fireEvent.click(document.querySelector('[data-waiting-left-toggle]')!);
  };
  const cellOf = (rowKey: string): string => document.querySelector(`[data-waiting-cell="${rowKey}|${template.column}"]`)?.textContent ?? '';

  it('names who left each value and from which source, and says that it is what is left now', () => {
    openLeft({ count: 2, values: [leftValue('a'), leftValue('b', { leftBy: 'B. Other', sourceName: null })] });
    expect(cellOf('a')).toMatch(/leftValueOf.*A\. Person.*Meter|leftValueOf.*Meter.*A\. Person/);
    expect(cellOf('b')).toMatch(/leftValue .*B\. Other/);
    expect(document.querySelector('[data-waiting-left-now]')).not.toBeNull();
    expect(document.querySelector('[data-waiting-left-hidden]')).toBeNull();
  });

  it('reads the values after the first hundred when asked, and no further than the last one', async () => {
    const all = Array.from({ length: 103 }, (_, n) => leftValue(`r${String(n)}`));
    nextPage.mockResolvedValue({ total: 103, items: all.slice(100) });
    openLeft({ count: 103, values: all.slice(0, 100) });
    expect(nextPage).not.toHaveBeenCalled();
    fireEvent.click(action('all')!);
    expect(cellOf('r99')).not.toBe('');
    expect(cellOf('r102')).toBe('');
    fireEvent.click(action('next')!);
    await waitFor(() => expect(cellOf('r102')).not.toBe(''));
    expect(nextPage).toHaveBeenCalledExactlyOnceWith(7, template.period, expect.objectContaining({ stamp: 'SEEN', left: true }), 100);
    expect(action('next')).toBeNull();
  });

  it('a second press before the answer asks once and shows no value twice', async () => {
    const all = Array.from({ length: 103 }, (_, n) => leftValue(`r${String(n)}`));
    let answer: (page: WaitingValuesPage) => void = () => undefined;
    nextPage.mockImplementation(() => new Promise((resolve) => (answer = resolve)));
    openLeft({ count: 103, values: all.slice(0, 100) });
    fireEvent.click(action('all')!);
    fireEvent.click(action('next')!);
    fireEvent.click(action('next')!);
    await waitFor(() => expect(nextPage).toHaveBeenCalled());
    fireEvent.click(action('next')!);
    await act(async () => {
      answer({ total: 103, items: all.slice(100) });
      await Promise.resolve();
    });
    await waitFor(() => expect(action('next')).toBeNull());
    expect(nextPage).toHaveBeenCalledTimes(1);
    const shown = [...document.querySelectorAll('[data-waiting-cell]')].map((row) => row.getAttribute('data-waiting-cell'));
    expect(shown).toHaveLength(103);
    expect(new Set(shown).size).toBe(103);
  });

  it('counts the values the reader may not see', () => {
    openLeft({ count: 1, values: [leftValue('a')], hiddenCount: 5 });
    expect(document.querySelector('[data-waiting-left-hidden]')?.textContent).toMatch(/leftHidden.*5/);
  });
});

describe('who sees what', () => {
  const template = Templates[0];

  it('no right: the numbers and whom to ask, no button', () => {
    show(template, build(template, [issueOf(template, { blocking: [heldBy(template, template.month, { canDecide: false })] })]));
    expect(row().textContent).toContain('issues.waiting.noRight');
    expect(action('leave')).toBeNull();
    expect(action('reopen')).toBeNull();
  });

  it('a month that may not be reopened now (closed period) has no such button, the other answer stays', () => {
    show(template, build(template, [issueOf(template)]), { reopen: { months: [], ask: vi.fn() } });
    expect(action('reopen')).toBeNull();
    expect(row().textContent).toContain('issues.waiting.whyClosed');
    expect(action('leave')).not.toBeNull();
  });

  it('from another sheet the reopening of the sheet on the screen is not offered, the way to the right sheet is', () => {
    const onGoSheet = vi.fn();
    show(template, build(template, [issueOf(template)]), { sheet: 'OTHER', reopen: { months: [template.month], ask: vi.fn() }, onGoSheet });
    expect(action('reopen')).toBeNull();
    fireEvent.click(row().querySelector('[data-issue-go-sheet]')!);
    expect(onGoSheet).toHaveBeenCalledWith(template.sheet);
  });

  it('values that are being written are named and not counted; those that never came are counted', () => {
    const writing = issueOf(template, { state: 'BeingWritten', blocking: [] });
    const stuck = issueOf(template, { state: 'Stuck', blocking: [], count: 2 });
    const issues = build(template, [writing, stuck]);
    expect(issueTotals(issues, template.sheet).document).toBe(2);
    show(template, issues);
    expect(row().textContent).toContain('issues.waiting.titleBeingWritten');
    // The month is open again: neither the heading nor the column speaks of an approved one.
    expect(row().textContent).toContain('issues.waiting.inTable');
    expect(document.querySelector('[data-issues-kind="waiting"]')?.textContent).toContain('issues.waiting.kindReopened');
  });

  it('several approved months are one line that names all of them, counted once, with a button for each', () => {
    const ask = vi.fn();
    const months = [202602, 202605, 202607, 202609];
    const issues = build(template, [issueOf(template, { blocking: months.map((month) => heldBy(template, month)) })]);
    expect(issueTotals(issues, template.sheet).document).toBe(4);
    const marks = waitingMarksOf(issues.items);
    expect(months.map((month) => marks.months.get(month))).toEqual([4, 4, 4, 4]);

    show(template, issues, { reopen: { months, ask } });
    expect(row().dataset['waitingPeriods']).toBe(months.join(' '));
    expect(row().textContent).toContain('issues.waiting.whyAll');
    expect(row().textContent).not.toContain('issues.waiting.why ');
    const buttons = document.querySelectorAll<HTMLElement>('[data-waiting-reopen]');
    expect([...buttons].map((button) => button.dataset['waitingReopen'])).toEqual(['202602', '202605', '202607']);
    fireEvent.click(buttons[1]!);
    expect(ask).toHaveBeenCalledWith(202605);
  });

  it('months of two sheets: the line is on both, each offers its own months, the right on one is enough to leave the value', async () => {
    const other = heldBy(template, 202603, { sheetCode: 'OTHER', sheetDefId: 2, canDecide: false });
    const issues = build(template, [issueOf(template, { blocking: [other, heldBy(template, 202605)], otherSheet: true })]);
    expect([issueTotals(issues, template.sheet).sheet, issueTotals(issues, 'OTHER').sheet]).toEqual([4, 4]);
    show(template, issues, { reopen: { months: [202603, 202605], ask: vi.fn() } });
    expect(document.querySelectorAll('[data-waiting-reopen]')).toHaveLength(1);
    expect(row().textContent).toContain('issues.waiting.alsoOtherSheet');
    fireEvent.click(action('leave')!);
    await waitFor(() => expect(decide).toHaveBeenCalledWith(7, expect.objectContaining({ sheetDefId: 1, periodKey: 202605 })));
  });

  it('two sheets of one month are one month in the title, and the text names both sheets', () => {
    const issue = issueOf(template, { blocking: [heldBy(template, 202602), heldBy(template, 202602, { sheetCode: 'OTHER', sheetDefId: 2 })] });
    const [item] = build(template, [issue]).items;
    expect(item!.problem).toContain('issues.waiting.title ');
    show(template, build(template, [issue]));
    expect(row().textContent).toContain('issues.waiting.whyAll');

    const twoMonths = issueOf(template, { blocking: [...issue.blocking, heldBy(template, 202603)] });
    expect(build(template, [twoMonths]).items[0]!.problem).toMatch(/titleSeveral.*\b2\b/);
  });

  it('numbers with more digits than the column are not rounded: two different values never look the same', () => {
    show(template, build(template, [issueOf(template, { values: [valueOf(template, 'a', { approved: '3.141', source: '3.1429' }), valueOf(template, 'b')] })]));
    const rows = within(row()).getAllByRole('row').slice(1);
    expect(rows[0]!.textContent).toContain('3.1413.1429');
    expect(rows[1]!.textContent).toContain('5.006.00');
  });

  it('a decision about more values than are shown says so', () => {
    show(template, build(template, [issueOf(template, { count: 250 })]));
    expect(row().textContent).toContain('issues.waiting.leaveAll');
  });

  it('the same issue read with the original and with a copy is one', () => {
    const issue = issueOf(template);
    expect(distinctWaiting([[issue], [{ ...issue }], null, undefined])).toEqual([issue]);
  });
});
