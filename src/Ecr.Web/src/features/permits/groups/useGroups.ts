import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import {
  createPermitGroup,
  deletePermitGroup,
  listPermitGroups,
  replacePermitGroupTypes,
  updatePermitGroup,
  type CreatePermitGroupRequest,
  type PermitGroupDto,
  type ReplacePermitGroupTypesRequest,
  type UpdatePermitGroupRequest,
} from './groupsApi';

/** Cache keys of the «Groups» screen. Own, so as not to touch the shared `queryKeys.ts`. */
export const groupsKeys = {
  all: ['permits', 'groups'] as const,
  list: ['permits', 'groups', 'list'] as const,
};

/** Group list: ONE request (`GET /permit-groups`), the response already has the composition and token of each. */
export function usePermitGroups() {
  return useQuery<PermitGroupDto[]>({ queryKey: groupsKeys.list, queryFn: listPermitGroups });
}

/** Resets the group list and the template's Lookup targets: composition, name, description and group activity are visible in both. */
function useInvalidateGroups(): (code?: string) => Promise<void> {
  const client = useQueryClient();

  return async (code) => {
    await Promise.all([
      // Group picker (records `PRMG_<code>`, freshness 5 min): the composition changed - an open document must not show the old one.
      ...(code === undefined ? [] : [client.invalidateQueries({ queryKey: queryKeys.registries.entries(`PRMG_${code}`) })]),
      client.invalidateQueries({ queryKey: groupsKeys.all }),
      // Lookup targets (headers + groups) are read by `lookupTargetsQuery`: the group name, description and activity are visible there too.
      client.invalidateQueries({ queryKey: queryKeys.registries.lookupTargets() }),
      // «Unlisted» current target (`GET /registries/by-id/{id}`, freshness 5 min): the group name/description/activity changed -
      // an open header or column field must not show the old ones. Prefix - all ids (the group in the request may be any).
      client.invalidateQueries({ queryKey: ['registries', 'target'] }),
    ]);
  };
}

export function useCreateGroup() {
  const invalidate = useInvalidateGroups();

  return useMutation<PermitGroupDto, Error, CreatePermitGroupRequest>({
    mutationKey: ['permits', 'groups', 'create'],
    mutationFn: (body) => createPermitGroup(body),
    onSuccess: () => invalidate(),
  });
}

export interface UpdateGroupVariables {
  readonly code: string;
  readonly body: UpdatePermitGroupRequest;
}

export function useUpdateGroup() {
  const invalidate = useInvalidateGroups();

  return useMutation<PermitGroupDto, Error, UpdateGroupVariables>({
    mutationKey: ['permits', 'groups', 'update'],
    mutationFn: ({ code, body }) => updatePermitGroup(code, body),
    onSuccess: (_saved, { code }) => invalidate(code),
  });
}

export interface ReplaceTypesVariables {
  readonly code: string;
  readonly body: ReplacePermitGroupTypesRequest;
}

export function useReplaceGroupTypes() {
  const invalidate = useInvalidateGroups();

  return useMutation<PermitGroupDto, Error, ReplaceTypesVariables>({
    mutationKey: ['permits', 'groups', 'types'],
    mutationFn: ({ code, body }) => replacePermitGroupTypes(code, body),
    onSuccess: (_saved, { code }) => invalidate(code),
  });
}

export function useDeleteGroup() {
  const invalidate = useInvalidateGroups();

  return useMutation<void, Error, string>({
    mutationKey: ['permits', 'groups', 'delete'],
    mutationFn: (code) => deletePermitGroup(code),
    onSuccess: (_done, code) => invalidate(code),
  });
}
