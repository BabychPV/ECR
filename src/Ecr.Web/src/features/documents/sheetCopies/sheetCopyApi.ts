import { apiFetch } from '@/api/client';
import type { RenameSheetGroupRequest, SheetCopyCreated } from '@/api/types';

/**
 * Calls for document sheet copies (types — from `schema.d.ts`).
 *
 * ⚠ Addresses are written IN FULL next to the call — that is how the server-action consumer guard finds them.
 */

/** Creates a sheet copy; returns only the copy Id (`sheetCopyId`) and its number in the group — tables are re-read. */
export function createSheetCopy(documentId: number, sheetDefId: number): Promise<SheetCopyCreated> {
  return apiFetch<SheetCopyCreated>(
    `/api/v1/documents/${String(documentId)}/sheets/${String(sheetDefId)}/copies`,
    { method: 'POST' },
  );
}

/** Renames a sheet group (the original and all copies). */
export function renameSheetGroup(
  documentId: number,
  sheetDefId: number,
  request: RenameSheetGroupRequest,
): Promise<void> {
  return apiFetch<void>(`/api/v1/documents/${String(documentId)}/sheets/${String(sheetDefId)}/name`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

/** Deletes a copy; the server refuses (409) for the original and a submitted copy. */
export function deleteSheetCopy(documentId: number, sheetCopyId: number): Promise<void> {
  return apiFetch<void>(`/api/v1/documents/${String(documentId)}/sheet-copies/${String(sheetCopyId)}`, {
    method: 'DELETE',
  });
}
