import { useMemo } from 'react';
import { useMutation, useQuery, useQueryClient, type UseMutationResult } from '@tanstack/react-query';
import { changePermitListItems, getPermitList, listPermitLists, type PermitListChange, type PermitListDetail, type PermitListDto } from './listsApi';
import { listsKeys } from './listsKeys';
import { rowsFromLists, type ListRow } from './listsModel';

export interface ListsData {
  /** `undefined` — not arrived yet (≠ "no lists"). */
  readonly rows: readonly ListRow[] | undefined;
  readonly isPending: boolean;
  readonly error: Error | null;
  readonly refetch: () => void;
}

/** /** The list of all pick lists: ONE request (`GET /permit-lists`), the cache is shared with the permit row form. */
export function usePermitListIndex(enabled = true) {
  return useQuery<PermitListDto[]>({
    queryKey: listsKeys.index,
    queryFn: listPermitLists,
    enabled,
  });
}

/** /** Screen data: the list of lists in one request, rows — per the model. */
export function useLists(): ListsData {
  const query = usePermitListIndex();
  const rows = useMemo(() => (query.data === undefined ? undefined : rowsFromLists(query.data)), [query.data]);

  return {
    rows,
    isPending: query.isPending,
    error: query.error,
    refetch: () => {
      void query.refetch();
    },
  };
}

/** /** List values for the drawer (only with the drawer open; `null` — do not read). */
export function useListDetail(key: string | null) {
  return useQuery<PermitListDetail>({
    queryKey: listsKeys.detail(key ?? ''),
    queryFn: () => getPermitList(key ?? ''),
    enabled: key !== null,
  });
}

/** /** Prefix of the picker value cache in the permit row form (`permitKeys.list`): after changing values they must be reread. */
const PickerKeys = ['permits', 'pick'] as const;

/**
 * Changing list values (`PUT /permit-lists/{key}/items`). Success puts the new response into the drawer cache, resets the list
 * (counters) and the permit form picker values; the ready response is also available to the caller (`mutateAsync`).
 */
export function useChangeListItems(key: string): UseMutationResult<PermitListDetail, Error, readonly PermitListChange[]> {
  const client = useQueryClient();

  return useMutation<PermitListDetail, Error, readonly PermitListChange[]>({
    mutationKey: ['permits', 'lists', 'change', key],
    mutationFn: (changes) => changePermitListItems(key, changes),
    // AU-13 N3: the refusal is shown by the calls themselves (`showListChangeError`); without the flag the `MutationCache.onError` net
    // would show the same toast a second time.
    meta: { handled: true },
    onSuccess: async (detail) => {
      client.setQueryData(listsKeys.detail(key), detail);
      await Promise.all([
        client.invalidateQueries({ queryKey: listsKeys.index }),
        client.invalidateQueries({ queryKey: PickerKeys }),
      ]);
    },
  });
}
