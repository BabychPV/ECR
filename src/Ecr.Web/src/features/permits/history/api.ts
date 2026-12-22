import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import type { DocumentPermitHistory } from './permitHistoryRead';

export { getPermitHistory, permitHistoryKey, type DocumentPermitHistory } from './permitHistoryRead';

/** Permit history of one row's permit cell, with the months still to split. */
export type RowPermitHistory = components['schemas']['RowPermitHistoryDto'];

/** Permit history of one header field. */
export type HeaderPermitHistory = components['schemas']['HeaderPermitHistoryDto'];

/** Body: add a permit to a row from a date (j1). */
export type AddRowPermitRequest = components['schemas']['AddRowPermitRequest'];

/** Body: undo the latest permit added to a row. */
export type UndoRowPermitRequest = components['schemas']['UndoRowPermitRequest'];

/** Body: add a permit to a header field from a date (jh1; Ship 1 — the 1st of a month). */
export type AddHeaderPermitRequest = components['schemas']['AddHeaderPermitRequest'];

/** Body: undo the latest permit added to a header field. */
export type UndoHeaderPermitRequest = components['schemas']['UndoHeaderPermitRequest'];

/** Body: the parts of month cells shared by two permits (j2/jh3; typed by the user, partial save allowed). */
export type SaveCellSplitsRequest = components['schemas']['SaveCellSplitsRequest'];

/** `PUT /api/v1/documents/{id}/permit-history/splits` — saves month parts; a fully split cell gets the total. */
export function saveCellSplits(documentId: number, body: SaveCellSplitsRequest): Promise<DocumentPermitHistory> {
  return apiFetch<DocumentPermitHistory>(`/api/v1/documents/${String(documentId)}/permit-history/splits`, {
    method: 'PUT',
    body: JSON.stringify(body),
  });
}

/*
 * ⛔ Addresses written IN FULL next to `apiFetch` (the `EndpointCoverageTests` guard looks for the `/api/v1/…` literal).
 */

/** `POST /api/v1/documents/{id}/permit-history/rows` — adds a permit to a row from a date. */
export function addRowPermit(documentId: number, body: AddRowPermitRequest): Promise<RowPermitHistory> {
  return apiFetch<RowPermitHistory>(`/api/v1/documents/${String(documentId)}/permit-history/rows`, {
    method: 'POST',
    body: JSON.stringify(body),
  });
}

/** `POST /api/v1/documents/{id}/permit-history/rows/undo` — undoes the latest permit added to a row. */
export function undoRowPermit(documentId: number, body: UndoRowPermitRequest): Promise<RowPermitHistory> {
  return apiFetch<RowPermitHistory>(`/api/v1/documents/${String(documentId)}/permit-history/rows/undo`, {
    method: 'POST',
    body: JSON.stringify(body),
  });
}

/** `POST /api/v1/documents/{id}/permit-history/header` — adds a permit to a header field from a date. */
export function addHeaderPermit(documentId: number, body: AddHeaderPermitRequest): Promise<HeaderPermitHistory> {
  return apiFetch<HeaderPermitHistory>(`/api/v1/documents/${String(documentId)}/permit-history/header`, {
    method: 'POST',
    body: JSON.stringify(body),
  });
}

/** `POST /api/v1/documents/{id}/permit-history/header/undo` — undoes the latest permit added to a header field. */
export function undoHeaderPermit(documentId: number, body: UndoHeaderPermitRequest): Promise<HeaderPermitHistory> {
  return apiFetch<HeaderPermitHistory>(`/api/v1/documents/${String(documentId)}/permit-history/header/undo`, {
    method: 'POST',
    body: JSON.stringify(body),
  });
}
