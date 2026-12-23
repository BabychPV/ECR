import { useMutation, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { PatchCellStylesResponse, TableSliceDto } from '@/api/types';
import type { CellStylesVariables } from './cellStylesMutation';
import { keepSliceRead } from './sliceReadTime';

// ⛔ Grid chunk budget (`check-bundle-budget.mjs`): the write body is a separate chunk, loaded with the first write.
const loadMutation = () => import('./cellStylesMutation');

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
 * - After a refusal (and always after completion) the slice is invalidated: rollback goes to
 *   the CURRENT server state, not to a snapshot that may be stale (409, partial
 *   application of batches). `previous` is only an instant rollback until the server responds.
 * - One refusal toast: `onError` is declared, the global handler stays silent.
 */
export function useCellStyles(documentId: number, tableInstanceId: number, periodKey: number) {
  const queryClient = useQueryClient();
  const sliceKey = queryKeys.slices.one(tableInstanceId, periodKey);
  const path = `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/cell-styles`;

  return useMutation({
    mutationFn: async (variables: CellStylesVariables): Promise<PatchCellStylesResponse | null> =>
      (await loadMutation()).sendCellStyles(path, periodKey, variables),
    meta: { handled: true },
    onMutate: async ({ cells }) => {
      const { applyStylePatches, isValidPatch } = await loadMutation();
      if (!cells.every(isValidPatch)) throw new Error('Invalid cell colour');

      await queryClient.cancelQueries({ queryKey: sliceKey });
      const previous = queryClient.getQueryData<TableSliceDto>(sliceKey);

      if (previous !== undefined) {
        queryClient.setQueryData<TableSliceDto>(sliceKey, keepSliceRead(previous, applyStylePatches(previous, cells)));
      }

      return { previous };
    },
    onError: async (error, _variables, context) => {
      if (context?.previous !== undefined) queryClient.setQueryData(sliceKey, context.previous);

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
      const current = error === null ? queryClient.getQueryData<TableSliceDto>(sliceKey) : undefined;
      const denied = current === undefined ? null : confirmedDenied(current, response ?? null, variables);

      if (error === null && denied !== null) {
        if (denied.length > 0) {
          queryClient.setQueryData<TableSliceDto>(sliceKey, (slice) =>
            slice === undefined ? slice : keepSliceRead(slice, revertCellStyles(slice, denied, context?.previous)),
          );
        }

        // But a `GET` that started AFTER `onMutate` (and so could have read the old DB) would overwrite the confirmed value;
        // then a re-request, as in `applyPatchLocally` (G1-01).
        if (queryClient.getQueryState(sliceKey)?.fetchStatus !== 'fetching') return undefined;

        return queryClient.invalidateQueries({ queryKey: sliceKey, refetchType: 'all' });
      }

      // Refusal/409, partial refusal, counter mismatch, an area without optimistics: the current server state.
      return queryClient.invalidateQueries({ queryKey: sliceKey });
    },
  });
}
