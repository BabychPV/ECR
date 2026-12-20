import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { DefaultColumnWidth } from '@/features/grid/columnWidths';
import { deletePreference, getPreferences, putPreference, type UserPreference } from './api';
import { cacheUserId } from './cacheUser';
import { reportFailure } from './sync';
import { PreferencesQueryKey } from './usePreferenceSync';

/**
 * Column widths — per USER and table DEFINITION (`ФВ-14.29`, `D-201`).
 *
 * - Server (`BE-20`): key `grid.columnWidths.{tableDefId}`, value
 *   `{ [columnCode]: px }` — only deviations from the default width.
 * - `localStorage` — first-render cache (no flash of default widths), not
 *   the source of truth: the server value, as soon as it is in the
 *   `['me','preferences']` query cache, wins.
 *
 * ⛔ The key is `tableDefId`, not `tableInstanceId`: a table instance is new for
 * every document × period, so widths would be lost every month, and on the server such
 * keys would exhaust the limit of 200 user settings within a year.
 *
 * ⚠ The trade-off is named in `D-201`: widths are the same on all of the user's
 * workstations.
 */

/** Server write delay: dragging a border produces a series of events. */
export const ColumnWidthsDebounceMs = 500;

/** Widths: column code → pixels. */
type ColumnWidthMap = Readonly<Record<string, number>>;

/** Setting key on the server. */
export function columnWidthsKey(tableDefId: number): string {
  return `grid.columnWidths.${String(tableDefId)}`;
}

/**
 * Cache key in `localStorage` - per USER and table definition (`cacheUser.ts`). Old keys without a user
 * (`ecr.columnWidths.def:{id}`, and the even older `ecr.columnWidths:{tableInstanceId}`) are not read.
 */
export function columnWidthsCacheKey(userId: number, tableDefId: number): string {
  return `ecr.u:${String(userId)}.columnWidths.def:${String(tableDefId)}`;
}

/**
 * Keeps only usable widths; garbage (foreign content, corrupted JSON from the
 * server) is not a width. A view setting must not be able to break the table.
 */
function sanitizeWidths(value: unknown): Record<string, number> {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) return {};

  const widths: Record<string, number> = {};
  for (const [code, width] of Object.entries(value as Record<string, unknown>)) {
    if (typeof width === 'number' && Number.isFinite(width) && width > 0) widths[code] = width;
  }

  return widths;
}

/** Only deviations from the default width: the default is stored nowhere. */
function widthDeviations(
  widths: ColumnWidthMap,
  defaultWidth: number = DefaultColumnWidth,
): Record<string, number> {
  const result: Record<string, number> = {};
  for (const [code, width] of Object.entries(sanitizeWidths(widths))) {
    if (width !== defaultWidth) result[code] = width;
  }

  return result;
}

/**
 * Server widths of a table from the `GET /me/preferences` response.
 *
 * @returns `undefined` — there is no key on the server.
 */
export function serverColumnWidths(
  preferences: readonly UserPreference[],
  tableDefId: number,
): Record<string, number> | undefined {
  if (!Array.isArray(preferences)) return undefined;

  const key = columnWidthsKey(tableDefId);
  const entry = preferences.find((item) => item.key === key);

  return entry === undefined ? undefined : sanitizeWidths(entry.value);
}

/** First-render cache. Never throws; user unknown - no cache. */
function readCachedWidths(userId: number | null, tableDefId: number): Record<string, number> {
  if (userId === null) return {};
  try {
    const raw = globalThis.localStorage?.getItem(columnWidthsCacheKey(userId, tableDefId));
    if (raw === null || raw === undefined) return {};

    return sanitizeWidths(JSON.parse(raw) as unknown);
  } catch {
    return {};
  }
}

/** Writes the cache; empty widths remove the key; user unknown - writes nothing. */
function writeCachedWidths(userId: number | null, tableDefId: number, widths: ColumnWidthMap): void {
  if (userId === null) return;
  try {
    const key = columnWidthsCacheKey(userId, tableDefId);
    if (Object.keys(widths).length === 0) globalThis.localStorage?.removeItem(key);
    else globalThis.localStorage?.setItem(key, JSON.stringify(widths));
  } catch {
    // Private window or blocked site data: only the server remains.
  }
}

