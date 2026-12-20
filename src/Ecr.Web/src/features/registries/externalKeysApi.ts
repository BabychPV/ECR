import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** A link of a registry entry to an element of an external source (`ФВ-8.10`). */
export type RegistryExternalKey = components['schemas']['RegistryExternalKeyView'];
type RegistryExternalKeyPage = components['schemas']['PagedResultOfRegistryExternalKeyView'];
type BindRegistryExternalKeyBody = components['schemas']['BindRegistryExternalKeyCommand'];

/*
 * ⛔ The addresses are written in full, not assembled from a helper — the same technique
 * as in the registries `api.ts`: the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі`
 * looks for the literal `/api/v1/…` together with the method next to it.
 */

/**
 * The cache key of entry links — under the registry `entries(code)` prefix, like
 * `registryEntryKey`: a change of registry entries invalidates these links too.
 */
export function externalKeysKey(
  code: string,
  entryId: number,
): readonly ['registries', 'entries', string, 'externalKeys', number] {
  return ['registries', 'entries', code, 'externalKeys', entryId] as const;
}

/**
 * Links of ONE entry. ⚠ One page (200): an entry has a few links
 * (one per source); scrolling will come with the events panel (S10).
 */
export function listExternalKeys(code: string, entryId: number): Promise<RegistryExternalKeyPage> {
  return apiFetch<RegistryExternalKeyPage>(
    `/api/v1/registries/${encodeURIComponent(code)}/external-keys?entryId=${String(entryId)}&limit=200`,
  );
}

/**
 * Binds an entry to a source element.
 *
 * ⚠ The pair "source + identifier" is already bound — `409 ECR-REG-0409`
 * (`externalKeyTaken`, names the entry that holds it).
 */
export function bindExternalKey(code: string, body: BindRegistryExternalKeyBody): Promise<RegistryExternalKey> {
  return apiFetch<RegistryExternalKey>(`/api/v1/registries/${encodeURIComponent(code)}/external-keys`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}

/** Unbinds. A link of an entry of another registry — `404`. */
export function unbindExternalKey(code: string, id: number): Promise<void> {
  return apiFetch<void>(`/api/v1/registries/${encodeURIComponent(code)}/external-keys/${String(id)}`, {
    method: 'DELETE',
  });
}
