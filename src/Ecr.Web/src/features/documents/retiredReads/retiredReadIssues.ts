import { formatDate } from '@/shared/format';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { periodNameOf, type PeriodName } from '../documentPeriod';
import type { IssueItem } from '../issues/documentIssuesModel';
import type { RetiredFieldReads } from './api';

/** What the person can do; who may not bring a field back is sent to somebody who may. */
export function retiredAdvice(reads: RetiredFieldReads): string {
  return t(reads.canBringBack ? 'inspector.issues.retired.bring' : 'inspector.issues.retired.ask');
}

/**
 * One entry of Issues for each calculation and retired field it reads. An approved month says nothing: it does not change.
 */
export function retiredReadIssues(
  reads: RetiredFieldReads | undefined,
  yearLayout: boolean,
  periodName: PeriodName = periodNameOf,
): readonly IssueItem[] {
  if (reads == null || !Array.isArray(reads.items) || reads.monthApproved) return [];

  return reads.items.map((read, index): IssueItem => ({
    id: `retired:${String(index)}`,
    sheetKey: null,
    sheetName: '',
    sheetKeys: [],
    kind: 'source',
    severity: 'warning',
    problem: t(read.mayRead ? 'inspector.issues.retired.problemMay' : 'inspector.issues.retired.problem', {
      reader: read.readerName.map((name) => localized(name)).join(' · '),
      field: localized(read.fieldName),
      registry: localized(read.registryName),
      date: formatDate(read.retiredAt),
    }),
    where: yearLayout ? read.periodKeys.map((key) => periodName(key)).join(', ') : '',
    why: retiredAdvice(reads),
    count: 1,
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
    periods: yearLayout ? read.periodKeys : [],
    focusKeys: [],
    order: 0,
  }));
}