/** Write dependencies — replaced in tests. */
interface ColumnWidthsWriterDeps {
  /**
   * Last known server value: `undefined` — there is no key,
   * `null` — server state unknown (the request did not arrive or failed).
   */
  readServer(): Record<string, number> | undefined | null;
  /** Updates the known server value; `undefined` — the key was removed. */
  writeServer(value: Record<string, number> | undefined): void;
  /** `PUT`; by default — `api.ts`. */
  put?(key: string, value: unknown): Promise<unknown>;
  /** `DELETE`; by default — `api.ts`. */
  remove?(key: string): Promise<unknown>;
  /** Owner of the local mirror (`cacheUser.ts`); `null`/absent — there is no mirror. */
  readonly userId?: number | null;
}

/**
 * Deferred write of one table's widths to the server.
 *
 * Rules:
 * - a series of changes within `delayMs` gives one request;
 * - before `PUT` the changes are merged with the last known server value —
 *   columns this session did not touch are not overwritten;
 * - server state UNKNOWN (`readServer() === null`: `GET` has not arrived yet or
 *   failed, and with `retry: false` + `staleTime: Infinity` the failure holds for the whole
 *   session) — merged with the local `localStorage` mirror (last known
 *   server value + this session's edits, `L9-12`). Before that `PUT` carried only this
 *   session's changes and wiped the widths of other columns saved earlier;
 * - all widths default → `DELETE` the key (if it is known there is no key — nothing);
 * - a value the server already has is not written a second time;
 * - failure — silent and without retry: the person's next change will try again.
 */
export class ColumnWidthsWriter {
  private changes: Record<string, number> = {};

  private timer: ReturnType<typeof setTimeout> | undefined;

  constructor(
    private readonly tableDefId: number,
    private readonly deps: ColumnWidthsWriterDeps,
    private readonly defaultWidth: number = DefaultColumnWidth,
    private readonly delayMs: number = ColumnWidthsDebounceMs,
  ) {}

  /** Whether there are changes not yet sent to the server. */
  get pending(): boolean {
    return this.timer !== undefined;
  }

  /** The person changed the widths. */
  change(changed: ColumnWidthMap): void {
    const clean = sanitizeWidths(changed);
    if (Object.keys(clean).length === 0) return;

    this.changes = { ...this.changes, ...clean };
    if (this.timer !== undefined) clearTimeout(this.timer);
    this.timer = setTimeout(() => {
      this.flush();
    }, this.delayMs);
  }

  /** Discards changes not yet sent (width reset: otherwise they would resurrect). */
  discard(): void {
    if (this.timer !== undefined) clearTimeout(this.timer);
    this.timer = undefined;
    this.changes = {};
  }

  /** Sends what has accumulated immediately (unmount, table change). */
  flush(): void {
    if (this.timer !== undefined) clearTimeout(this.timer);
    this.timer = undefined;

    const changes = this.changes;
    this.changes = {};
    if (Object.keys(changes).length === 0) return;

    const key = columnWidthsKey(this.tableDefId);
    const server = this.deps.readServer();
    const base = server === null ? readCachedWidths(this.deps.userId ?? null, this.tableDefId) : (server ?? {});
    const next = widthDeviations({ ...base, ...changes }, this.defaultWidth);

    if (server !== null && JSON.stringify(next) === JSON.stringify(server ?? {})) return;

    if (Object.keys(next).length === 0) {
      this.deps.writeServer(undefined);
      const remove = this.deps.remove ?? deletePreference;
      void remove(key).catch((error: unknown) => {
        reportFailure(key, error);
      });
      return;
    }

    this.deps.writeServer(next);
    const put = this.deps.put ?? putPreference;
    void put(key, next).catch((error: unknown) => {
      reportFailure(key, error);
    });
  }
}

/** What the hook gives the grid. */
interface ColumnWidths {
  /** Deviations from the default width; the other columns — `DefaultColumnWidth`. */
  readonly widths: ColumnWidthMap;
  /** Width change (the result of `widthsFromEvent`). */
  readonly onResize: (changed: ColumnWidthMap) => void;
  /** «Reset width» (D-234): removes the user's widths — template/default ones remain. */
  readonly reset: () => void;
}

