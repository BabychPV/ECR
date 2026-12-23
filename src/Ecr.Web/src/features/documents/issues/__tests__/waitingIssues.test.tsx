import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import type { DocumentTableDto } from '@/api/types';
import { waitingCellKey, waitingTableKey } from '@/features/grid/waitingMarks';
import { buildDocumentIssues, issueTotals, type DocumentIssues, type IssueNames } from '../documentIssuesModel';
import { IssuesPanel } from '../IssuesPanel';
import type { IssueReopenAction } from '../issueReopenAction';
import { distinctWaiting, waitingMarksOf } from '../waitingIssues';
import type { WaitingIssue, WaitingIssueValue } from '../waitingValuesApi';

const decide = vi.hoisted(() => vi.fn<(documentId: number, decision: unknown) => Promise<void>>(() => Promise.resolve()));
vi.mock('@/features/documents/issues/waitingValuesApi', () => ({ decideWaitingValues: decide }));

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
  ...partial,
});

const issueOf = (template: Template, partial: Partial<WaitingIssue> = {}): WaitingIssue => ({
  sheetCode: template.sheet,
  sheetDefId: 1,
  sheetCopyId: null,
  periodKey: template.month,
  state: 'Waiting',
  left: false,
  canDecide: true,
  count: 4,
  since: '2026-12-21T08:00:00Z',
  stamp: 'SEEN',
  leftAt: null,
  leftBy: null,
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
          waiting={{ documentId: 7, tables: [table(template), table(template, 'OTHER', 20)] }}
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

describe('who sees what', () => {
  const template = Templates[0];

  it('no right: the numbers and whom to ask, no button', () => {
    show(template, build(template, [issueOf(template, { canDecide: false })]));
    expect(row().textContent).toContain('issues.waiting.noRight');
    expect(action('leave')).toBeNull();
    expect(action('reopen')).toBeNull();
  });

  it('a month that may not be reopened now (closed period) has no such button, the other answer stays', () => {
    show(template, build(template, [issueOf(template)]), { reopen: { months: [], ask: vi.fn() } });
    expect(action('reopen')).toBeNull();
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
    const writing = issueOf(template, { state: 'BeingWritten', sheetCode: null, sheetDefId: null, periodKey: null, canDecide: false });
    const stuck = issueOf(template, { state: 'Stuck', sheetCode: null, sheetDefId: null, periodKey: null, canDecide: false, count: 2 });
    const issues = build(template, [writing, stuck]);
    expect(issueTotals(issues, template.sheet).document).toBe(2);
    show(template, issues);
    expect(row().textContent).toContain('issues.waiting.titleBeingWritten');
    // The month is open again: neither the heading nor the column speaks of an approved one.
    expect(row().textContent).toContain('issues.waiting.inTable');
    expect(document.querySelector('[data-issues-kind="waiting"]')?.textContent).toContain('issues.waiting.kindReopened');
  });

  it('the same issue read with the original and with a copy is one', () => {
    const issue = issueOf(template);
    expect(distinctWaiting([[issue], [{ ...issue }], null, undefined])).toEqual([issue]);
  });
});
