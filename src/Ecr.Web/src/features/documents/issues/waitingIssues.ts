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
    const key = [issue.stamp, issue.state, issue.left].join('|');
    if (!seen.has(key)) seen.set(key, issue);
  }

  return [...seen.values()];
}

export const waitingMonth = (periodKey: number): string => formatPeriodKey(periodKey) || String(periodKey);

/** Months that hold the values back, as the person knows them: «Limits: February 2025, March 2025»; one sheet needs no name. */
export function waitingMonths(issue: WaitingIssue, tables: readonly DocumentTableDto[]): string {
  const sheets = new Map<string, { readonly name: string; readonly months: string[] }>();
  for (const held of issue.blocking) {
    const key = sheetTabKey(held.sheetCode ?? '', held.sheetCopyId ?? null);
    const sheet = sheets.get(key) ?? { name: sheetNameOf(held.sheetCode, held.sheetCopyId ?? null, tables), months: [] };
    sheet.months.push(waitingMonth(held.periodKey));
    sheets.set(key, sheet);
  }
  const lists = [...sheets.values()];

  return lists.length === 1 ? lists[0]!.months.join(', ') : lists.map((sheet) => `${sheet.name}: ${sheet.months.join(', ')}`).join('; ');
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

function sheetNameOf(code: string | null, copy: number | null, tables: readonly DocumentTableDto[]): string {
  const table = tables.find((candidate) => candidate.sheetCode === code && (candidate.sheetCopyId ?? null) === copy);

  return table === undefined ? (code ?? '') : localized(table.sheetNameL10n) || table.sheetCode;
}

/** Sheets the issue is about: those to reopen; when none may be named, the sheet of the cells. */
function sheetsOf(issue: WaitingIssue): readonly { readonly code: string; readonly copy: number | null }[] {
  const named = issue.blocking.map((held) => ({ code: held.sheetCode, copy: held.sheetCopyId ?? null }));
  const cells = issue.values.slice(0, 1).map((value) => ({ code: value.sheetCode, copy: value.sheetCopyId ?? null }));
  const distinct = new Map<string, { readonly code: string; readonly copy: number | null }>();
  for (const sheet of named.length > 0 ? named : cells) {
    if (sheet.code !== null) distinct.set(sheetTabKey(sheet.code, sheet.copy), { code: sheet.code, copy: sheet.copy });
  }

  return [...distinct.values()];
}

export const waitingSheetKeys = (issue: WaitingIssue): readonly string[] => sheetsOf(issue).map((sheet) => sheetTabKey(sheet.code, sheet.copy));

export const waitingSheetName = (issue: WaitingIssue, tables: readonly DocumentTableDto[]): string =>
  sheetsOf(issue).map((sheet) => sheetNameOf(sheet.code, sheet.copy, tables)).join(', ');

function problemOf(issue: WaitingIssue): string {
  switch (issue.state) {
    case 'BeingWritten':
      return t('issues.waiting.titleBeingWritten', { count: issue.count });
    case 'Stuck':
      return t('issues.waiting.titleStuck', { count: issue.count });
    default: {
      // Two sheets of the same month are one month; the text below names the sheets.
      const months = [...new Set(issue.blocking.map((held) => held.periodKey))];
      if (months.length === 0) return t('issues.waiting.titleOtherSheet', { count: issue.count });

      return months.length === 1
        ? t('issues.waiting.title', { month: waitingMonth(months[0]!), count: issue.count })
        : t('issues.waiting.titleSeveral', { months: months.length, count: issue.count });
    }
  }
}

/** Marks of the grid and of the month strip: what the list counts, no more. */
export function waitingMarksOf(items: readonly IssueItem[]): Omit<WaitingMarks, 'empty'> {
  const cells = new Map<string, Set<string>>();
  const months = new Map<number, number>();
  for (const issue of items.map((item) => item.waiting).filter((waiting) => waiting !== undefined)) {
    if (issue.state === 'BeingWritten') continue;
    for (const held of new Set(issue.blocking.map((blocking) => blocking.periodKey))) months.set(held, (months.get(held) ?? 0) + issue.count);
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

/** Items of the list; one for all values that the same approved months hold back. */
export function waitingShown(waiting: readonly WaitingIssue[], tables: readonly DocumentTableDto[]): WaitingShown {
  const items = waiting
    .filter((issue) => !issue.left)
    .map((issue): IssueItem => {
      const sheets = waitingSheetKeys(issue);
      return {
        id: ['waiting', issue.state, issue.otherSheet, ...issue.blocking.map((held) => `${String(held.sheetDefId)}/${String(held.sheetCopyId ?? '')}/${String(held.periodKey)}`)].join('|'),
        // Months of several sheets hold the values back: the issue is of the document and shown on each of these sheets.
        sheetKey: sheets.length === 1 ? sheets[0]! : null,
        sheetKeys: sheets,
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
        periods: [...new Set(issue.blocking.map((held) => held.periodKey))],
        focusKeys: [],
        order: 0,
        waiting: issue,
      };
    });

  return { items, left: waiting.filter((issue) => issue.left) };
}