interface LocalState {
  readonly tableDefId: number;
  readonly widths: Record<string, number>;
  /** The person changed this table's widths: their choice is fresher than the server. */
  readonly touched: boolean;
}

function upsertPreference(
  current: UserPreference[] | undefined,
  key: string,
  value: Record<string, number> | undefined,
): UserPreference[] | undefined {
  // ⚠ No cache yet — we do not invent one: the `GET` response will arrive by itself.
  if (current === undefined || !Array.isArray(current)) return current;

  const rest = current.filter((item) => item.key !== key);
  if (value === undefined) return rest;

  return [...rest, { key, value, updatedAt: new Date().toISOString() } as UserPreference];
}

/**
 * Column widths of table `tableDefId` for the current user.
 *
 * ⚠ Reads the same `['me','preferences']` query as the shell
 * (`usePreferenceSync`), with the same options: `GET` — once per session.
 * After a write the query cache is updated, so another period of the same table
 * opens already with the new widths.
 */
export function useColumnWidths(
  tableDefId: number,
  defaultWidth: number = DefaultColumnWidth,
): ColumnWidths {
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
    widths: readCachedWidths(userId, tableDefId),
    touched: false,
  }));

  // Another table — another state (derived state during render, without an effect).
  let local = state;
  if (state.tableDefId !== tableDefId) {
    local = { tableDefId, widths: readCachedWidths(userId, tableDefId), touched: false };
    setState(local);
  }

  const server = useMemo(
    () => (query.data === undefined ? undefined : serverColumnWidths(query.data, tableDefId)),
    [query.data, tableDefId],
  );

  // The server wins over the cache — until the person changes the widths themselves.
  const widths = !local.touched && server !== undefined ? server : local.widths;

  // The server value becomes the cache of the next first render.
  useEffect(() => {
    if (!local.touched && server !== undefined) writeCachedWidths(userId, tableDefId, server);
  }, [local.touched, server, tableDefId, userId]);

  const writer = useRef<ColumnWidthsWriter | null>(null);
  useEffect(() => {
    const key = columnWidthsKey(tableDefId);
    const current = new ColumnWidthsWriter(
      tableDefId,
      {
        readServer: () => {
          const data = queryClient.getQueryData<UserPreference[]>(PreferencesQueryKey);
          return data === undefined ? null : serverColumnWidths(data, tableDefId);
        },
        writeServer: (value) => {
          queryClient.setQueryData<UserPreference[] | undefined>(PreferencesQueryKey, (old) =>
            upsertPreference(old, key, value),
          );
        },
        userId,
      },
      defaultWidth,
    );
    writer.current = current;

    return () => {
      // Unmount or another table: what has accumulated is not lost.
      current.flush();
      if (writer.current === current) writer.current = null;
    };
  }, [tableDefId, defaultWidth, queryClient, userId]);

  const onResize = useCallback(
    (changed: ColumnWidthMap) => {
      const clean = sanitizeWidths(changed);
      if (Object.keys(clean).length === 0) return;

      const next = widthDeviations({ ...widths, ...clean }, defaultWidth);
      writeCachedWidths(userId, tableDefId, next);
      setState({ tableDefId, widths: next, touched: true });
      writer.current?.change(clean);
    },
    [widths, defaultWidth, tableDefId, userId],
  );

  const reset = useCallback(() => {
    const key = columnWidthsKey(tableDefId);
    writer.current?.discard();
    writeCachedWidths(userId, tableDefId, {});
    setState({ tableDefId, widths: {}, touched: true });

    // There is no key on the server anymore — nothing to delete (and we do not invent a cache).
    const data = queryClient.getQueryData<UserPreference[]>(PreferencesQueryKey);
    if (data !== undefined && serverColumnWidths(data, tableDefId) === undefined) return;

    queryClient.setQueryData<UserPreference[] | undefined>(PreferencesQueryKey, (old) =>
      upsertPreference(old, key, undefined),
    );
    void deletePreference(key).catch((error: unknown) => {
      reportFailure(key, error);
    });
  }, [tableDefId, queryClient, userId]);

  return { widths, onResize, reset };
}
