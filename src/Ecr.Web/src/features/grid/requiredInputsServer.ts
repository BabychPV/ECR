import type { QueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * ✎ DOCUX L6 client (doc-ux-server contract): empty required methodology inputs of a table — from the SERVER, across ALL rows
 * (including those the person did not edit), and for tables not yet mounted by scrolling. The grid model (`needsInput.ts`) stays
 * for instant feedback while typing; this list is the truth for the counter, F8 and "Submit".
 */
export type RequiredInputs = components['schemas']['RequiredInputsDto'];
export type RequiredInputCellDto = components['schemas']['RequiredInputCellDto'];

export const requiredInputsKey = (documentId: number, tableInstanceId: number) =>
  ['required-inputs', documentId, tableInstanceId] as const;

/** `GET /documents/{id}/tables/{tableInstanceId}/required-inputs`. */
export function getRequiredInputs(documentId: number, tableInstanceId: number): Promise<RequiredInputs> {
  return apiFetch<RequiredInputs>(`/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/required-inputs`);
}

/**
 * After saving rows: re-read the table's list if the saved row is in it (the requirement was filled). Other
 * saves do not trigger a request — autosave does not pay for the list on every edit.
 */
export function refreshRequiredInputsAfterSave(
  queryClient: QueryClient,
  documentId: number,
  tableInstanceId: number,
  rowKeys: readonly string[],
  columnCodes: readonly string[] = [],
): void {
  const key = requiredInputsKey(documentId, tableInstanceId);
  const cached = queryClient.getQueryData<RequiredInputs | null>(key);
  // ⛔ `null` - the document list was read before this table was there (a sheet copy just added): nothing to re-read, and a throw
  // here would tell a saved value as refused.
  if (cached === undefined || cached === null) return;
  const saved = new Set(rowKeys);
  // ✎ R3 row-active-condition F2 (AC-5): a status change (Running ↔ Inactive) changes WHETHER the row counts — the list
  // is re-read at once, even if the row was not in it (Inactive → Running brings back "Required" without a manual Refresh).
  const exclusion = new Set(cached.exclusionColumns ?? []);
  if (cached.cells.some((cell) => saved.has(cell.rowKey)) || columnCodes.some((code) => exclusion.has(code))) {
    void queryClient.invalidateQueries({ queryKey: key, exact: true });
  }
}

/** Submit refusal because of empty required inputs (`ECR-SUB-4221` validationBlocked / `ECR-CALC-0437`). */
export function isRequiredInputsRefusal(error: unknown): boolean {
  if (!(error instanceof EcrApiError)) return false;
  const code = error.problem.errorCode;
  const messageKey = error.problem.extensions2?.['messageKey'];

  return code === 'ECR-CALC-0437' || (code === 'ECR-SUB-4221' && typeof messageKey === 'string' && messageKey.includes('validationBlocked'));
}

/** Re-read the lists of all tables of the document (after the server refused the submit). */
export function refreshAllRequiredInputs(queryClient: QueryClient, documentId: number): Promise<void> {
  return queryClient.invalidateQueries({ queryKey: ['required-inputs', documentId] });
}
