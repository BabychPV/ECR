import { useMutation, useQuery, useQueryClient, type UseMutationResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type {
  ArchivedRegistryDto,
  PurgeRegistryRequest,
  RegistryArchiveRequest,
  RegistryDeletionPreviewDto,
} from '@/api/types';

/**
 * ✎ 29.11 (P-1129-REGDEL): safe registry deletion in two steps — archive (reversible) and final deletion.
 *
 * - `GET /api/v1/registries/{code}/deletion-preview` — what will disappear and what interferes (blockers, reason keys for each step);
 * - `POST /api/v1/registries/{code}/archive` and `…/restore` — a reason;
 * - `POST /api/v1/registries/{code}/purge` — the typed code and a reason (only archived and unused);
 * - `GET /api/v1/registries/archived` — archived registries (they are not in the general list).
 *
 * The right — `Registry.Delete`. Consumers — `RegistryDeletionPanel` (the registry description page) and `ArchivedRegistriesList`
 * (the "Registries" page).
 */
export type RegistryDeletionAction = 'archive' | 'restore' | 'purge';

/** Preview cache key: the `registries` prefix — invalidating the whole domain touches it. */
export const deletionPreviewKey = (code: string) => ['registries', 'deletion-preview', code] as const;

/** Archived registries cache key. */
export const archivedRegistriesKey = ['registries', 'archived'] as const;

export function useRegistryDeletionPreview(code: string, enabled: boolean) {
  return useQuery({
    queryKey: deletionPreviewKey(code),
    queryFn: () => apiFetch<RegistryDeletionPreviewDto>(`/api/v1/registries/${encodeURIComponent(code)}/deletion-preview`),
    enabled,
    // ⚠ Blockers must be fresh at the moment the dialog opens.
    staleTime: 0,
  });
}

export function useArchivedRegistries(enabled: boolean) {
  return useQuery({
    queryKey: archivedRegistriesKey,
    queryFn: () => apiFetch<ArchivedRegistryDto[]>('/api/v1/registries/archived'),
    enabled,
  });
}

export function archiveRegistry(code: string, request: RegistryArchiveRequest): Promise<void> {
  return apiFetch<void>(`/api/v1/registries/${encodeURIComponent(code)}/archive`, { method: 'POST', body: JSON.stringify(request) });
}

export function restoreRegistry(code: string, request: RegistryArchiveRequest): Promise<void> {
  return apiFetch<void>(`/api/v1/registries/${encodeURIComponent(code)}/restore`, { method: 'POST', body: JSON.stringify(request) });
}

export function purgeRegistry(code: string, request: PurgeRegistryRequest): Promise<void> {
  return apiFetch<void>(`/api/v1/registries/${encodeURIComponent(code)}/purge`, { method: 'POST', body: JSON.stringify(request) });
}

/** The action body: for final deletion — the typed code too. */
export interface RegistryDeletionBody {
  readonly reason: string;
  readonly code?: string;
}

/**
 * A step mutation; after success the whole `registries` domain is re-read (list, Lookup targets, preview, archive).
 * The refusal is shown by the consumer (`meta.handled`).
 */
export function useRegistryDeletionAction(
  code: string,
  action: RegistryDeletionAction,
  onDone?: () => void,
): UseMutationResult<void, unknown, RegistryDeletionBody> {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: (body: RegistryDeletionBody) =>
      action === 'archive'
        ? archiveRegistry(code, { reason: body.reason })
        : action === 'restore'
          ? restoreRegistry(code, { reason: body.reason })
          : purgeRegistry(code, { code: body.code ?? '', reason: body.reason }),
    meta: { handled: true },
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['registries'] });
      onDone?.();
    },
  });
}
