import { useMutation, useQuery, type UseMutationResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { DocumentPurgePreviewDto, PurgeDocumentRequest } from '@/api/types';

/**
 * ✎ 29.11 (document-purge): видалення документа будь-якого стану З ДАНИМИ (лише `Project.DeleteWithData`).
 *
 * - `GET /api/v1/documents/{id}/deletion-preview` — що зникне (кількості, місяці) і що заважає
 *   (`blocker`: архів B69, мапа подій джерела або документи, що читають цей, B80);
 * - `POST /api/v1/documents/{id}/purge` — набраний ключ документа і обов'язкова причина.
 *
 * Споживач — `PurgeDocumentModal` (меню «More» сторінки документа).
 */
export function documentPurgePreviewQuery(documentId: number, enabled: boolean) {
  return {
    queryKey: ['document', documentId, 'deletion-preview'] as const,
    queryFn: () => apiFetch<DocumentPurgePreviewDto>(`/api/v1/documents/${String(documentId)}/deletion-preview`),
    enabled,
    // ⚠ Кількості мають бути свіжими на момент відкриття діалогу.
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

/** Мутація видалення. Відмову показує споживач (`meta.handled`). */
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
