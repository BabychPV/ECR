import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import type { CreateRowRequest, RowKeyResponse } from '@/api/types';
import { hasText, t } from '@/shared/i18n';
import { showApiError, showErrorText } from '@/shared/ui/notify';
import { denyText } from './permissions';
import { afterSaved } from './afterSaved';
import { tellRowsLeftOut } from './gridPieces';
import { refreshAfterDataChange } from './refreshAfterDataChange';
import { followRecalculation } from './useCellPatch';

/**
 * The text of an add-row denial by permission (`403 ECR-ACCS-0403.addRowDenied`) - the reason in the
 * interface language, not a raw code ("InsufficientGrantLevel", D9 of the Land acceptance 12.10).
 *
 * ⚠ The server puts only the reason name (`EditDenyReason`) into `reason`; the text is taken by the catalog by the same
 * `deny.<Reason>` as the grey-cell hint (`denyText`). Unknown reason or no key - `null`,
 * and the denial is shown by the ordinary `showApiError`.
 */
export function addRowDenialText(error: unknown): string | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== 'ECR-ACCS-0403') return null;

  const extensions = error.problem.extensions2 ?? {};
  const reason = extensions['reason'];
  if (extensions['messageKey'] !== 'err.ECR-ACCS-0403.addRowDenied' || typeof reason !== 'string') return null;
  if (!hasText('err.ECR-ACCS-0403.addRowDenied')) return null;

  const text = denyText(reason);
  if (text === null) return null;

  return t('err.ECR-ACCS-0403.addRowDenied', { reason: text.replace(/\.+$/, '') });
}

function showAddRowError(error: unknown): void {
  const text = addRowDenialText(error);
  if (text === null) {
    showApiError(error);
    return;
  }

  showErrorText(text);
}

/** How many times adding a row is retried precisely after a transient busy state (Y7-03). */
export const AddRowBusyRetries = 2;

/**
 * Whether to retry adding a row (Y7-03, client part).
 *
 * ⛔ Adding a row takes the shared sheet lock, like saving cells: while the sheet is being submitted,
 * the server answers `409 ECR-DOC-4091 sheetBeingSubmitted` and writes NOTHING. For cells such a failure
 * is retried by autosave (`scheduleBusyRetry`), while the "Add row" button stayed without a retry: the person saw
 * a red toast for a denial that passes by itself in seconds.
 *
 * ⚠ Only `isTransientBusy` (nothing was written, retry is safe): `ECR-ROW-0409` (row ceiling, duplicate
 * key) and the other 4xx are not cured by repetition and are not retried.
 */
export function shouldRetryAddRow(failureCount: number, error: unknown): boolean {
  return error instanceof EcrApiError && error.isTransientBusy && failureCount < AddRowBusyRetries;
}

/** Delay before a retry: not less than the server's `Retry-After`, otherwise 1 s, 2 s. */
export function addRowRetryDelayMs(failureCount: number, error: unknown): number {
  const advised = error instanceof EcrApiError ? (error.problem.retryAfterSeconds ?? 0) * 1000 : 0;

  return Math.max(advised, 1000 * 2 ** failureCount);
}

/**
 * Adding a row to a dynamic table (`FR-3.2`).
 *
 * ⛔ Before the audit of this action there was no UI for it at all: the endpoint existed and
 * worked, but a dynamic table stayed empty forever - nobody
 * could add a row to it (`A7-39`).
 *
 * ⚠ The key is not set: the server issues a GUID in `N` format. Asking the
 * user for a key would mean handing over the row identity that
 * formulas and audit refer to.
 */
export function useAddRow(
  documentId: number,
  tableInstanceId: number,
  onAdded: (rowKey: string) => void,
  periodKey: number,
) {
  const queryClient = useQueryClient();

  return useMutation({
    // F381: version of the columns on the screen at the click - a repeat after «busy» says the same one.
    mutationFn: (shownVersion: number | null | undefined | void) =>
      apiFetch<RowKeyResponse>(`/api/v1/documents/${documentId}/rows`, {
        method: 'POST',
        body: JSON.stringify({ tableInstanceId, rowKey: null, templateVersionId: shownVersion ?? null } satisfies CreateRowRequest),
      }),
    // ✎ SHEETNAME (debt 09.11): a new row with a SHEETNAME() column gets a formula task - the grid follows it
    // by the same path as after PATCH/delete (`followRecalculation`), and updates the slice when the name is computed.
    onSuccess: (response) => {
      // ⛔ F58: an error thrown here would be shown as the server's refusal of a row it has already written.
      afterSaved(queryClient, { tableInstanceId, periodKey }, [
        () => void refreshAfterDataChange(queryClient, documentId, { kind: 'input', periodKey }),
        () => {
          const jobId = response.recalculationJobId;
          if (typeof jobId === 'string' && jobId.length > 0) {
            followRecalculation(queryClient, jobId, documentId, periodKey);
          }
        },
        () => onAdded(response.rowKey),
        () => void tellRowsLeftOut(response.leftOut, tableInstanceId),
      ]);
    },
    retry: shouldRetryAddRow,
    retryDelay: addRowRetryDelayMs,

    // ⚠ The row ceiling and a duplicate key arrive as `ECR-ROW-0409` with a number in
    // the text: "the limit of dynamic table rows has been reached: 200". This is something the
    // person can understand and agree with, unlike "failed".
    onError: showAddRowError,
  });
}
