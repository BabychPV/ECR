import { useMutation } from '@tanstack/react-query';
import { postRowLocks } from '@/features/documents/rowLocks/createApi';
import type { CreateRowLocksRequest } from '@/features/documents/rowLocks/api';
import { showApiError } from '@/shared/ui/notify';

/**
 * `POST …/row-locks`; success — `onCreated`, then `refresh` (the list and document slices for the period — the grid's `useRowLocksRefresh`);
 * refusal — `showApiError` (catalog text by code, without the raw server detail).
 *
 * ✎ rowlock-split (PSS-20 budget): a module of the lazy dialog only; the refresh comes as a parameter, not by import from the
 * grid modules — otherwise the dialog closure pulls the whole grid chunk.
 */
export function useCreateRowLocks(documentId: number, onCreated: () => void, refresh: () => Promise<void>) {
  return useMutation({
    mutationFn: (body: CreateRowLocksRequest) => postRowLocks(documentId, body),
    onSuccess: async () => {
      onCreated();
      await refresh();
    },
    onError: (error: unknown) => showApiError(error),
  });
}
