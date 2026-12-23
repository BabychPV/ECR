import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { getPermitHistory, permitHistoryKey, type DocumentPermitHistory } from './api';

/**
 * Feature (j) P3: the document's permit history for the period (one request for every grid of the page — same key).
 */
export function usePermitHistory(
  documentId: number,
  periodKey: number,
  enabled = true,
): UseQueryResult<DocumentPermitHistory> {
  return useQuery({
    queryKey: permitHistoryKey(documentId, periodKey),
    queryFn: () => getPermitHistory(documentId, periodKey),
    enabled,
  });
}
