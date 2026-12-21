import { useCallback, useEffect, useState } from 'react';
import type { TableQuery } from './tableQuery';
import { EmptyQuery } from './tableQueryBasics';

/**
 * Table query state: the session (`sessionStorage`) + the link (`?tq=`), not the database and not across sign-ins (Q5).
 * Key — `TableDefId`: other months and sheet copies of this table see the same filter (Q2).
 * ⛔ A query change does NOT touch React Query: no keys, no requests (AC-P, 100 users).
 * ⛔ Review #1416: the link carries ONLY the sort (column codes + direction). Filters hold values the person typed, and a
 * URL lands in browser history, proxy/server logs and shared links — so filters live in this tab's session only. A filter
 * found in an older link is ignored and dropped from the address on the next write.
 */
const UrlParam = 'tq';
const StoragePrefix = 'ecr.tq.';

function encode(value: unknown): string {
  const bytes = new TextEncoder().encode(JSON.stringify(value));
  let binary = '';
  bytes.forEach((byte) => { binary += String.fromCharCode(byte); });

  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

function decode(text: string): unknown {
  try {
    const binary = atob(text.replace(/-/g, '+').replace(/_/g, '/'));
    return JSON.parse(new TextDecoder().decode(Uint8Array.from(binary, (char) => char.charCodeAt(0))));
  } catch {
    return null;
  }
}

function sane(value: unknown): TableQuery | null {
  if (typeof value !== 'object' || value === null) return null;
  const { filters, sort } = value as { filters?: unknown; sort?: unknown };
  if (!Array.isArray(filters) || !Array.isArray(sort)) return null;
  const okFilter = (f: unknown): boolean => typeof f === 'object' && f !== null && typeof (f as { col?: unknown }).col === 'string' && typeof (f as { op?: unknown }).op === 'string';
  const okSort = (s: unknown): boolean => typeof s === 'object' && s !== null && typeof (s as { col?: unknown }).col === 'string';

  return filters.every(okFilter) && sort.every(okSort) ? (value as TableQuery) : null;
}

function readUrlMap(): Record<string, unknown> {
  if (typeof window === 'undefined') return {};
  const raw = new URLSearchParams(window.location.search).get(UrlParam);
  const parsed = raw === null ? null : decode(raw);

  return typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed) ? (parsed as Record<string, unknown>) : {};
}

/** The sort of this table from the link; `null` — the link has none. Any filter in the link is ignored. */
function sortFromUrl(tableDefId: number): TableQuery['sort'] | null {
  const entry = readUrlMap()[String(tableDefId)];
  if (typeof entry !== 'object' || entry === null) return null;
  const query = sane({ filters: [], sort: (entry as { sort?: unknown }).sort });

  return query === null ? null : query.sort;
}

/** Initial table query: filters — session; sort — link → session; otherwise empty. */
export function loadQuery(tableDefId: number | undefined): TableQuery {
  if (tableDefId === undefined) return EmptyQuery;
  let stored: TableQuery = EmptyQuery;
  try {
    const text = window.sessionStorage.getItem(StoragePrefix + String(tableDefId));
    stored = text === null ? EmptyQuery : (sane(JSON.parse(text)) ?? EmptyQuery);
  } catch {
    stored = EmptyQuery;
  }
  const sort = sortFromUrl(tableDefId);

  return sort === null ? stored : { filters: stored.filters, sort };
}

/** Writes the query to the session and its sort to the link (replaceState — no history entry and no router re-render). */
export function saveQuery(tableDefId: number | undefined, query: TableQuery): void {
  if (tableDefId === undefined || typeof window === 'undefined') return;
  const empty = query.filters.length === 0 && query.sort.length === 0;
  try {
    if (empty) window.sessionStorage.removeItem(StoragePrefix + String(tableDefId));
    else window.sessionStorage.setItem(StoragePrefix + String(tableDefId), JSON.stringify(query));
  } catch { /* storage unavailable — the filter lasts until the page is left */ }
  const map = readUrlMap();
  if (query.sort.length === 0) delete map[String(tableDefId)];
  else map[String(tableDefId)] = { sort: query.sort };
  const url = new URL(window.location.href);
  if (Object.keys(map).length === 0) url.searchParams.delete(UrlParam);
  else url.searchParams.set(UrlParam, encode(map));
  window.history.replaceState(window.history.state, '', url);
}

export function useTableQueryState(tableDefId: number | undefined): readonly [TableQuery, (next: TableQuery) => void] {
  const [query, setQueryState] = useState<TableQuery>(() => loadQuery(tableDefId));
  // An older link with a filter (and its values): rewrite the address once, keeping only the sort.
  useEffect(() => {
    const entry = tableDefId === undefined ? undefined : readUrlMap()[String(tableDefId)];
    if (typeof entry === 'object' && entry !== null && 'filters' in entry) saveQuery(tableDefId, query);
    // Once per table (deps: `tableDefId` only): later changes go through `setQuery`.
  }, [tableDefId]);
  const setQuery = useCallback(
    (next: TableQuery) => {
      setQueryState(next);
      saveQuery(tableDefId, next);
    },
    [tableDefId],
  );

  return [query, setQuery];
}
