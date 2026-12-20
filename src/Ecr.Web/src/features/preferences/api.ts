import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * User settings on the server (`BE-20`, `/api/v1/me/preferences`).
 *
 * ⛔ Addresses are written out in full, not assembled from a prefix: the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` searches for the literal `/api/v1/…`
 * with the method next to it (the same technique as `features/jobs/api.ts`).
 *
 * ⚠ There is no `useMutation` here: a refusal to save a setting is not shown
 * to the user (their choice is already applied locally), while `MutationCache.onError`
 * would show a toast for every mutation without its own `onError`.
 */
export type UserPreference = components['schemas']['UserPreferenceDto'];

/** All saved settings of the current user. */
export async function getPreferences(): Promise<UserPreference[]> {
  return apiFetch<UserPreference[]>('/api/v1/me/preferences');
}

/** Upsert of one setting; the body is the JSON value itself. */
export async function putPreference(key: string, value: unknown): Promise<UserPreference> {
  return apiFetch<UserPreference>(`/api/v1/me/preferences/${encodeURIComponent(key)}`, {
    method: 'PUT',
    body: JSON.stringify(value),
  });
}

/** Deletes a setting (204). */
export async function deletePreference(key: string): Promise<void> {
  await apiFetch<void>(`/api/v1/me/preferences/${encodeURIComponent(key)}`, { method: 'DELETE' });
}
