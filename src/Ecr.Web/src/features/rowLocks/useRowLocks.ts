import { useMutation, useQuery, useQueryClient, type UseQueryResult } from '@tanstack/react-query';
import {
  deleteRowLock,
  getRowLocks,
  rowLocksKey,
  type RowLockDto,
} from '@/features/documents/rowLocks/api';
import { invalidateSlices } from '@/features/grid/sliceCache';
import { showApiError } from '@/shared/ui/notify';

/**
 * ✎ B139: document row locks for a period — ONE request per document and period (the same key in every grid
 * of the sheet, TanStack merges them into one).
 */
export function useRowLocks(documentId: number, periodKey: number, enabled = true): UseQueryResult<RowLockDto[]> {
  return useQuery({
    queryKey: rowLocksKey(documentId, periodKey),
    queryFn: () => getRowLocks(documentId, periodKey),
    // A grid outside the document page (without sheet and table codes) does not ask for locks.
    enabled,
    // ⛔ Locks are secondary page data: a response of the wrong shape (proxy, old server) must not crash
    // the document grid (`….filter is not a function` in render = an error of the whole route). Not an array — «there are
    // no locks»; the edit is decided by the server anyway (`cellPermissions`).
    select: (data: RowLockDto[]) => (Array.isArray(data) ? data : []),
    // Locks change rarely; freshness is kept by invalidation after own actions and a refetch on window focus.
    staleTime: 30_000,
  });
}

/**
 * After creating or releasing a lock: the list and document slices for the period — `cellPermissions` (reason
 * `RowLocked`) is computed by the server, so cells change state only with a new slice.
 */
async function refreshAfterChange(
  client: ReturnType<typeof useQueryClient>,
  documentId: number,
  periodKey: number,
): Promise<void> {
  await Promise.all([
    client.invalidateQueries({ queryKey: rowLocksKey(documentId, periodKey) }),
    invalidateSlices(client, { documentId, periodKey }),
  ]);
}

/**
 * ✎ rowlock-split: refresh after creating locks — for the lazy dialog (a prop from `RowLockControl`): the list key
 * (`rowLocksKey`) and slices stay here, in the grid module, and the dialog does not import its modules (PSS-20 budget).
 */
export function useRowLocksRefresh(documentId: number, periodKey: number): () => Promise<void> {
  const client = useQueryClient();

  return () => refreshAfterChange(client, documentId, periodKey);
}

/** `DELETE …/row-locks/{lockId}`; refusal — `showApiError`. */
export function useReleaseRowLock(documentId: number, periodKey: number, onReleased: () => void) {
  const client = useQueryClient();

  return useMutation({
    mutationFn: (lockId: number) => deleteRowLock(documentId, lockId),
    onSuccess: async () => {
      onReleased();
      await refreshAfterChange(client, documentId, periodKey);
    },
    onError: (error: unknown) => showApiError(error),
  });
}
