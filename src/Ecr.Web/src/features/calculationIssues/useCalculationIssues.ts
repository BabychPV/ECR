import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import { calculationIssuesKey, calculationIssuesYearKey, getCalculationIssues, type CalculationIssues } from './api';

/** An invisible document (`404`): no issues are shown for it at all - neither a list nor an error. */
export function isNotFound(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 404;
}

/**
 * Calculation issues of the active sheet: `sheetCopyId` - a copy (`null` - the original).
 *
 * A read request, not a mutation: an error here does not notify globally; the consumer (panel) draws it or silently
 * ignores it (a mark in the tree). `404` is not retried. The page panel and the table tree read the same key -
 * it is one request.
 */
export function useCalculationIssues(
  documentId: number,
  periodKey: number,
  sheetCopyId: number | null,
  enabled: boolean = true,
): UseQueryResult<CalculationIssues> {
  return useQuery({
    queryKey: calculationIssuesKey(documentId, periodKey, sheetCopyId),
    queryFn: () => getCalculationIssues(documentId, periodKey, sheetCopyId),
    enabled,
    retry: (failures, error) => !isNotFound(error) && failures < 1,
  });
}

/**
 * ✎ W15z M4: issues of ALL months of the "year" document's year (`year=true`) — one request on the year anchor; `enabled = false`
 * (another layout or the URL is not yet on the anchor) — no request.
 */
export function useYearCalculationIssues(
  documentId: number,
  anchorPeriodKey: number,
  sheetCopyId: number | null,
  enabled: boolean,
): UseQueryResult<CalculationIssues> {
  return useQuery({
    queryKey: calculationIssuesYearKey(documentId, anchorPeriodKey, sheetCopyId),
    queryFn: () => getCalculationIssues(documentId, anchorPeriodKey, sheetCopyId, true),
    enabled,
    retry: (failures, error) => !isNotFound(error) && failures < 1,
  });
}
