import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { DeleteRowResponse, RowDto } from '@/api/types';
import { showApiError } from '@/shared/ui/notify';
import { addRowRetryDelayMs, shouldRetryAddRow } from './useAddRow';
import { afterSaved } from './afterSaved';
import { refreshAfterDataChange } from './refreshAfterDataChange';
import { followRecalculation } from './useCellPatch';

/**
 * Whether this row can be deleted from the interface (D3-A).
 *
 * ⛔ Only rows added by the user: the server returns `rowKind` = the table mode (`Dynamic` / `Mixed`) for
 * a row with no description in the template and the description's `rowKind` (`Item`, `Group`…) for a template row. This is a hint for the button, not
 * protection: the server refuses a template row anyway with `409 ECR-ROW-0409`.
 */
export function isDeletableRow(row: Pick<RowDto, 'rowKind'> | undefined): boolean {
  return row !== undefined && (row.rowKind === 'Dynamic' || row.rowKind === 'Mixed');
}

/**
 * Soft delete of a dynamic table row (`D3-A`).
 *
 * ⚠ Retry is the same policy as in `useAddRow`: only the transient `409 sheetBeingSubmitted` (nothing
 * was written). A "template row / submitted / no rights" refusal is not cured by retry and is shown as is.
 *
 * ⚠ Recalculation: deletion changes the column totals, so the response carries `recalculationJobId`, and the grid
 * follows it the same way as for PATCH (`followRecalculation`) — without re-requesting the slice on every
 * poll.
 */
export function useDeleteRow(
  documentId: number,
  tableInstanceId: number,
  periodKey: number,
  onDeleted: () => void,
) {
  const queryClient = useQueryClient();

  return useMutation({
    // F381: with the version of the columns on the screen at the click - a repeat after «busy» says the same one.
    mutationFn: ({ rowKey, shownVersion }: { readonly rowKey: string; readonly shownVersion?: number | null | undefined }) =>
      apiFetch<DeleteRowResponse>(
        `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/rows/${encodeURIComponent(rowKey)}` +
          (shownVersion == null ? '' : `?templateVersionId=${String(shownVersion)}`),
        { method: 'DELETE' },
      ),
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
        () => onDeleted(),
      ]);
    },
    retry: shouldRetryAddRow,
    retryDelay: addRowRetryDelayMs,
    onError: showApiError,
  });
}
