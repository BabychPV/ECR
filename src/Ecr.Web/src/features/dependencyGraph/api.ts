import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import type { DependencyGraph } from './graphView';

/** Screen right: the same as the graph and source endpoints require on the server (`ManageSourceBinding`). */
export const DependencyGraphPermission = 'Calculation.ManageSourceBinding';

/** ✎ P4: a direct-reference source template (`DOCVALUE`) with a gate state and recalculation of dependents (`GET /api/v1/document-sources`). */
export type DocumentSource = components['schemas']['DocumentSourceDto'];

/** Toggle responses. */
type SwitchStateResponse = components['schemas']['SwitchDocumentSourceStateResponse'];
type SwitchFlagsResponse = components['schemas']['SwitchDocumentSourceFlagsResponse'];

/** Graph key in the query cache. */
export const DependencyGraphKey = ['dependency-graph'] as const;

/** Sources key in the query cache. */
export const DocumentSourcesKey = ['document-sources'] as const;

/** Document dependency graph. */
export function useDependencyGraph() {
  return useQuery({
    queryKey: DependencyGraphKey,
    queryFn: () => apiFetch<DependencyGraph>('/api/v1/dependency-graph'),
  });
}

/** Direct-reference sources (for the toggles on source template cards). */
export function useDocumentSources() {
  return useQuery({
    queryKey: DocumentSourcesKey,
    queryFn: () => apiFetch<DocumentSource[]>('/api/v1/document-sources'),
  });
}

/** The change made by a toggle. */
export type SourceChange =
  | { readonly kind: 'state'; readonly templateId: number; readonly sourceState: 'any' | 'approvedOnly' }
  | { readonly kind: 'flags'; readonly templateId: number; readonly recalculateDependents: boolean };

/**
 * Switching the gate state or the source's "recalculate dependents".
 *
 * ⚠ After success both the sources and the graph are refetched: the screen must not show yesterday's state next to today's.
 */
export function useSwitchSource() {
  const client = useQueryClient();

  return useMutation({
    mutationFn: (change: SourceChange) =>
      change.kind === 'state'
        ? apiFetch<SwitchStateResponse>(`/api/v1/document-sources/${String(change.templateId)}/source-state`, {
            method: 'PUT',
            body: JSON.stringify({ sourceState: change.sourceState }),
          })
        : apiFetch<SwitchFlagsResponse>(`/api/v1/document-sources/${String(change.templateId)}/flags`, {
            method: 'PUT',
            body: JSON.stringify({ recalculateDependents: change.recalculateDependents }),
          }),
    onSuccess: async () => {
      await Promise.all([
        client.invalidateQueries({ queryKey: DocumentSourcesKey }),
        client.invalidateQueries({ queryKey: DependencyGraphKey }),
      ]);
    },
  });
}
