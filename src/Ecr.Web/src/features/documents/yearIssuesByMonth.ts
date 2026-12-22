import type { CalculationIssue, CalculationIssues, FormulaErrorIssue, SourceIssue } from '@/features/calculationIssues/api';
import { hasCalculationIssues, type MonthUnmatchedRows } from './useUnmatchedRows';

/*
 * Calculation problems of a "year" document by month: pure functions of its `year=true` response, which arrives after the first
 * screen. A lazy chunk of `useYearUnmatchedRows` (page and grid chunk budgets).
 */

/** How many cells the "Formula errors" group entries cover (own — 1 + dependents; "not updated" — dependents, ≥ 1). */
export function representedFormulaCells(errors: readonly FormulaErrorIssue[]): number {
  return errors.reduce(
    (sum, error) => sum + (error.kind === 'Error' ? 1 + error.dependentCount : Math.max(1, error.dependentCount)),
    0,
  );
}

/**
 * ✎ Review M4 (2): the first month (`yyyyMM`) whose "Formula errors" entries may have been cut off by the year response ceiling;
 * `null` — the response is complete. The server takes month entries IN ORDER up to the ceiling, so the cut is in the last month with entries.
 */
function truncatedFrom(response: CalculationIssues | undefined, monthOf: (m: number | null | undefined) => number): number | null {
  const errors = response?.formulaErrors ?? [];
  if ((response?.formulaErrorTotal ?? 0) <= representedFormulaCells(errors)) return null;

  return errors.length === 0 ? null : Math.max(...errors.map((error) => monthOf(error.monthNumber)));
}

/**
 * ✎ W15z M4: split the `year=true` response (each row with the run's `monthNumber`) by months of the anchor year; only
 * months with problems, in ascending order. A row without `monthNumber` (should not be in a "year") goes to the anchor. The run time is known
 * only to the anchor (the anchor's `calculation-run`) — other months are without it, so as not to show someone else's time.
 */
export function splitIssuesByMonth(
  anchorPeriodKey: number,
  originals: CalculationIssues | undefined,
  copy: CalculationIssues | undefined,
  activeCopyId: number | null,
  anchorFinishedAt: string | null,
  tail: ReadonlyMap<number, CalculationIssues> = new Map(),
): MonthUnmatchedRows[] {
  const year = Math.floor(anchorPeriodKey / 100);
  const monthOf = (monthNumber: number | null | undefined): number =>
    monthNumber === null || monthNumber === undefined ? anchorPeriodKey : year * 100 + monthNumber;
  const own = <T extends { readonly sheetCopyId?: number | null }>(list: readonly T[] | null | undefined, copyList: readonly T[] | null | undefined): T[] => [
    ...(list ?? []).filter((item) => (item.sheetCopyId ?? null) === null),
    ...(activeCopyId === null ? [] : (copyList ?? []).filter((item) => item.sheetCopyId === activeCopyId)),
  ];

  const months = new Map<number, { issues: CalculationIssue[]; formulaErrors: FormulaErrorIssue[]; sourceIssues: SourceIssue[] }>();
  const bucket = (periodKey: number) => {
    let found = months.get(periodKey);
    if (found === undefined) {
      found = { issues: [], formulaErrors: [], sourceIssues: [] };
      months.set(periodKey, found);
    }
    return found;
  };
  for (const issue of own(originals?.items, copy?.items)) bucket(monthOf(issue.monthNumber)).issues.push(issue);
  for (const error of own(originals?.formulaErrors, copy?.formulaErrors)) bucket(monthOf(error.monthNumber)).formulaErrors.push(error);
  // ✎ B80 N4: source problems are document-month level, only from the originals query.
  for (const source of originals?.sourceIssues ?? []) bucket(monthOf(source.monthNumber)).sourceIssues.push(source);

  const hints = own(originals?.tables, copy?.tables);
  // ✎ Review M4 (2): the cut month and later — counters are a lower bound ("N+"); earlier ones are complete.
  const cuts = [truncatedFrom(originals, monthOf), activeCopyId === null ? null : truncatedFrom(copy, monthOf)].filter(
    (cut): cut is number => cut !== null,
  );
  const cutFrom = cuts.length === 0 ? null : Math.min(...cuts);

  // ✎ Review b11 (G): the cut month and later — the month's own query (`tail`, its own ceiling and its own total): a month whose
  // entries the year ceiling cut off ENTIRELY also gets a panel. This month's original entries are taken from it.
  const fromTail = new Map<number, { errors: FormulaErrorIssue[]; truncated: boolean }>();
  for (const [periodKey, response] of tail) {
    const errors = (response.formulaErrors ?? []).filter((error) => (error.sheetCopyId ?? null) === null);
    fromTail.set(periodKey, { errors, truncated: (response.formulaErrorTotal ?? 0) > representedFormulaCells(errors) });
    const month = bucket(periodKey);
    month.formulaErrors = [...errors, ...month.formulaErrors.filter((error) => (error.sheetCopyId ?? null) !== null)];
  }

  return [...months.entries()]
    .sort(([a], [b]) => a - b)
    .map(([periodKey, month]) => ({
      periodKey,
      rows: {
        issues: month.issues,
        hints,
        finishedAt: periodKey === anchorPeriodKey ? anchorFinishedAt : null,
        formulaErrors: month.formulaErrors,
        formulaErrorTotal: month.formulaErrors.length,
        sourceIssues: month.sourceIssues,
        truncatedFormulaErrors: fromTail.has(periodKey)
          ? fromTail.get(periodKey)!.truncated
          : cutFrom !== null && periodKey >= cutFrom,
      },
    }))
    .filter((month) => hasCalculationIssues(month.rows));
}

/** ✎ Review b11 (G): the month (`yyyyMM`) from which the year response's "Formula errors" entries are truncated; `null` — complete. */
export function yearTruncatedFrom(anchorPeriodKey: number, response: CalculationIssues | undefined): number | null {
  const year = Math.floor(anchorPeriodKey / 100);

  return truncatedFrom(response, (monthNumber) =>
    monthNumber === null || monthNumber === undefined ? anchorPeriodKey : year * 100 + monthNumber,
  );
}
