import type { CalculationIssues } from '@/features/calculationIssues/api';
import type { components } from '@/api/schema';
import { formatDate, formatDecimal } from '@/shared/format';
import { t } from '@/shared/i18n';
import { periodNameOf, type PeriodName } from '../documentPeriod';
import type { IssueItem } from '../issues/documentIssuesModel';

/** A gas composition a month was calculated with, whose components do not add up to 100 %. */
export type CompositionIssue = components['schemas']['CompositionIssueDto'];

/** The compositions of the answers for the originals and the sheet copies: the same one of the same month once. */
export function distinctCompositions(answers: readonly (CalculationIssues | null | undefined)[]): CompositionIssue[] {
  const seen = new Map<string, CompositionIssue>();
  for (const issue of answers.flatMap((data) => (Array.isArray(data?.compositions) ? data.compositions : []))) {
    const key = `${String(issue.periodKey)}|${String(issue.caseEntryId)}`;
    const known = seen.get(key);
    if (known === undefined || known.count < issue.count) seen.set(key, issue);
  }

  return [...seen.values()];
}

/** «Stream 4 · Case A · 01.01.2026»; empty when the person may not see the compositions. */
function nameOf(issue: CompositionIssue): string {
  if (issue.caseName == null) return '';

  return [issue.streamName ?? '', issue.caseName, issue.validFrom == null ? '' : formatDate(issue.validFrom)]
    .filter((part) => part !== '')
    .join(' · ');
}

/** Which composition it is and what it adds up to. */
export function compositionProblem(issue: CompositionIssue): string {
  if (issue.caseEntryId === null) return t('inspector.issues.composition.more', { count: issue.count });

  const name = nameOf(issue);
  if (issue.sum === null || Number(issue.sum) === 0) {
    return name === '' ? t('inspector.issues.composition.emptyUnnamed') : t('inspector.issues.composition.empty', { name });
  }
  const sum = formatDecimal(issue.sum) ?? issue.sum;

  return name === '' ? t('inspector.issues.composition.sumUnnamed', { sum }) : t('inspector.issues.composition.sum', { name, sum });
}

/** One entry of Issues for each composition, with the months that were calculated with the same sum of it. */
export function compositionIssues(
  found: readonly CompositionIssue[],
  yearLayout: boolean,
  periodName: PeriodName = periodNameOf,
): readonly IssueItem[] {
  const groups = new Map<string, CompositionIssue[]>();
  for (const issue of found) {
    const key = [issue.caseEntryId, issue.sum, issue.caseEntryId === null ? issue.count : ''].join('|');
    groups.set(key, [...(groups.get(key) ?? []), issue]);
  }
  const mayOpen = found.some((issue) => issue.caseName != null);

  return [...groups].map(([key, months]): IssueItem => {
    const periods = months.map((issue) => issue.periodKey).sort((a, b) => a - b);

    return {
      id: `composition:${key}`,
      sheetKey: null,
      sheetName: '',
      sheetKeys: [],
      kind: 'source',
      severity: 'warning',
      problem: compositionProblem(months[0]!),
      where: yearLayout ? periods.map((period) => periodName(period)).join(', ') : '',
      why: t(mayOpen ? 'inspector.issues.composition.correct' : 'inspector.issues.composition.ask'),
      count: periods.length,
      unit: yearLayout ? 'months' : 'issues',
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
      periods: yearLayout ? periods : [],
      focusKeys: [],
      order: 0,
    };
  });
}
