import { useMemo, useState } from 'react';
import { keepPreviousData, useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { todayDateOnly } from '@/shared/format/dateOnly';
import type { TreeLevel, TreeMoveRequest, TreeNode } from '@/shared/ui/TreeEditor';
import { showApiError } from '@/shared/ui/notify';
import { toTreeLevels, toTreeNodes } from './treeAdapter';
import { getRegistryHierarchy, getRegistryTree, moveRegistryEntry, retireRegistryEntry } from './treeApi';

/**
 * Re-reads the tree, levels and the registry entry list after a change (move, retirement, saving node attributes).
 * Shared with the page attribute form: a change outside the tree must refresh it too.
 */
export async function invalidateRegistryTree(queryClient: QueryClient, registryCode: string): Promise<void> {
  await Promise.all([
    queryClient.invalidateQueries({ queryKey: queryKeys.registries.tree(registryCode) }),
    queryClient.invalidateQueries({ queryKey: queryKeys.registries.hierarchy(registryCode) }),
    queryClient.invalidateQueries({ queryKey: queryKeys.registries.entries(registryCode) }),
  ]);
}

/**
 * Data and actions of the hierarchical registry tree editor (NAE plan N1 -> `shared/ui/TreeEditor`).
 *
 * ⛔ `structuralSharing: false` on the tree is deliberate (a lesson of `features/grid/sliceCache.ts`): `replaceEqualDeep` walks
 * the WHOLE new result to keep references, and the tree is a flat list of tens of thousands of nodes; every re-request
 * (typing in search!) would freeze the tab. A new response simply replaces the old; the editor re-indexes the list anyway.
 *
 * ⚠ `placeholderData: keepPreviousData`: while typing a search the tree does not flicker with emptiness between requests.
 *
 * ⚠ The changes have `onError` (their own refusal notification): the hook does not show the error itself in render, so there is no double toast.
 */
export function useRegistryTree(registryCode: string): {
  readonly nodes: readonly TreeNode[];
  readonly levels: readonly TreeLevel[];
  readonly isHierarchical: boolean;
  readonly isPending: boolean;
  readonly isFetching: boolean;
  readonly error: unknown;
  readonly refetch: () => void;
  readonly query: string;
  readonly setQuery: (value: string) => void;
  readonly showRetired: boolean;
  readonly setShowRetired: (value: boolean) => void;
  readonly move: (request: TreeMoveRequest) => Promise<void>;
  readonly retire: (node: TreeNode, cascade: boolean) => Promise<void>;
  readonly isMutating: boolean;
} {
  const queryClient = useQueryClient();
  const [query, setQuery] = useState('');
  const [showRetired, setShowRetired] = useState(false);

  const hierarchy = useQuery({
    queryKey: queryKeys.registries.hierarchy(registryCode),
    queryFn: () => getRegistryHierarchy(registryCode),
  });

  const tree = useQuery({
    queryKey: queryKeys.registries.tree(registryCode, showRetired, query),
    queryFn: () => getRegistryTree(registryCode, showRetired, query),
    structuralSharing: false,
    placeholderData: keepPreviousData,
    refetchOnWindowFocus: false,
  });

  const nodes = useMemo(() => toTreeNodes(tree.data?.nodes ?? [], todayDateOnly()), [tree.data]);
  const levels = useMemo(() => toTreeLevels(hierarchy.data?.levels ?? tree.data?.levels ?? []), [hierarchy.data, tree.data]);

  const refresh = (): Promise<void> => invalidateRegistryTree(queryClient, registryCode);

  const moveMutation = useMutation({
    mutationFn: (request: TreeMoveRequest) =>
      moveRegistryEntry(registryCode, Number(request.id), {
        parentEntryId: request.parentId === null ? null : Number(request.parentId),
        levelCode: null,
        beforeEntryId: request.beforeId === null ? null : Number(request.beforeId),
      }),
    onSuccess: refresh,
    onError: showApiError,
  });

  const retireMutation = useMutation({
    mutationFn: (input: { readonly id: number; readonly cascade: boolean }) =>
      retireRegistryEntry(registryCode, input.id, { on: null, cascade: input.cascade }),
    onSuccess: refresh,
    onError: showApiError,
  });

  return {
    nodes,
    levels,
    isHierarchical: tree.data?.isHierarchical ?? hierarchy.data?.isHierarchical ?? true,
    isPending: tree.isPending,
    isFetching: tree.isFetching,
    error: tree.error ?? hierarchy.error,
    refetch: () => {
      void tree.refetch();
      void hierarchy.refetch();
    },
    query,
    setQuery,
    showRetired,
    setShowRetired,
    move: async (request) => {
      await moveMutation.mutateAsync(request);
    },
    retire: async (node, cascade) => {
      await retireMutation.mutateAsync({ id: Number(node.id), cascade });
    },
    isMutating: moveMutation.isPending || retireMutation.isPending,
  };
}
