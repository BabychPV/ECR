import { useMemo } from 'react';
import { useQueries, useQuery } from '@tanstack/react-query';
import type { CalculationRunStatusDto } from '@/api/types';
import { apiFetch } from '@/api/client';
import type {
  CalculationIssue,
  CalculationIssueTableHint,
  FormulaErrorIssue,
  SourceIssue,
} from '@/features/calculationIssues/api';
import { calculationIssuesKey, getCalculationIssues, type CalculationIssues } from '@/features/calculationIssues/api';
import { useCalculationIssues, useYearCalculationIssues } from '@/features/calculationIssues/useCalculationIssues';
import { calculationResultsKey } from '@/features/methodologies/calculationResultsKey';

/** Document rows without a calculation rule and the time of the run that found them. */
export interface UnmatchedRows {
  /** Rows of sheet originals and (if a copy is open) rows of this copy. */
  readonly issues: readonly CalculationIssue[];
  /** What the table rules with problems accept (UAT 08.11 b3); empty — no hints. */
  readonly hints: readonly CalculationIssueTableHint[];
  /** End of the current run (UTC); `null` — unknown (no `Calculation.View` right or no run). */
  readonly finishedAt: string | null;
  /** ✎ C-1 (D-475): the "Formula errors" group — originals and (if open) the copy; empty — no errors. */
  readonly formulaErrors: readonly FormulaErrorIssue[];
  /** ✎ C-1: total number of cells with an error (the server returns at most 500 rows of the group); without it — the list length. */
  readonly formulaErrorTotal?: number;
  /** ✎ B80 N4: HSE400 source months that are not approved or were changed after approval (document, not copy); without it — none. */
  readonly sourceIssues?: readonly SourceIssue[];
  /**
   * ✎ Review M4 (2): "year" document — the "Formula errors" group entries of this month may have been cut off by the year response ceiling
   * (counters are a lower bound, "N+"). Without the field — decided by `formulaErrorTotal` (one period).
   */
  readonly truncatedFormulaErrors?: boolean;
  /** ✎ submitted-months AC-4: the `calculation-issues` response is still in flight (not a failure) — an empty list is then not proof of cleanliness. */
  readonly pending?: boolean;
}

const Empty: readonly CalculationIssue[] = [];
const NoHints: readonly CalculationIssueTableHint[] = [];
const NoErrors: readonly FormulaErrorIssue[] = [];
const NoSourceIssues: readonly SourceIssue[] = [];

/**
 * Document rows to which no calculation rule matched (D14 + AN-69, UAT 08.11 b1).
 *
 * ⛔ The list is `GET …/calculation-issues` (all rows, with the table code), not the run profile
 * (`GET …/calculation-run`): the profile keeps only the first 10 keys without a table name, and a 60-row banner
 * showed "1 (S01), 2 (S02), 1 (S01)…" — identical keys of different tables. The profile remains the source of the run TIME.
 *
 * ⚠ The problems query is for originals (`sheetCopyId = null`) and for the open copy: the same cache key as the marks
 * in the table tree (`SheetWorkspace`), so there is no second query for the original.
 *
 * ⚠ The run-time key is under `calculationResultsKey(...)`: a finished recalculation invalidates it by prefix.
 * Without the `Calculation.View` right the server would answer 403 — then the time is simply not shown.
 */
export function useUnmatchedRows(
  documentId: number,
  periodKey: number,
  activeCopyId: number | null,
  canViewRun: boolean,
  /** `false` — the period in the address is not the document's final one yet: nothing is read, `pending` stays `true`. */
  fetchNow: boolean = true,
): UnmatchedRows {
  const originals = useCalculationIssues(documentId, periodKey, null, fetchNow);
  const copy = useCalculationIssues(documentId, periodKey, activeCopyId, fetchNow);
  const run = useQuery({
    queryKey: [...calculationResultsKey(documentId, periodKey), 'run'],
    queryFn: () =>
      apiFetch<CalculationRunStatusDto>(
        `/api/v1/documents/${String(documentId)}/calculation-run?periodKey=${String(periodKey)}`,
      ),
    enabled: canViewRun && fetchNow,
    retry: false,
  });

  const issues = useMemo(() => {
    const own = (originals.data?.items ?? Empty).filter((issue) => (issue.sheetCopyId ?? null) === null);
    if (activeCopyId === null) return own;

    return [...own, ...(copy.data?.items ?? Empty).filter((issue) => issue.sheetCopyId === activeCopyId)];
  }, [originals.data, copy.data, activeCopyId]);

  const hints = useMemo(() => {
    const own = (originals.data?.tables ?? NoHints).filter((hint) => (hint.sheetCopyId ?? null) === null);
    if (activeCopyId === null) return own;

    return [...own, ...(copy.data?.tables ?? NoHints).filter((hint) => hint.sheetCopyId === activeCopyId)];
  }, [originals.data, copy.data, activeCopyId]);

  const formulaErrors = useMemo(() => {
    const own = (originals.data?.formulaErrors ?? NoErrors).filter((error) => (error.sheetCopyId ?? null) === null);
    if (activeCopyId === null) return own;

    return [
      ...own,
      ...(copy.data?.formulaErrors ?? NoErrors).filter((error) => error.sheetCopyId === activeCopyId),
    ];
  }, [originals.data, copy.data, activeCopyId]);

  const formulaErrorTotal =
    (originals.data?.formulaErrorTotal ?? 0) + (activeCopyId === null ? 0 : (copy.data?.formulaErrorTotal ?? 0));

  return {
    issues,
    hints,
    finishedAt: run.data?.finishedAt ?? null,
    formulaErrors,
    formulaErrorTotal: Math.max(formulaErrorTotal, formulaErrors.length),
    // ✎ B80 N4: source problems are document-month level, so only from the originals query (the copy would give the same).
    sourceIssues: originals.data?.sourceIssues ?? NoSourceIssues,
    // ✎ submitted-months AC-4: the list has not arrived yet — "no problems" is not yet a fact here.
    pending: originals.data === undefined && !originals.isError,
  };
}

