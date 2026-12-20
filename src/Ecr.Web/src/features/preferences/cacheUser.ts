import type { QueryClient } from '@tanstack/react-query';
import type { CurrentUserDto } from '@/api/types';
import { MeQueryKey } from '@/shared/session/useSession';

/**
 * The user who owns the first-render cache in `localStorage` (grid widths and frozen columns).
 *
 * ⛔ A cache key without a user leaked between people on a shared browser: B saw A's choice until
 * `GET /me/preferences` arrived (P3, coordinator 05.11). So the key carries the id from `/me`, and old keys without an id are not read
 * at all - only one cost: an existing user sees the default value once until the server responds.
 *
 * @returns `null` - the profile is not known yet: the cache is then neither read nor written (the server / default applies).
 */
export function cacheUserId(client: QueryClient): number | null {
  const id = client.getQueryData<CurrentUserDto>(MeQueryKey)?.userId;

  return typeof id === 'number' && Number.isFinite(id) ? id : null;
}
