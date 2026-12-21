import { useCallback, useEffect, useMemo, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { deletePreference, getPreferences, putPreference, type UserPreference } from './api';
import { cacheUserId } from './cacheUser';
import { reportFailure } from './sync';
import { PreferencesQueryKey } from './usePreferenceSync';

/**
 * How many grid columns are frozen - a choice of the USER per table DEFINITION
 * (just like column widths, `columnWidthsSync.ts`).
 *
 * - Server: key `grid.frozenColumns.{tableDefId}` (the `grid.*` space is allowed by the server), value -
 *   an integer number of frozen columns including the row label column. No key - the default rule applies
 *   (`frozenColumns.ts`). `0` - a deliberate «do not freeze», this is NOT the same as an absent key.
 * - `localStorage` - first-render cache (no flash of the default freezing); as soon as the server response
 *   (`['me','preferences']`) is in the query cache, it wins, until the person changes the choice themselves.
 *
 * ⛔ The key is `tableDefId`, not `tableInstanceId`: an instance is new for every period, and the choice would be lost
 * every month (and would exhaust the user's settings limit).
 */

/** Upper bound of a plausible value: garbage from the server or cache must not break the table. */
const MaxStoredCount = 200;

/** Setting key on the server. */
export function frozenColumnsKey(tableDefId: number): string {
  return `grid.frozenColumns.${String(tableDefId)}`;
}

/**
 * Cache key in `localStorage` - per USER and table definition (`cacheUser.ts`); the old
 * `ecr.frozenColumns.def:{id}` without a user is not read.
 */
export function frozenColumnsCacheKey(userId: number, tableDefId: number): string {
  return `ecr.u:${String(userId)}.frozenColumns.def:${String(tableDefId)}`;
}

/** A usable value - an integer `0..MaxStoredCount`; anything else - «no choice». */
export function sanitizeFrozenCount(value: unknown): number | undefined {
  return typeof value === 'number' && Number.isInteger(value) && value >= 0 && value <= MaxStoredCount
    ? value
    : undefined;
}

/**
 * Server choice of a table from the `GET /me/preferences` response.
 *
 * @returns `undefined` - there is no key on the server (or the value is unusable).
 */
export function serverFrozenColumns(preferences: readonly UserPreference[], tableDefId: number): number | undefined {
  if (!Array.isArray(preferences)) return undefined;

  const key = frozenColumnsKey(tableDefId);

  return sanitizeFrozenCount(preferences.find((item) => item.key === key)?.value);
}

/** First-render cache. Never throws; user unknown - no cache. */
function readCachedCount(userId: number | null, tableDefId: number): number | undefined {
  if (userId === null) return undefined;
  try {
    const raw = globalThis.localStorage?.getItem(frozenColumnsCacheKey(userId, tableDefId));
    if (raw === null || raw === undefined) return undefined;

    return sanitizeFrozenCount(JSON.parse(raw) as unknown);
  } catch {
    return undefined;
  }
}

/** Writes the cache; «no choice» removes the key; user unknown - writes nothing. */
function writeCachedCount(userId: number | null, tableDefId: number, count: number | undefined): void {
  if (userId === null) return;
  try {
    const key = frozenColumnsCacheKey(userId, tableDefId);
    if (count === undefined) globalThis.localStorage?.removeItem(key);
    else globalThis.localStorage?.setItem(key, JSON.stringify(count));
  } catch {
    // Private window or blocked site data: only the server remains.
  }
}

function upsertPreference(
  current: UserPreference[] | undefined,
  key: string,
  value: number | undefined,
): UserPreference[] | undefined {
  // ⚠ No cache yet - we do not invent one: the `GET` response will arrive by itself.
  if (current === undefined || !Array.isArray(current)) return current;

  const rest = current.filter((item) => item.key !== key);
  if (value === undefined) return rest;

  return [...rest, { key, value, updatedAt: new Date().toISOString() } as UserPreference];
}

/** What the hook gives the grid. */
interface FrozenColumnsPreference {
  /** The user's choice; `undefined` - the default rule. */
  readonly count: number | undefined;
  /** Saves the choice; `undefined` - return to the default (the key is deleted). */
  readonly setCount: (count: number | undefined) => void;
}

interface LocalState {
  readonly tableDefId: number;
  readonly count: number | undefined;
  /** The person changed this table's choice: it is fresher than the server. */
  readonly touched: boolean;
}

/** Frozen columns choice of table `tableDefId` for the current user. */
export function useFrozenColumns(tableDefId: number): FrozenColumnsPreference {
  const queryClient = useQueryClient();
  const query = useQuery({
    queryKey: PreferencesQueryKey,
    queryFn: getPreferences,
    retry: false,
    staleTime: Infinity,
    refetchOnWindowFocus: false,
  });

  // Owner of the `localStorage` cache (P3 05.11): without a profile id the cache is neither read nor written.
  const userId = cacheUserId(queryClient);

  const [state, setState] = useState<LocalState>(() => ({
    tableDefId,
    count: readCachedCount(userId, tableDefId),
    touched: false,
  }));

  // Another table - another state (derived state during render, without an effect).
  let local = state;
  if (state.tableDefId !== tableDefId) {
    local = { tableDefId, count: readCachedCount(userId, tableDefId), touched: false };
    setState(local);
  }

  const loaded = query.data !== undefined;
  const server = useMemo(
    () => (query.data === undefined ? undefined : serverFrozenColumns(query.data, tableDefId)),
    [query.data, tableDefId],
  );

  // The server wins over the cache - until the person changes the choice themselves; "response present, but no key" is also a response.
  const count = !local.touched && loaded ? server : local.count;

  // The server value becomes the cache of the next first render.
  useEffect(() => {
    if (!local.touched && loaded) writeCachedCount(userId, tableDefId, server);
  }, [local.touched, loaded, server, tableDefId, userId]);

  const setCount = useCallback(
    (next: number | undefined) => {
      const clean = sanitizeFrozenCount(next);
      const key = frozenColumnsKey(tableDefId);

      writeCachedCount(userId, tableDefId, clean);
      setState({ tableDefId, count: clean, touched: true });

      const data = queryClient.getQueryData<UserPreference[]>(PreferencesQueryKey);
      const known = data === undefined ? null : serverFrozenColumns(data, tableDefId);
      // The server already has this value - no second request needed.
      if (known !== null && known === clean) return;

      queryClient.setQueryData<UserPreference[] | undefined>(PreferencesQueryKey, (old) =>
        upsertPreference(old, key, clean),
      );

      const request = clean === undefined ? deletePreference(key) : putPreference(key, clean);
      void request.catch((error: unknown) => {
        reportFailure(key, error);
      });
    },
    [tableDefId, queryClient, userId],
  );

  return { count, setCount };
}
