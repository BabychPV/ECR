import { apiEnqueue, apiFetch, EcrApiError, type AcceptedJob } from '@/api/client';
import type { components } from '@/api/schema';

/** "Calculation results" summary for a year (`GET /documents/{id}/calculation-results/year/summary`). */
export type CalculationYearSummary = components['schemas']['CalculationYearSummaryDto'];
export type CalculationYearTable = components['schemas']['CalculationYearTableSummaryDto'];
export type CalculationYearMonth = components['schemas']['CalculationYearMonthDto'];
/** A page of table outputs (`GET …/year/rows`): row indexes — into the lists of THIS page. */
export type CalculationYearRows = components['schemas']['CalculationYearRowsDto'];
export type CalculationYearRow = components['schemas']['CalculationYearRowDto'];
export type CalculationYearEquipment = components['schemas']['CalculationYearEquipmentDto'];
export type CalculationYearMethodology = components['schemas']['CalculationYearMethodologyDto'];
export type CalculationYearSubstance = components['schemas']['CalculationYearSubstanceDto'];
export type CalculationYearUnit = components['schemas']['CalculationYearUnitDto'];
export type CalculationYearColumn = components['schemas']['CalculationYearColumnDto'];
export type CalculationYearExportRequest = components['schemas']['CalculationYearExportRequest'];

/** Export workbook layout. */
export type ExportLayout = 'pivot' | 'long';

/** Table row page size. */
export const PageSize = 200;

/** Screen filters — the same as on the server (`CalculationYearFilter`). */
export interface ResultFilters {
  readonly query: string;
  /** `sheetDefId` (as a string) or empty. */
  readonly sheet: string;
  /** Methodology code; `formula` — template formulas; empty — all. */
  readonly methodology: string;
  /** Substance code or empty. */
  readonly substance: string;
  readonly problemsOnly: boolean;
}

export const NoFilters: ResultFilters = { query: '', sheet: '', methodology: '', substance: '', problemsOnly: false };

/** The "methodology" code for template formulas in the filter. */
export const FormulaMethodology = 'formula';

/** Whether the filters cut anything off. */
export function isFiltered(filters: ResultFilters): boolean {
  return filters.query.trim() !== '' || filters.sheet !== '' || filters.methodology !== '' || filters.substance !== '' || filters.problemsOnly;
}

/** Query parameters from the filters (empty ones are not passed — the same cache key, the same URL). */
export function filterParams(filters: ResultFilters): URLSearchParams {
  const params = new URLSearchParams();
  if (filters.query.trim() !== '') params.set('q', filters.query.trim());
  if (filters.sheet !== '') params.set('sheet', filters.sheet);
  if (filters.methodology !== '') params.set('methodology', filters.methodology);
  if (filters.substance !== '') params.set('substance', filters.substance);
  if (filters.problemsOnly) params.set('problems', 'true');
  return params;
}

// ⚠ URLs as full literals (the EndpointCoverageTests guard looks for the path from `/api/v1` to the end of the template string).

/** Summary: months, tables with counters, filter options — without numbers (kilobytes even for Land). */
export function fetchCalculationYearSummary(
  documentId: number,
  year: number,
  filters: ResultFilters,
): Promise<CalculationYearSummary> {
  const params = filterParams(filters);
  params.set('year', String(year));
  return apiFetch<CalculationYearSummary>(
    `/api/v1/documents/${String(documentId)}/calculation-results/year/summary?${params.toString()}`,
  );
}

/**
 * A page of outputs of table `table` (key from the summary) after cursor `cursor` (`nextCursor` of the previous page;
 * `null` — the first). ⚠ A cursor issued before a recalculation or with different filters is rejected by the server with 422 — the table is then read
 * from the first page (`isStaleCursor`).
 */
export function fetchCalculationYearRows(
  documentId: number,
  year: number,
  table: string,
  filters: ResultFilters,
  cursor: string | null,
): Promise<CalculationYearRows> {
  const params = filterParams(filters);
  params.set('year', String(year));
  params.set('table', table);
  if (cursor !== null) params.set('cursor', cursor);
  params.set('limit', String(PageSize));
  return apiFetch<CalculationYearRows>(
    `/api/v1/documents/${String(documentId)}/calculation-results/year/rows?${params.toString()}`,
  );
}

/** Whether a page refusal is a cursor issued from another row set (422 on a request with a cursor): read the table from the start. */
export function isStaleCursor(error: unknown, cursor: string | null): boolean {
  return cursor !== null && error instanceof EcrApiError && error.problem.status === 422;
}

/**
 * Queues the overview workbook; the file is picked up by the same `GET …/export/{exportId}` as the document workbook.
 * "As filtered" — the same filters as on screen (the server applies them to the whole document).
 */
export function enqueueCalculationYearExport(
  documentId: number,
  year: number,
  layout: ExportLayout,
  language: string,
  filters: ResultFilters | null,
): Promise<AcceptedJob> {
  const sheet = filters === null || filters.sheet === '' ? null : Number(filters.sheet);
  const request: CalculationYearExportRequest = {
    year,
    layout,
    language,
    filtered: filters !== null,
    query: filters === null || filters.query.trim() === '' ? null : filters.query.trim(),
    sheet,
    methodology: filters === null || filters.methodology === '' ? null : filters.methodology,
    substance: filters === null || filters.substance === '' ? null : filters.substance,
    problemsOnly: filters?.problemsOnly ?? false,
  };
  return apiEnqueue(`/api/v1/documents/${String(documentId)}/calculation-results/year/export`, request);
}

/** URL of the finished workbook (the same route as the document export). */
export function exportDownloadHref(documentId: number, exportId: string): string {
  return `/api/v1/documents/${String(documentId)}/export/${encodeURIComponent(exportId)}`;
}
