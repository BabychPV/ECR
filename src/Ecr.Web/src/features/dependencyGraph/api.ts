import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import type { DependencyGraph } from './graphView';

/** Право екрана: те саме, що вимагають ендпоінти графа й джерел на сервері (`ManageSourceBinding`). */
export const DependencyGraphPermission = 'Calculation.ManageSourceBinding';

/** ✎ P4: шаблон-джерело прямого посилання (`DOCVALUE`) зі станом-воротами й перерахунком залежних (`GET /api/v1/document-sources`). */
export type DocumentSource = components['schemas']['DocumentSourceDto'];

/** Відповіді перемикачів. */
type SwitchStateResponse = components['schemas']['SwitchDocumentSourceStateResponse'];
type SwitchFlagsResponse = components['schemas']['SwitchDocumentSourceFlagsResponse'];

/** Ключ графа в кеші запитів. */
export const DependencyGraphKey = ['dependency-graph'] as const;

/** Ключ джерел у кеші запитів. */
export const DocumentSourcesKey = ['document-sources'] as const;

/** Граф залежностей документів. */
export function useDependencyGraph() {
  return useQuery({
    queryKey: DependencyGraphKey,
    queryFn: () => apiFetch<DependencyGraph>('/api/v1/dependency-graph'),
  });
}

/** Джерела прямого посилання (для перемикачів на картках шаблонів-джерел). */
export function useDocumentSources() {
  return useQuery({
    queryKey: DocumentSourcesKey,
    queryFn: () => apiFetch<DocumentSource[]>('/api/v1/document-sources'),
  });
}

/** Зміна, яку робить перемикач. */
export type SourceChange =
  | { readonly kind: 'state'; readonly templateId: number; readonly sourceState: 'any' | 'approvedOnly' }
  | { readonly kind: 'flags'; readonly templateId: number; readonly recalculateDependents: boolean };

/**
 * Перемикання стану-воріт чи «перераховувати залежних» джерела.
 *
 * ⚠ Після успіху перечитуються і джерела, і граф: екран не має показувати вчорашній стан поруч із сьогоднішнім.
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
