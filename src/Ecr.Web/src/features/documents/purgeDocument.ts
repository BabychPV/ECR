import { useMutation, useQuery, type UseMutationResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { DocumentPurgePreviewDto, PurgeDocumentRequest } from '@/api/types';

/**
 * ✎ 29.11 (document-purge): deleting a document of any state WITH data (only `Project.DeleteWithData`).
 *
 * - `GET /api/v1/documents/{id}/deletion-preview` — what will disappear (counts, months) and what blocks
 *   (`blocker`: archive B69, source event map, or documents that read this one, B80);
 * - `POST /api/v1/documents/{id}/purge` — the typed document key and a required reason.
 *
 * Consumer — `PurgeDocumentModal` ("More" menu of the document page).
 */
export function documentPurgePreviewQuery(documentId: number, enabled: boolean) {
  return {
    queryKey: ['document', documentId, 'deletion-preview'] as const,
    queryFn: () => apiFetch<DocumentPurgePreviewDto>(`/api/v1/documents/${String(documentId)}/deletion-preview`),
    enabled,
    // ⚠ Counts must be fresh at the moment the dialog opens.
    staleTime: 0,
    gcTime: 0,
  };
}

export function useDocumentPurgePreview(documentId: number, enabled: boolean) {
  return useQuery(documentPurgePreviewQuery(documentId, enabled));
}

export function purgeDocument(documentId: number, request: PurgeDocumentRequest): Promise<void> {
  return apiFetch<void>(`/api/v1/documents/${String(documentId)}/purge`, {
    method: 'POST',
    body: JSON.stringify(request),
  });
}

/** Delete mutation. The refusal is shown by the consumer (`meta.handled`). */
export function usePurgeDocument(
  documentId: number,
  onDeleted: () => Promise<void> | void,
): UseMutationResult<void, unknown, PurgeDocumentRequest> {
  return useMutation({
    mutationFn: (request: PurgeDocumentRequest) => purgeDocument(documentId, request),
    meta: { handled: true },
    onSuccess: async () => {
      await onDeleted();
    },
  });
}
