import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/** Project document access mode (P-1129-ACCESS). */
export type DocumentAccessMode = Schemas['DocumentAccessMode'];

/** The reason the owner mode cannot be enabled now (`409 ECR-PRJ-4091`). */
export interface AccessModeBusyItem {
  readonly kind: string;
  readonly documentId: number;
  readonly documentKey: string;
  readonly sheetCode: string | null;
  readonly tableCode: string | null;
  readonly periodKey: number | null;
  readonly monthNumber: number | null;
}

/** Rights: `Project.Manage` (and the Manage grant) together with `Security.ManageRoles` — checked by the server. */
export function setDocumentAccessMode(projectId: number, mode: DocumentAccessMode): Promise<Schemas['ProjectDocumentAccessModeDto']> {
  return apiFetch<Schemas['ProjectDocumentAccessModeDto']>(`/api/v1/projects/${String(projectId)}/document-access-mode`, {
    method: 'PUT',
    body: JSON.stringify({ mode } satisfies Schemas['ChangeDocumentAccessModeRequest']),
  });
}

/** Reasons from the refusal; `null` — the refusal is another one. */
export function accessModeBusyItems(error: unknown): readonly AccessModeBusyItem[] | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== 'ECR-PRJ-4091') return null;
  const items = error.problem.extensions2?.['items'];

  return Array.isArray(items) ? (items as readonly AccessModeBusyItem[]) : [];
}

/** Mode change: document rights and visibility change from the next request — the cache is re-read entirely. */
export function useSetDocumentAccessMode(projectId: number) {
  const queryClient = useQueryClient();

  return useMutation({
    meta: { handled: true },
    mutationFn: (mode: DocumentAccessMode) => setDocumentAccessMode(projectId, mode),
    onSuccess: () => queryClient.invalidateQueries(),
  });
}
