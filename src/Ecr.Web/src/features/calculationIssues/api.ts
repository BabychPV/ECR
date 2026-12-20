import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** A row that a methodology rule did not cover (AN-69). Types come from `schema.d.ts`. */
export type CalculationIssue = components['schemas']['CalculationIssueDto'];

/** Current calculation issues of a document for a period and a sheet copy. */
export type CalculationIssues = components['schemas']['CalculationIssuesDto'];

/** What the methodology rules of a table with issues accept (UAT 08.11 b3). */
export type CalculationIssueTableHint = components['schemas']['CalculationIssueTableHintDto'];

/** ✎ C-1 (D-475): a row of the "Formula errors" group (cell, formula, reason, inputs, source). */
export type FormulaErrorIssue = components['schemas']['FormulaErrorIssueDto'];

/** ✎ B80 N4: the source month (HSE400) of an `ApprovedOnly` link that is not approved or was changed after approval. */
export type SourceIssue = components['schemas']['SourceIssueDto'];

/**
 * Cache key of the calculation issues.
 *
 * The key lies UNDER the prefix `['document', id, period]`: a recalculation on completion already resets this prefix
 * (`SheetActions`, `refreshSheetWorkflow`), so the list refreshes without separate wiring. The sheet copy is part of
 * the key: the original and each copy have their own list (`null` - the original).
 */
export const calculationIssuesKey = (documentId: number, periodKey: number, sheetCopyId: number | null) =>
  ['document', documentId, periodKey, 'calculation-issues', sheetCopyId] as const;

/**
 * ✎ W15z M4: key of the issues of ALL months of the "year" document's year (`year=true`) — under the same prefix
 * `['document', id, anchor]`, so a recalculation on completion resets it too.
 */
export const calculationIssuesYearKey = (documentId: number, anchorPeriodKey: number, sheetCopyId: number | null) =>
  ['document', documentId, anchorPeriodKey, 'calculation-issues-year', sheetCopyId] as const;

/**
 * `GET /documents/{id}/calculation-issues` - calculation issues for a period; `sheetCopyId` only for a copy
 * (without it the server returns the sheet original). Right `Document.View`; an invisible document - 404.
 *
 * ✎ W15z M4: `year` — the "year" document (LAND-YEAR L6): issues of all months of the period's year, each with `monthNumber`.
 *
 * The URL is written next to the call (this is how the server-action consumers guard finds it); the query string is built
 * separately so that the path does not end with an interpolation.
 */
export function getCalculationIssues(
  documentId: number,
  periodKey: number,
  sheetCopyId: number | null,
  year = false,
): Promise<CalculationIssues> {
  const query = new URLSearchParams({ periodKey: String(periodKey) });
  if (sheetCopyId !== null) query.set('sheetCopyId', String(sheetCopyId));
  if (year) query.set('year', 'true');

  return apiFetch<CalculationIssues>(`/api/v1/documents/${String(documentId)}/calculation-issues?${query.toString()}`);
}
