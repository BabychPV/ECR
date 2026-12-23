import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

// Apart from `api.ts`: used only by dialogs of the document (bundle budget).

/**
 * Deletes a draft document (right `Document.Delete`).
 *
 * ⚠ Not a draft (at least one sheet submitted, approved, rejected, or already in
 * approval) — `409` `ECR-DOC-0409`, the reason is in `messageKey`; someone else's — `404`.
 */
export function deleteDocument(documentId: number, confirmLostData = false): Promise<void> {
  // ✎ P-1129-ACCESS (R1): `confirmLostData` — the person saw whose entered data will disappear (owner mode).
  return confirmLostData
    ? apiFetch<void>(`/api/v1/documents/${String(documentId)}?confirmLostData=true`, { method: 'DELETE' })
    : apiFetch<void>(`/api/v1/documents/${String(documentId)}`, { method: 'DELETE' });
}

/** The right under which the server accepts a change of the document business key (FR-3.9). */
export const ChangeDocumentKeyPermission = 'Document.ChangeKey';

/**
 * The longest document business key — a mirror of
 * `ChangeDocumentKeyHandler.MaxKeyLength` (column `doc.Document.BusinessKey`).
 */
export const BusinessKeyMaxLength = 200;

/** Parameters of the document business key change. */
interface ChangeDocumentKeyParams {
  readonly documentId: number;
  /** New key. */
  readonly businessKey: string;
  /** The key the person SEES on screen right now; a mismatch with the current one — `409 rekeyStale`. */
  readonly expectedBusinessKey: string;
  /** Reason; required, goes into the audit. */
  readonly reason: string;
}

/**
 * Changes the document business key (FR-3.9): right `Document.ChangeKey` + a Write
 * grant on the project.
 *
 * ⚠ Key taken — `409` `err.ECR-DOC-0409.rekeyDuplicate`; submitted or
 * approved sheet — `409` `err.ECR-DOC-0409.rekeyLocked`; `expectedBusinessKey`
 * differs from the current one (someone already changed the key) — `409` `err.ECR-DOC-0409.rekeyStale`;
 * empty reason, or key outside 1–200 characters, or equal to the current one — `422`
 * `err.ECR-DOC-0422.rekeyReasonRequired`/`rekeyKeyInvalid`.
 */
export function changeDocumentBusinessKey(params: ChangeDocumentKeyParams): Promise<void> {
  return apiFetch<void>(`/api/v1/documents/${String(params.documentId)}/business-key`, {
    method: 'POST',
    body: JSON.stringify({
      businessKey: params.businessKey,
      expectedBusinessKey: params.expectedBusinessKey,
      reason: params.reason,
    } satisfies components['schemas']['ChangeDocumentKeyRequest']),
  });
}
