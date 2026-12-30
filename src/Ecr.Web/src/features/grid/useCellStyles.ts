import { useMutation, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { PatchCellStylesResponse, TableSliceDto } from '@/api/types';
import type { CellStylesVariables } from './cellStylesMutation';
import { loadedSliceOf, pageEntriesOf, updatePagesWithRows } from './paging/pagedRows';
import { rowKeyOfCellKey } from './permissions';

// ⛔ Grid chunk budget (`check-bundle-budget.mjs`): the write body is a separate chunk, loaded with the first write.
const loadMutation = () => import('./cellStylesMutation');

/** The write of one table: the menu is drawn anew after an undo step and still has to know that a write is on its way. */
export const cellStylesMutationKey = (tableInstanceId: number, periodKey: number) => ['cell-styles', tableInstanceId, periodKey] as const;

/**
 * Writing the user color of cells (L4): `PATCH …/tables/{tid}/cell-styles`
 * (`PatchCellStylesRequest`: `periodKey`, `items`, `reset`).
 *
 * Server semantics: `null`/absent field means do not touch, `""` means clear, `reset: true` means
 * clear all formatting from the listed cells.
 *
 * - The "row/column/table" area (`area`) goes in ONE request with `scope` (the server expands it, ceiling 50,000,
 *   partial refusal is `deniedCells`); `cells` is then only for the optimistic update.
 * - A selection above the server ceiling (2000) goes in BATCHES of ≤ 1000, sequentially.
 * - The optimistic update happens only after the values are validated (`isValidPatch`).
 * - After a refusal the table is invalidated (prefix: frame re-read, pages stale): rollback goes to
 *   the CURRENT server state, not to a snapshot that may be stale (409, partial
 *   application of batches). `previous` is only an instant rollback until the server responds.
 * - One refusal toast: `onError` is declared, the global handler stays silent.
 */
export function useCellStyles(documentId: number, tableInstanceId: number, periodKey: number) {
  const queryClient = useQueryClient();
  // ✎ Paging (DESIGN §6 R2): the style map lives in each PAGE entry (keys `rowKey:code`); writes go to the affected pages only.
  const at = { tableInstanceId, periodKey };
  const frameKey = queryKeys.slices.frame(tableInstanceId, periodKey);
  const path = `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/cell-styles`;

  /** Applies `change` to every page holding one of the cells' rows (a row may sit in several views). */
  const writePages = (rowKeys: ReadonlySet<string>, change: (slice: TableSliceDto) => TableSliceDto): void => {
    updatePagesWithRows(queryClient, at, rowKeys, change);
  };

  return useMutation({
    mutationKey: cellStylesMutationKey(tableInstanceId, periodKey),
    mutationFn: async (variables: CellStylesVariables): Promise<PatchCellStylesResponse | null> =>
      (await loadMutation()).sendCellStyles(path, periodKey, variables, loadedSliceOf(queryClient, at)?.templateVersionId),
    meta: { handled: true },
    onMutate: async ({ cells }) => {
      const { applyStylePatches, isValidPatch } = await loadMutation();
      if (!cells.every(isValidPatch)) throw new Error('Invalid cell colour');

      await queryClient.cancelQueries({ queryKey: frameKey, exact: true });
      // Rollback snapshot: the pages as they were (and the merged view for `revertCellStyles`).
      const pages = pageEntriesOf(queryClient, at);
      const previous = loadedSliceOf(queryClient, at);

      if (previous !== undefined && cells.length > 0) {
        writePages(new Set(cells.map((cell) => cell.rowKey)), (slice) => {
          const own = new Set(slice.rows.map((row) => row.rowKey));
          return applyStylePatches(slice, cells.filter((cell) => own.has(cell.rowKey)));
        });
      }

      return { previous, pages };
    },
    onError: async (error, _variables, context) => {
      for (const { queryKey, page } of context?.pages ?? []) {
        if (queryClient.getQueryData(queryKey) !== undefined) queryClient.setQueryData(queryKey, page);
      }

      (await loadMutation()).notifyCellStylesError(error);
    },
    onSuccess: async (response) => {
      (await loadMutation()).notifyCellStylesPartial(response);
    },
    onSettled: async (response, error, variables, context) => {
      const { confirmedDenied, revertCellStyles } = await loadMutation();
      // ⛔ Perf: previously HERE `invalidateQueries` of the slice always ran = `GET /tables/{id}` (5.8 MB on Land) after EVERY
      // color. Now a successful write confirmed by the server response leaves the cache as is (optimistic == result);
      // cells refused by the server (partial refusal of an area) are rolled back pointwise, without re-reading.
      const current = error === null ? loadedSliceOf(queryClient, at) : undefined;
      const denied = current === undefined ? null : confirmedDenied(current, response ?? null, variables);

      if (error === null && denied !== null) {
        if (denied.length > 0) {
          writePages(new Set(denied.map(rowKeyOfCellKey)), (slice) => revertCellStyles(slice, denied, context?.previous));
        }

        // But a frame read that started AFTER `onMutate` (and so re-seeds pages from the old DB) would overwrite the confirmed
        // value; then a re-request, as in `applyPatchLocally` (G1-01).
        if (queryClient.getQueryState(frameKey)?.fetchStatus !== 'fetching') return undefined;

        return queryClient.invalidateQueries({ queryKey: frameKey, exact: true, refetchType: 'all' });
      }

      // Refusal/409, partial refusal, counter mismatch, an area without optimistics: the current server state.
      return queryClient.invalidateQueries({ queryKey: queryKeys.slices.one(tableInstanceId, periodKey) });
    },
  });
}
