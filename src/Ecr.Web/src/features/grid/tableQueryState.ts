import { useCallback, useState } from 'react';
import { EmptyQuery, type TableQuery } from './tableQuery';

/**
 * Стан запиту таблиці: сеанс (`sessionStorage`) + посилання (`?tq=`), не БД і не між входами (Q5).
 * Ключ — `TableDefId`: той самий фільтр бачать інші місяці й копії аркуша цієї таблиці (Q2).
 * ⛔ Зміна запиту НЕ чіпає React Query: ні ключів, ні запитів (AC-P, 100 користувачів).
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

/** Початковий запит таблиці: посилання → сеанс → порожній. */
export function loadQuery(tableDefId: number | undefined): TableQuery {
  if (tableDefId === undefined) return EmptyQuery;
  const fromUrl = sane(readUrlMap()[String(tableDefId)]);
  if (fromUrl !== null) return fromUrl;
  try {
    const stored = window.sessionStorage.getItem(StoragePrefix + String(tableDefId));
    return stored === null ? EmptyQuery : (sane(JSON.parse(stored)) ?? EmptyQuery);
  } catch {
    return EmptyQuery;
  }
}

/** Пише запит у сеанс і в посилання (replaceState — без запису в історію й без перерендеру роутера). */
export function saveQuery(tableDefId: number | undefined, query: TableQuery): void {
  if (tableDefId === undefined || typeof window === 'undefined') return;
  const empty = query.filters.length === 0 && query.sort.length === 0;
  try {
    if (empty) window.sessionStorage.removeItem(StoragePrefix + String(tableDefId));
    else window.sessionStorage.setItem(StoragePrefix + String(tableDefId), JSON.stringify(query));
  } catch { /* сховище недоступне — лишається посилання */ }
  const map = readUrlMap();
  if (empty) delete map[String(tableDefId)];
  else map[String(tableDefId)] = query;
  const url = new URL(window.location.href);
  if (Object.keys(map).length === 0) url.searchParams.delete(UrlParam);
  else url.searchParams.set(UrlParam, encode(map));
  window.history.replaceState(window.history.state, '', url);
}

export function useTableQueryState(tableDefId: number | undefined): readonly [TableQuery, (next: TableQuery) => void] {
  const [query, setQueryState] = useState<TableQuery>(() => loadQuery(tableDefId));
  const setQuery = useCallback(
    (next: TableQuery) => {
      setQueryState(next);
      saveQuery(tableDefId, next);
    },
    [tableDefId],
  );

  return [query, setQuery];
}
