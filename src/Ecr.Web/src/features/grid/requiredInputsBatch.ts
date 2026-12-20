import type { QueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { getRequiredInputs, requiredInputsKey, type RequiredInputs } from './requiredInputsServer';

export type DocumentRequiredInputs = components['schemas']['DocumentRequiredInputsDto'];

/**
 * ✎ perf-missing-inputs-panel: the list of ALL tables of the document for the period in one request. The same prefix
 * `['required-inputs', documentId]` as in the table - `refreshAllRequiredInputs` (requiredInputsServer) re-reads it too.
 */
export const documentRequiredInputsKey = (documentId: number, periodKey: number) =>
  ['required-inputs', documentId, 'period', periodKey] as const;

/**
 * ✎ perf-missing-inputs-panel: the table's list - from the list of ALL document tables for the period
 * (`GET /documents/{id}/required-inputs?periodKey=`): sheet table requests that start together get ONE shared
 * document request (`fetchQuery` of the same key), not a request per table (doc 96: before, ~83 per period). A response without
 * the expected shape (older server, stub) or without the table - `null`: "not checked", not a page failure.
 * Only the table invalidated (its row saved - `refreshRequiredInputsAfterSave`) - the table's own request, not the whole document;
 * the document invalidated too (`refreshAllRequiredInputs`) - again one shared document request.
 */
export function getRequiredInputsFromDocument(
  queryClient: QueryClient,
  documentId: number,
  periodKey: number,
  tableInstanceId: number,
): Promise<RequiredInputs | null> {
  const documentKey = documentRequiredInputsKey(documentId, periodKey);
  if (
    queryClient.getQueryState(requiredInputsKey(documentId, tableInstanceId))?.isInvalidated === true &&
    queryClient.getQueryState(documentKey)?.isInvalidated !== true
  ) {
    return getRequiredInputs(documentId, tableInstanceId);
  }
  return queryClient
    .fetchQuery({
      queryKey: documentKey,
      queryFn: () =>
        apiFetch<DocumentRequiredInputs>(`/api/v1/documents/${String(documentId)}/required-inputs?periodKey=${String(periodKey)}`),
      staleTime: 30_000,
      // The document list lives while the document is open: otherwise "re-read all" after idling would go table by table.
      gcTime: 3_600_000,
      retry: false,
    })
    .then((data) => (Array.isArray(data.tables) ? data.tables.find((table) => table.tableInstanceId === tableInstanceId) : null) ?? null);
}
