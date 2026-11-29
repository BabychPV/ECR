import { useMutation, useQuery, useQueryClient, type UseMutationResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type {
  ArchivedRegistryDto,
  PurgeRegistryRequest,
  RegistryArchiveRequest,
  RegistryDeletionPreviewDto,
} from '@/api/types';

/**
 * ✎ 29.11 (P-1129-REGDEL): безпечне видалення довідника у два кроки — архів (зворотний) і остаточне видалення.
 *
 * - `GET /api/v1/registries/{code}/deletion-preview` — що зникне і що заважає (блокери, ключі причин для кожного кроку);
 * - `POST /api/v1/registries/{code}/archive` і `…/restore` — причина;
 * - `POST /api/v1/registries/{code}/purge` — набраний код і причина (лише архівований і невикористаний);
 * - `GET /api/v1/registries/archived` — архівовані довідники (у загальному переліку їх немає).
 *
 * Право — `Registry.Delete`. Споживачі — `RegistryDeletionPanel` (сторінка опису довідника) і `ArchivedRegistriesList`
 * (сторінка «Довідники»).
 */
export type RegistryDeletionAction = 'archive' | 'restore' | 'purge';

/** Ключ кешу перегляду: префікс `registries` — інвалідація всього домену його зачіпає. */
export const deletionPreviewKey = (code: string) => ['registries', 'deletion-preview', code] as const;

/** Ключ кешу архівованих довідників. */
export const archivedRegistriesKey = ['registries', 'archived'] as const;

export function useRegistryDeletionPreview(code: string, enabled: boolean) {
  return useQuery({
    queryKey: deletionPreviewKey(code),
    queryFn: () => apiFetch<RegistryDeletionPreviewDto>(`/api/v1/registries/${encodeURIComponent(code)}/deletion-preview`),
    enabled,
    // ⚠ Блокери мають бути свіжими на момент відкриття діалогу.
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

/** Тіло дії: для остаточного видалення — ще й набраний код. */
export interface RegistryDeletionBody {
  readonly reason: string;
  readonly code?: string;
}

/**
 * Мутація кроку; після успіху перечитується весь домен `registries` (перелік, цілі Lookup, перегляд, архів).
 * Відмову показує споживач (`meta.handled`).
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
