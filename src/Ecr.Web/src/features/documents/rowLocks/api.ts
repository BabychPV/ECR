import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * ✎ B75: document row locks and the template version approval mode — API module (lane 1 contract). The screens
 * (the «Lock rows…» dialog, row badge, lock list, view hiding) — a separate client lane.
 */

/** Row lock (dates — project time zone, end inclusive). */
export type RowLockDto = components['schemas']['RowLockDto'];

/** Request body for locking rows. */
export type CreateRowLocksRequest = components['schemas']['CreateRowLocksRequest'];

/** Version approval mode in the response. */
export type TemplateWorkflowModeDto = components['schemas']['TemplateWorkflowModeDto'];

/** Approval mode: with submission and approval or without them. */
export type WorkflowMode = components['schemas']['SetTemplateWorkflowModeRequest']['workflowMode'];

/** Lock cache key — under the document prefix (any document invalidation touches it too). */
export function rowLocksKey(documentId: number, periodKey: number): readonly unknown[] {
  return ['document', documentId, 'row-locks', periodKey];
}

/*
 * ⛔ Addresses are written IN FULL next to `apiFetch` (the `EndpointCoverageTests` guard looks for the literal `/api/v1/…`).
 */

/** `GET /api/v1/documents/{id}/row-locks?periodKey=` — unreleased and unexpired document locks for the period. */
export function getRowLocks(documentId: number, periodKey: number): Promise<RowLockDto[]> {
  return apiFetch<RowLockDto[]>(
    `/api/v1/documents/${String(documentId)}/row-locks?periodKey=${String(periodKey)}`,
  );
}

/** `DELETE /api/v1/documents/{id}/row-locks/{lockId}` — releases a lock. */
export function deleteRowLock(documentId: number, lockId: number): Promise<void> {
  return apiFetch<void>(`/api/v1/documents/${String(documentId)}/row-locks/${String(lockId)}`, {
    method: 'DELETE',
  });
}

/** `PUT /api/v1/template-versions/{id}/workflow-mode` — approval mode of a draft version. */
export function putTemplateWorkflowMode(versionId: number, workflowMode: WorkflowMode): Promise<TemplateWorkflowModeDto> {
  return apiFetch<TemplateWorkflowModeDto>(`/api/v1/template-versions/${String(versionId)}/workflow-mode`, {
    method: 'PUT',
    body: JSON.stringify({ workflowMode }),
  });
}
