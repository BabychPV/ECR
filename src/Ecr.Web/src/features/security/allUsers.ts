import type { CursorPage } from '@/api/fetchAllPages';
import type { UserView } from '@/api/types';

/**
 * ALL users (`GET /api/v1/users`, right `Security.ManageUsers`) — for author names and picking a person (PSS-19c).
 *
 * ⛔ Three screens read one page each of different sizes under three different keys (`['users']` with `limit=200`,
 * `['users', 500]`, `['users', 'audit-authors']` with `limit=200`): the 201st user had no name in the reference history
 * and in the journal filter, and nobody said how many were shown. Now — one key and all pages (`fetchAllPages`).
 *
 * ⚠ The key is under the `['users']` prefix: `invalidateQueries(['users'])` after creating or changing a user refreshes
 * both this list and the pages of the infinite list of `SecurityPage` (`['users', 'list']`) — a different shape, a different key.
 *
 * ⚠ `fetchAllPages` — via a lazy `import()` (review L10, M3): the description pulls `AuditPage` near the `D-132` budget limit.
 */
export const allUsersQuery = {
  queryKey: ['users', 'all'] as const,
  queryFn: async ({ signal }: { signal?: AbortSignal }): Promise<CursorPage<UserView>> =>
    (await import('@/api/fetchAllPages')).fetchAllPages<UserView>('/api/v1/users', { signal }),
} as const;
