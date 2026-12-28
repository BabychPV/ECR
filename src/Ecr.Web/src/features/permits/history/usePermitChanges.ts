import { useMutation, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import { ensureRows } from '@/features/grid/paging/pagedRows';
import type { PendingEdit } from '@/features/grid/cellPatchRequest';
import { cellKey, discardPendingEdit, pendingRejections, wasSent } from '@/features/grid/pendingStore';
import { refreshAfterDataChange } from '@/features/grid/refreshAfterDataChange';
import { invalidateSlices } from '@/features/grid/sliceCache';
import {
  addHeaderPermit,
  addRowPermit,
  permitHistoryKey,
  saveCellSplits,
  undoHeaderPermit,
  undoRowPermit,
  type AddHeaderPermitRequest,
  type AddRowPermitRequest,
  type UndoHeaderPermitRequest,
  type SaveCellSplitsRequest,
  type UndoRowPermitRequest,
} from './api';

// Apart from `usePermitHistory.ts`: the grid reads the history, the changes are made in the inspector (bundle budget).

/**
 * After a permit is added/undone or a month is split: the history, the cell values (the split writes the total), the
 * table status and the validation of the document change — the document prefix (history, status, validation) and the
 * table slices of the document for the period are refetched.
 */
export async function refreshAfterPermitChange(
  queryClient: QueryClient,
  documentId: number,
  periodKey: number,
): Promise<void> {
  await Promise.all([
    refreshAfterDataChange(queryClient, documentId, { kind: 'document' }),
    // ⛔ W-5 (audit 2026-11): targeted (`CL-02`/`C1-01`) — the visible slices of the document for the period are
    // refetched; hidden mounted grids («one table» mode) and the rest only become stale (read again when shown/mounted).
    // `slices.all()` refetched every mounted grid (on Land up to 5.8 MB each).
    invalidateSlices(queryClient, { documentId, periodKey }),
    // F13 p223 (1): the server re-ran the stored check — the page's Issues (`DocumentPage`) are read again.
    queryClient.invalidateQueries({ queryKey: ['validation', documentId] }),
  ]);
}

/** j1: add a permit to a row from a date. The refusal is shown in the form itself (`handled`). */
export function useAddRowPermit(documentId: number, periodKey: number) {
  const queryClient = useQueryClient();

  return useMutation({
    meta: { handled: true },
    mutationFn: (body: AddRowPermitRequest) => addRowPermit(documentId, body),
    onSuccess: () => {
      void refreshAfterPermitChange(queryClient, documentId, periodKey);
    },
  });
}

/** j1b: undo the latest permit added to a row. The refusal is shown next to the button (`handled`). */
export function useUndoRowPermit(documentId: number, periodKey: number) {
  const queryClient = useQueryClient();

  return useMutation({
    meta: { handled: true },
    mutationFn: (body: UndoRowPermitRequest) => undoRowPermit(documentId, body),
    onSuccess: () => {
      void refreshAfterPermitChange(queryClient, documentId, periodKey);
    },
  });
}

/** jh1: add a permit to a header field from a date. The refusal is shown in the form itself (`handled`). */
export function useAddHeaderPermit(documentId: number) {
  const queryClient = useQueryClient();

  return useMutation({
    meta: { handled: true },
    mutationFn: (body: AddHeaderPermitRequest) => addHeaderPermit(documentId, body),
    onSuccess: (_result, body) => {
      void refreshAfterPermitChange(queryClient, documentId, body.periodKey);
    },
  });
}

/** jh1: undo the latest permit added to a header field. The refusal is shown next to the link (`handled`). */
export function useUndoHeaderPermit(documentId: number, periodKey: number) {
  const queryClient = useQueryClient();

  return useMutation({
    meta: { handled: true },
    mutationFn: (body: UndoHeaderPermitRequest) => undoHeaderPermit(documentId, body),
    onSuccess: () => {
      void refreshAfterPermitChange(queryClient, documentId, periodKey);
    },
  });
}

/** What a split window saves. */
export interface CellSplitsSave {
  readonly body: SaveCellSplitsRequest;
  /** The refused number the window has NAMED to the person: the parts take its place. Without it nothing typed is dropped. */
  readonly named?: { readonly tableInstanceId: number; readonly edit: PendingEdit } | null;
}

/** j2: save the parts of month cells. The refusal is shown in the dialog (`handled`). */
export function useSaveCellSplits(documentId: number) {
  const queryClient = useQueryClient();

  return useMutation({
    meta: { handled: true },
    mutationFn: ({ body }: CellSplitsSave) => saveCellSplits(documentId, body),
    // Refused because somebody saved the month in between: the dialog shows both sets, so it needs the stored one. Awaited:
    // the refusal reaches the dialog together with the fresh values.
    onError: async (error, { body }) => {
      if (!(error instanceof EcrApiError) || error.conflicts.length === 0) return;
      const rowsOf = new Map<number, string[]>();
      for (const item of body.items) rowsOf.set(item.tableInstanceId, [...(rowsOf.get(item.tableInstanceId) ?? []), item.rowKey]);
      await Promise.all([
        // By key, not the table again: the row may lie on a page the grid does not show, and nobody would read that one.
        ...[...rowsOf].map(([tableInstanceId, rowKeys]) =>
          ensureRows(queryClient, documentId, { tableInstanceId, periodKey: body.periodKey }, rowKeys, { fresh: true }).catch(() => undefined),
        ),
        queryClient.refetchQueries({ queryKey: permitHistoryKey(documentId, body.periodKey) }),
      ]);
    },
    onSuccess: (history, { body, named }) => {
      queryClient.setQueryData(permitHistoryKey(documentId, body.periodKey), history);

      // ⛔ The one number the server refused for this month is replaced by the parts. Left behind, it covered the new total in the cell, with
      // «not saved» over it. ⚠ Only the number the person was shown: a window may be closed while it saves, and another one typed and refused since.
      if (named != null) {
        const refused = pendingRejections(named.tableInstanceId, body.periodKey).get(cellKey(named.edit));
        if (refused !== undefined && wasSent(named.edit, refused.edit)) discardPendingEdit(named.tableInstanceId, body.periodKey, named.edit);
      }

      void refreshAfterPermitChange(queryClient, documentId, body.periodKey);
    },
  });
}
