import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** State "closed month reopened only for this document" (acceptance 08.11 (i)). */
export type DocumentPeriodReopenState = components['schemas']['DocumentPeriodReopenState'];

/** Active exception of a document for a month. */
export type DocumentPeriodReopenView = components['schemas']['DocumentPeriodReopenView'];

/** Reopen request body. */
export type OpenDocumentPeriodReopenRequest = components['schemas']['OpenDocumentPeriodReopenRequest'];

/**
 * State cache key — under the document prefix (`queryKeys.document.ofDocument`), so any invalidation of the document
 * (submission, import, reopen) also affects it. The third element is a string, so as not to collide with `['document', id, period]`.
 */
export function periodReopenKey(documentId: number, periodKey: number): readonly unknown[] {
  return ['document', documentId, 'period-reopen', periodKey];
}

/*
 * ⛔ Addresses are written IN FULL next to `apiFetch` (the `EndpointCoverageTests` guard looks for the literal `/api/v1/…`).
 */

/** `GET /api/v1/documents/{id}/period-reopen?periodKey=` — month state for the document. */
export function getDocumentPeriodReopen(documentId: number, periodKey: number): Promise<DocumentPeriodReopenState> {
  return apiFetch<DocumentPeriodReopenState>(
    `/api/v1/documents/${String(documentId)}/period-reopen?periodKey=${String(periodKey)}`,
  );
}

/** `POST /api/v1/documents/{id}/period-reopen` — reopens a closed month only for this document. */
export function postDocumentPeriodReopen(
  documentId: number,
  body: OpenDocumentPeriodReopenRequest,
): Promise<DocumentPeriodReopenView> {
  return apiFetch<DocumentPeriodReopenView>(`/api/v1/documents/${String(documentId)}/period-reopen`, {
    method: 'POST',
    body: JSON.stringify(body),
  });
}

/** Active exceptions of the visible documents of the project and whether the caller may close them (Periods tab, acceptance i4). */
export type ProjectDocumentReopens = components['schemas']['ProjectDocumentReopens'];

/** One active exception of a project document. */
export type ProjectDocumentReopenItem = components['schemas']['ProjectDocumentReopenItem'];

/** Cache key of the project exceptions list — next to the calendar `['periods', projectId]`. */
export function projectDocumentReopensKey(projectId: number): readonly unknown[] {
  return ['periods', projectId, 'document-reopens'];
}

/** `GET /api/v1/projects/{id}/document-reopens` — active exceptions of the visible documents of the project. */
export function getProjectDocumentReopens(projectId: number): Promise<ProjectDocumentReopens> {
  return apiFetch<ProjectDocumentReopens>(`/api/v1/projects/${String(projectId)}/document-reopens`);
}

/** `DELETE /api/v1/documents/{id}/period-reopen?periodKey=` — "Close now": closes the exception before the deadline. */
export function closeDocumentPeriodReopen(documentId: number, periodKey: number): Promise<void> {
  return apiFetch<void>(`/api/v1/documents/${String(documentId)}/period-reopen?periodKey=${String(periodKey)}`, {
    method: 'DELETE',
  });
}
