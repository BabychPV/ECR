import type { DocumentTableDto } from '@/api/types';
import { waitingCellKey, waitingTableKey, type WaitingMarks } from '@/features/grid/waitingMarks';
import { rowKeyText } from '@/features/grid/rowKeyText';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { sheetTabKey } from '../sheetCopies/sheetCopyTypes';
import type { IssueItem, IssueNames } from './documentIssuesModel';
import type { WaitingIssue, WaitingIssueValue } from './waitingValuesApi';

/** Values of a source that wait for an approved month, as the panel and the grid need them. */
export interface WaitingShown {
  /** Issues of the list; the decided ones are not here. */
  readonly items: readonly IssueItem[];
  /** Groups left as approved: not counted, only to be found again. */
  readonly left: readonly WaitingIssue[];
}

/** The same issue comes with the originals and with a copy it concerns: once is enough. */
export function distinctWaiting(lists: readonly (readonly WaitingIssue[] | null | undefined)[]): WaitingIssue[] {
  const seen = new Map<string, WaitingIssue>();
  for (const issue of lists.flatMap((list) => list ?? [])) {
    const key = [issue.sheetDefId, issue.sheetCopyId, issue.periodKey, issue.state, issue.left, issue.stamp].join('|');
    if (!seen.has(key)) seen.set(key, issue);
  }

  return [...seen.values()];
}

/** Month as the person knows it; `null` — the server did not name one. */
export function waitingMonth(issue: Pick<WaitingIssue, 'periodKey'>): string {
  return issue.periodKey === null ? '' : formatPeriodKey(issue.periodKey) || String(issue.periodKey);
}

/** Table of the screen that shows the cell: by its address, not by its instance (a yearly sheet shows cells of all its months). */
export function tableOfWaiting(value: WaitingIssueValue, tables: readonly DocumentTableDto[]): DocumentTableDto | undefined {
  return tables.find(
    (table) =>
      table.tableCode === value.tableCode && table.sheetCode === value.sheetCode && (table.sheetCopyId ?? null) === (value.sheetCopyId ?? null),
  );
}

/** «Flare 1, volume»: names from the screen, else the codes. */
export function waitingCellName(value: WaitingIssueValue, tables: readonly DocumentTableDto[], names: IssueNames): string {
  const table = tableOfWaiting(value, tables);
  if (table === undefined) return `${rowKeyText(value.rowKey)}, ${value.columnCode}`;

  return `${names.rowName(table.tableInstanceId, value.rowKey, null)}, ${names.columnName(table.tableInstanceId, value.columnCode)}`;
}

/** The sheet to reopen; when it may not be named, the sheet of the cell. */
function sheetOf(issue: WaitingIssue): { readonly code: string | null; readonly copy: number | null } {
  const first = issue.values[0];

  return issue.sheetCode === null
    ? { code: first?.sheetCode ?? null, copy: first?.sheetCopyId ?? null }
    : { code: issue.sheetCode, copy: issue.sheetCopyId ?? null };
}

export function waitingSheetKey(issue: WaitingIssue): string | null {
  const { code, copy } = sheetOf(issue);

  return code === null ? null : sheetTabKey(code, copy);
}

export function waitingSheetName(issue: WaitingIssue, tables: readonly DocumentTableDto[]): string {
  const { code, copy } = sheetOf(issue);
  const table = tables.find((candidate) => candidate.sheetCode === code && (candidate.sheetCopyId ?? null) === copy);

  return table === undefined ? (code ?? '') : localized(table.sheetNameL10n) || table.sheetCode;
}

function problemOf(issue: WaitingIssue): string {
  switch (issue.state) {
    case 'BeingWritten':
      return t('issues.waiting.titleBeingWritten', { count: issue.count });
    case 'Stuck':
      return t('issues.waiting.titleStuck', { count: issue.count });
    default:
      return issue.periodKey === null
        ? t('issues.waiting.titleOtherSheet', { count: issue.count })
        : t('issues.waiting.title', { month: waitingMonth(issue), count: issue.count });
  }
}

/** Marks of the grid and of the month strip: what the list counts, no more. */
export function waitingMarksOf(items: readonly IssueItem[]): WaitingMarks {
  const cells = new Map<string, Set<string>>();
  const months = new Map<number, number>();
  for (const issue of items.map((item) => item.waiting).filter((waiting) => waiting !== undefined)) {
    if (issue.state === 'BeingWritten') continue;
    if (issue.periodKey !== null) months.set(issue.periodKey, (months.get(issue.periodKey) ?? 0) + issue.count);
    for (const value of issue.values) {
      if (value.sheetCode === null) continue;
      const key = waitingTableKey(value.sheetCode, value.tableCode, value.sheetCopyId ?? null);
      const table = cells.get(key) ?? new Set<string>();
      table.add(waitingCellKey(value.rowKey, value.columnCode));
      cells.set(key, table);
    }
  }

  return { cells, months };
}

/** Items of the list; one per sheet and month that has to be decided, however many values wait for it. */
export function waitingShown(waiting: readonly WaitingIssue[], tables: readonly DocumentTableDto[]): WaitingShown {
  const items = waiting
    .filter((issue) => !issue.left)
    .map((issue): IssueItem => {
      return {
        id: ['waiting', issue.sheetDefId, issue.sheetCopyId, issue.periodKey, issue.state].join('|'),
        sheetKey: waitingSheetKey(issue),
        sheetName: waitingSheetName(issue, tables),
        kind: 'waiting',
        severity: 'warning',
        problem: problemOf(issue),
        where: '',
        why: null,
        // Nothing to do while the values are being written: named, not counted.
        count: issue.state === 'BeingWritten' ? 0 : issue.count,
        unit: 'issues',
        atLeast: false,
        entries: [],
        target: null,
        targetLabel: 'goTo',
        secondary: null,
        details: [],
        calcMonths: [],
        technical: [],
        causeKind: null,
        tableDefId: null,
        periods: issue.periodKey === null ? [] : [issue.periodKey],
        focusKeys: [],
        order: 0,
        waiting: issue,
      };
    });

  return { items, left: waiting.filter((issue) => issue.left) };
}
