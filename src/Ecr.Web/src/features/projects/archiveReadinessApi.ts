import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/**
 * ✎ project-window (stage 7, §10.1–10.2): project year readiness for archive and the "not submitted" action (taking a sheet off
 * the waiting list). Rights are checked by the server (project management and visibility of all documents).
 *
 * ⚠ Types come straight from the schema: there are no handwritten copies of responses here.
 */
export type ArchiveReadinessView = Schemas['ArchiveReadinessView'];
export type ArchivePendingSheet = Schemas['ArchivePendingSheet'];
export type ArchivePendingDocument = Schemas['ArchivePendingDocument'];
export type ArchivePendingDocumentSheet = Schemas['ArchivePendingDocumentSheet'];
export type ArchivePendingDocumentSheets = Schemas['ArchivePendingDocumentSheets'];
export type SheetPeriodWaiverView = Schemas['SheetPeriodWaiverView'];
export type CreateSheetWaiverRequest = Schemas['CreateSheetWaiverRequest'];

/** Key of the project readiness query. */
export function archiveReadinessKey(projectId: number): readonly unknown[] {
  return ['projects', projectId, 'archive-readiness'];
}

/** `GET /api/v1/projects/{id}/archive-readiness`. */
export function fetchArchiveReadiness(projectId: number): Promise<ArchiveReadinessView> {
  return apiFetch<ArchiveReadinessView>(`/api/v1/projects/${String(projectId)}/archive-readiness`);
}

/**
 * Key of the sheets of one "returned for rework" group — under the readiness key: a waiver (readiness invalidation) re-reads the open groups too.
 */
export function archiveDocumentSheetsKey(projectId: number, documentId: number): readonly unknown[] {
  return [...archiveReadinessKey(projectId), 'returned', documentId];
}

/**
 * `GET /api/v1/projects/{id}/archive-readiness/returned/{documentId}` — sheets of a document with months returned for rework,
 * (review #1257: sheets of all documents in one response are megabytes for 200 documents; now — only the open group).
 */
export function fetchArchiveDocumentSheets(projectId: number, documentId: number): Promise<ArchivePendingDocumentSheets> {
  return apiFetch<ArchivePendingDocumentSheets>(
    `/api/v1/projects/${String(projectId)}/archive-readiness/returned/${String(documentId)}`,
  );
}

/**
 * `POST /api/v1/projects/{id}/sheet-waivers` — "not submitted". A submitted or approved sheet — 409
 * `waiverSubmittedOrApproved`; such a waiver already exists — 409 `waiverExists`; an empty reason — 422.
 */
export function createSheetWaiver(projectId: number, request: CreateSheetWaiverRequest): Promise<SheetPeriodWaiverView> {
  return apiFetch<SheetPeriodWaiverView>(`/api/v1/projects/${String(projectId)}/sheet-waivers`, {
    method: 'POST',
    body: JSON.stringify(request satisfies CreateSheetWaiverRequest),
  });
}

/** `DELETE /api/v1/projects/{id}/sheet-waivers/{waiverId}` — the sheet is expected again. */
export function revokeSheetWaiver(projectId: number, waiverId: number): Promise<unknown> {
  return apiFetch(`/api/v1/projects/${String(projectId)}/sheet-waivers/${String(waiverId)}`, { method: 'DELETE' });
}

/** Waiver scope in the dialog. */
export type WaiverScope = 'sheetMonth' | 'sheetYear' | 'documentMonth' | 'documentYear';

/** Request body by the chosen scope: sheet/document × month/year. */
export function waiverRequest(sheet: ArchivePendingSheet, scope: WaiverScope, reason: string): CreateSheetWaiverRequest {
  return {
    documentId: sheet.documentId,
    documentSheetId: scope === 'sheetMonth' || scope === 'sheetYear' ? sheet.documentSheetId : null,
    periodKey: scope === 'sheetMonth' || scope === 'documentMonth' ? sheet.periodKey : null,
    reason: reason.trim(),
  };
}
