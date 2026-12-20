import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';

export type EntryReferences = components['schemas']['RegistryEntryReferencesDto'];
export type EntryReference = components['schemas']['RegistryEntryReferenceDto'];

/**
 * "Where used" of a reference record (NAE plan N2): the permits that refer to it.
 *
 * ⚠ The address is written in full, not assembled from a helper: the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі`
 * searches for the literal `/api/v1/…` with the method next to it.
 */
export function getEntryReferences(registryCode: string, entryId: number): Promise<EntryReferences> {
  return apiFetch<EntryReferences>(
    `/api/v1/registries/${encodeURIComponent(registryCode)}/entries/${String(entryId)}/references`,
  );
}

/** Key under the `entries(code)` prefix: reset together with the tree and the record after an edit or derivation. */
export function useEntryReferences(registryCode: string, entryId: number) {
  return useQuery({
    queryKey: [...queryKeys.registries.entries(registryCode), 'references', entryId] as const,
    queryFn: () => getEntryReferences(registryCode, entryId),
    refetchOnWindowFocus: false,
  });
}
