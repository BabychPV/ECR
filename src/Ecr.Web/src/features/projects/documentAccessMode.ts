import { useMutation, useQueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import type { components } from '@/api/schema';

type Schemas = components['schemas'];

/** Режим доступу до документів проєкту (P-1129-ACCESS). */
export type DocumentAccessMode = Schemas['DocumentAccessMode'];

/** Причина, з якої режим власника зараз не вмикається (`409 ECR-PRJ-4091`). */
export interface AccessModeBusyItem {
  readonly kind: string;
  readonly documentId: number;
  readonly documentKey: string;
  readonly sheetCode: string | null;
  readonly tableCode: string | null;
  readonly periodKey: number | null;
  readonly monthNumber: number | null;
}

/** Права: `Project.Manage` (і грант Manage) разом із `Security.ManageRoles` — перевіряє сервер. */
export function setDocumentAccessMode(projectId: number, mode: DocumentAccessMode): Promise<Schemas['ProjectDocumentAccessModeDto']> {
  return apiFetch<Schemas['ProjectDocumentAccessModeDto']>(`/api/v1/projects/${String(projectId)}/document-access-mode`, {
    method: 'PUT',
    body: JSON.stringify({ mode } satisfies Schemas['ChangeDocumentAccessModeRequest']),
  });
}

/** Причини з відмови; `null` — відмова інша. */
export function accessModeBusyItems(error: unknown): readonly AccessModeBusyItem[] | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== 'ECR-PRJ-4091') return null;
  const items = error.problem.extensions2?.['items'];

  return Array.isArray(items) ? (items as readonly AccessModeBusyItem[]) : [];
}

/** Зміна режиму: права й видимість документів змінюються з наступного запиту — кеш перечитується цілком. */
export function useSetDocumentAccessMode(projectId: number) {
  const queryClient = useQueryClient();

  return useMutation({
    meta: { handled: true },
    mutationFn: (mode: DocumentAccessMode) => setDocumentAccessMode(projectId, mode),
    onSuccess: () => queryClient.invalidateQueries(),
  });
}
