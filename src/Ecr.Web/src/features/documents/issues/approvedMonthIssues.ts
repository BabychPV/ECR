import { periodNameOf, type PeriodName } from '../documentPeriod';
import { approvedMonthNotes } from '../calcStatus/approvedMonthNotes';
import type { DocumentCalcStatus } from '../calcStatus/calcStatusModel';
import type { IssueItem } from './documentIssuesModel';

/**
 * F14: approved months that keep their numbers although data or a methodology version they may read has changed since. The words are those of the
 * header, so both say the same; months with another cause (F12) are an entry of their own.
 * ⚠ A month that is also closed is named by the server as closed, and is not here.
 */
export function approvedMonthIssues(status: DocumentCalcStatus | undefined, nameOf: PeriodName = periodNameOf): readonly IssueItem[] {
  // An answer without the expected shape names nothing, as in the header.
  const stale = status?.staleMonths;
  const approved = (Array.isArray(stale) ? stale : []).filter((month) => month.lockedReason === 'approved');

  return approvedMonthNotes(approved, nameOf).map(
    ({ months, text, hint }, index): IssueItem => ({
      id: index === 0 ? 'approved-months' : `approved-months-${months.join('-')}`,
      sheetKey: null,
      sheetName: '',
      sheetKeys: [],
      kind: 'source',
      severity: 'warning',
      problem: text,
      where: '',
      why: hint,
      count: months.length,
      unit: 'months',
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
      periods: months,
      focusKeys: [],
      order: 0,
    }),
  );
}
