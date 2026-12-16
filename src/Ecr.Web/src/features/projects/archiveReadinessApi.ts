import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/**
 * ✎ project-window (етап 7, §10.1–10.2): готовність року проєкту до архіву і дія «не подається» (зняття аркуша з
 * очікування). Права перевіряє сервер (керування проєктом і видимість усіх документів).
 *
 * ⚠ Типи — прямо зі схеми: рукописних копій відповідей тут немає.
 */
export type ArchiveReadinessView = Schemas['ArchiveReadinessView'];
export type ArchivePendingSheet = Schemas['ArchivePendingSheet'];
export type ArchivePendingDocument = Schemas['ArchivePendingDocument'];
export type ArchivePendingDocumentSheet = Schemas['ArchivePendingDocumentSheet'];
export type ArchivePendingDocumentSheets = Schemas['ArchivePendingDocumentSheets'];
export type SheetPeriodWaiverView = Schemas['SheetPeriodWaiverView'];
export type CreateSheetWaiverRequest = Schemas['CreateSheetWaiverRequest'];

/** Ключ запиту готовності проєкту. */
export function archiveReadinessKey(projectId: number): readonly unknown[] {
  return ['projects', projectId, 'archive-readiness'];
}

/** `GET /api/v1/projects/{id}/archive-readiness`. */
export function fetchArchiveReadiness(projectId: number): Promise<ArchiveReadinessView> {
  return apiFetch<ArchiveReadinessView>(`/api/v1/projects/${String(projectId)}/archive-readiness`);
}

/**
 * Ключ аркушів однієї групи «повернуто на доопрацювання» — під ключем готовності: зняття (інвалідація готовності) перечитує й відкриті групи.
 */
export function archiveDocumentSheetsKey(projectId: number, documentId: number): readonly unknown[] {
  return [...archiveReadinessKey(projectId), 'returned', documentId];
}

/**
 * `GET /api/v1/projects/{id}/archive-readiness/returned/{documentId}` — аркуші документа з місяцями, повернутими на доопрацювання,
 * (огляд #1257: аркуші всіх документів в одній відповіді — мегабайти на 200 документів; тепер — лише відкрита група).
 */
export function fetchArchiveDocumentSheets(projectId: number, documentId: number): Promise<ArchivePendingDocumentSheets> {
  return apiFetch<ArchivePendingDocumentSheets>(
    `/api/v1/projects/${String(projectId)}/archive-readiness/returned/${String(documentId)}`,
  );
}

/**
 * `POST /api/v1/projects/{id}/sheet-waivers` — «не подається». Поданий чи погоджений аркуш — 409
 * `waiverSubmittedOrApproved`; таке зняття вже є — 409 `waiverExists`; порожня причина — 422.
 */
export function createSheetWaiver(projectId: number, request: CreateSheetWaiverRequest): Promise<SheetPeriodWaiverView> {
  return apiFetch<SheetPeriodWaiverView>(`/api/v1/projects/${String(projectId)}/sheet-waivers`, {
    method: 'POST',
    body: JSON.stringify(request satisfies CreateSheetWaiverRequest),
  });
}

/** `DELETE /api/v1/projects/{id}/sheet-waivers/{waiverId}` — аркуш знову очікується. */
export function revokeSheetWaiver(projectId: number, waiverId: number): Promise<unknown> {
  return apiFetch(`/api/v1/projects/${String(projectId)}/sheet-waivers/${String(waiverId)}`, { method: 'DELETE' });
}

/** Обсяг зняття в діалозі. */
export type WaiverScope = 'sheetMonth' | 'sheetYear' | 'documentMonth' | 'documentYear';

/** Тіло запиту за обраним обсягом: аркуш/документ × місяць/рік. */
export function waiverRequest(sheet: ArchivePendingSheet, scope: WaiverScope, reason: string): CreateSheetWaiverRequest {
  return {
    documentId: sheet.documentId,
    documentSheetId: scope === 'sheetMonth' || scope === 'sheetYear' ? sheet.documentSheetId : null,
    periodKey: scope === 'sheetMonth' || scope === 'documentMonth' ? sheet.periodKey : null,
    reason: reason.trim(),
  };
}
