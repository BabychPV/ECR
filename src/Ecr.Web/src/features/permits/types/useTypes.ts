import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { createPermitType, listPermitTypes } from '../api/typesApi';
import type { CreatePermitTypeRequest, PermitTypeListItem } from '../api/types';
import { typesKeys } from './typesKeys';

/** Scan page size: the maximum the server allows (`limit` 1..500). */
export const TypesPageSize = 500;

/** A safeguard against a cursor that does not move: we do not read more pages in one scan. */
const MaxPages = 100;

/**
 * All permit types: pages are read in turn while the server gives a cursor.
 *
 * ⚠ Without filters: the statistics above the table («types», «tables», «with changes») are computed over the whole
 * list, and search and category are applied on the client (`typesListModel`) — there are dozens of types, not thousands.
 */
export async function fetchAllPermitTypes(): Promise<PermitTypeListItem[]> {
  const all: PermitTypeListItem[] = [];
  const seen = new Set<string>();
  let cursor: string | undefined;

  for (let page = 0; page < MaxPages; page += 1) {
    const result = await listPermitTypes({ limit: TypesPageSize, ...(cursor === undefined ? {} : { cursor }) });
    all.push(...result.items);

    const next = result.nextCursor;
    if (next === null || next.length === 0 || seen.has(next)) break;
    seen.add(next);
    cursor = next;
  }

  return all;
}

/** List of all permit types (the `Registry.View` right on the server). */
export function useAllPermitTypes() {
  return useQuery({ queryKey: typesKeys.list(), queryFn: fetchAllPermitTypes });
}

/** Creates a type as a draft and resets the type cache; returns the error (including `409 ECR-PRM-4091`) to the caller. */
export function useCreatePermitType() {
  const client = useQueryClient();

  return useMutation({
    mutationFn: (body: CreatePermitTypeRequest) => createPermitType(body),
    onSuccess: async () => {
      await client.invalidateQueries({ queryKey: typesKeys.all });
    },
  });
}
