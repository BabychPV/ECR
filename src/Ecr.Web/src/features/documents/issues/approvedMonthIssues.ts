import { formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';
import type { DocumentCalcStatus } from '../calcStatus/calcStatusModel';
import type { IssueItem } from './documentIssuesModel';

/**
 * F14: approved months that keep their numbers although data or a methodology version they may read has changed since. The words are those of the
 * header, so both say the same. ⚠ A month that is also closed is named by the server as closed, and is not here.
 */
export function approvedMonthIssues(status: DocumentCalcStatus | undefined): readonly IssueItem[] {
  // An answer without the expected shape names nothing, as in the header.
  const stale = status?.staleMonths;
  const months = (Array.isArray(stale) ? stale : [])
    .filter((month) => month.lockedReason === 'approved')
    .map((month) => month.periodKey);
  if (months.length === 0) return [];

  return [
    {
      id: 'approved-months',
      sheetKey: null,
      sheetName: '',
      sheetKeys: [],
      kind: 'source',
      severity: 'warning',
      problem: t('calcStatus.approvedMonths', { months: months.map((key) => formatPeriodKey(key)).join(', ') }),
      where: '',
      why: t('calcStatus.approvedMonthsHint'),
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
    },
  ];
}
