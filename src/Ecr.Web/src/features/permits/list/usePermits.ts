import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  activatePermit,
  createPermit,
  deletePermit,
  endPermit,
  listPermits,
  renewPermit,
} from '../api/permitsApi';
import type { CreatePermitRequest, EndPermitRequest, Permit, PermitListItem } from '../api/types';

/** /** Cache keys of the permit list. Root `['permits','list']`: a single `invalidateQueries` resets the list after any action. */
export const permitsListKeys = {
  all: ['permits', 'list'] as const,
  list: () => ['permits', 'list', 'all'] as const,
};

/** /** Page size: the maximum the server allows (`limit` 1..500). */
export const PermitsPageSize = 500;

/** /** A guard against a cursor that does not move: we do not read more pages in one view. */
const MaxPages = 100;

/**
 * All permits: pages are read in turn while the server gives a cursor.
 *
 * ⚠ Without filters: the indicators above the table are computed over the whole list, while search and filters are applied on
 * the client (`permitsListModel`) — there are hundreds of permits, not hundreds of thousands, and the server itself advises 500 per page.
 */
export async function fetchAllPermits(): Promise<PermitListItem[]> {
  const all: PermitListItem[] = [];
  const seen = new Set<string>();
  let cursor: string | undefined;

  for (let page = 0; page < MaxPages; page += 1) {
    const result = await listPermits({ limit: PermitsPageSize, ...(cursor === undefined ? {} : { cursor }) });
    all.push(...result.items);

    const next = result.nextCursor;
    if (next === null || next.length === 0 || seen.has(next)) break;
    seen.add(next);
    cursor = next;
  }

  return all;
}

/** /** The list of all permits (the `Registry.View` permission on the server). */
export function useAllPermits() {
  return useQuery({ queryKey: permitsListKeys.list(), queryFn: fetchAllPermits });
}

/** /** Resets the list after an action; passes the error to the caller (`showApiError` in the host). */
function useInvalidateList(): () => Promise<void> {
  const client = useQueryClient();

  return () => client.invalidateQueries({ queryKey: permitsListKeys.all });
}

export function useCreatePermit() {
  const invalidate = useInvalidateList();

  return useMutation<Permit, Error, CreatePermitRequest>({
    mutationFn: (body) => createPermit(body),
    onSuccess: invalidate,
  });
}

export function useActivatePermit() {
  const invalidate = useInvalidateList();

  return useMutation<Permit, Error, number>({ mutationFn: (id) => activatePermit(id), onSuccess: invalidate });
}

export function useEndPermit() {
  const invalidate = useInvalidateList();

  return useMutation<Permit, Error, { readonly id: number; readonly body: EndPermitRequest }>({
    mutationFn: ({ id, body }) => endPermit(id, body),
    onSuccess: invalidate,
  });
}

export function useRenewPermit() {
  const invalidate = useInvalidateList();

  return useMutation<Permit, Error, number>({ mutationFn: (id) => renewPermit(id), onSuccess: invalidate });
}

export function useDeletePermit() {
  const invalidate = useInvalidateList();

  return useMutation<void, Error, number>({ mutationFn: (id) => deletePermit(id), onSuccess: invalidate });
}