/** ✎ W15z M4: calculation problems of one month of a "year" document. */
export interface MonthUnmatchedRows {
  /** Month `yyyyMM`. */
  readonly periodKey: number;
  readonly rows: UnmatchedRows;
}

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

/** Whether the month has anything to show in the panel. */
export function hasCalculationIssues(rows: UnmatchedRows): boolean {
  return rows.formulaErrors.length > 0 || rows.issues.length > 0 || (rows.sourceIssues?.length ?? 0) > 0;
}

/**
 * ✎ DOCUX (live pass 27.11): whether the month's run finished WITH PROBLEMS — for the calculation chip ("Calculated with issues").
 * Rows filtered out by the activity filter (`RowInactive`, `unmatchedRowsModel.RowInactiveKind` — as a literal, so as not to pull the panel
 * model into the page chunk) are a hint, not a problem.
 */
export function hasCalculationProblems(rows: UnmatchedRows): boolean {
  return (
    rows.formulaErrors.length > 0 ||
    (rows.sourceIssues?.length ?? 0) > 0 ||
    rows.issues.some((issue) => issue.kind !== 'RowInactive')
  );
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

/**
 * ✎ W15z M4 (P-1122-4: "mark it so the user sees it"): a "year" document opens on the year ANCHOR (L7a), while
 * calculation problems (F5-R "source changed after approval", StepError, formula errors) live in the run month.
 * Until now the page read only the anchor — the cause in October was shown nowhere. Now — one `year=true` query (server L6) and
 * a list of months with problems. `enabled = false` (another layout, the address is not on the anchor yet) — no query, the list is
 * empty.
 */
export function useYearUnmatchedRows(
  documentId: number,
  anchorPeriodKey: number,
  activeCopyId: number | null,
  enabled: boolean,
  anchorFinishedAt: string | null,
  yearMonths: readonly number[] = [],
  /**
   * ✎ speed-first-open: the year query — the heaviest on the server (≈ 4 s) — does not start while `false`; `pending` stays
   * `true`, so the panel does not show "no problems" while the response has not even been requested.
   */
  fetchNow: boolean = true,
): YearUnmatchedRows {
  const now = enabled && fetchNow;
  const originals = useYearCalculationIssues(documentId, anchorPeriodKey, null, now);
  const copy = useYearCalculationIssues(documentId, anchorPeriodKey, activeCopyId, now);
  // ✎ Review b11 (G): the year entries ceiling — the cut month and later (from the year calendar) are each read separately.
  const cutFrom = enabled ? yearTruncatedFrom(anchorPeriodKey, originals.data) : null;
  const tailMonths = cutFrom === null ? [] : yearMonths.filter((periodKey) => periodKey >= cutFrom);
  const tailData = useQueries({
    queries: tailMonths.map((periodKey) => ({
      queryKey: calculationIssuesKey(documentId, periodKey, null),
      queryFn: () => getCalculationIssues(documentId, periodKey, null),
      retry: false,
    })),
    // ✎ Review b11 #3 (item 6): a stable reference — `combine` is not re-run on every render; the result is structurally
    // shared, so `tail`/`months` keep identity (test `useYearUnmatchedRows`).
    combine: dataOfResults,
  });
  const tail = useMemo(() => {
    const map = new Map<number, CalculationIssues>();
    tailMonths.forEach((periodKey, index) => {
      const data = tailData[index];
      if (data !== undefined && data !== null) map.set(periodKey, data);
    });
    return map;
    // `tailMonths` is derived from `cutFrom` and `yearMonths`; `tailData` is structurally shared (`combine`).
  }, [tailData, cutFrom, yearMonths]);
  const months = useMemo(
    () => (enabled ? splitIssuesByMonth(anchorPeriodKey, originals.data, copy.data, activeCopyId, anchorFinishedAt, tail) : []),
    [enabled, anchorPeriodKey, originals.data, copy.data, activeCopyId, anchorFinishedAt, tail],
  );

  // ✎ Review M4 (1): the year query failed — the page falls back to the single-period panel (does not hide problems).
  // A background refetch failure (data already present) is not a failure: we keep the month panels.
  const failedQuery = (query: typeof originals): boolean => query.isError && query.data === undefined;
  return {
    months,
    failed: enabled && (failedQuery(originals) || (activeCopyId !== null && failedQuery(copy))),
    pending: enabled && originals.data === undefined && !originals.isError,
  };
}

/** Data of the month queries beyond the year ceiling (`useQueries.combine`): a module-level function — a stable reference. */
function dataOfResults(results: readonly { readonly data?: CalculationIssues | undefined }[]): (CalculationIssues | null)[] {
  return results.map((result) => result.data ?? null);
}

/** ✎ W15z M4: months with problems of a "year" document; `failed` — the year query failed (no data). */
export interface YearUnmatchedRows {
  readonly months: readonly MonthUnmatchedRows[];
  readonly failed: boolean;
  /** ✎ submitted-months AC-4: the year query is still in flight. */
  readonly pending: boolean;
}
