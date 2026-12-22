import { useEffect, useState } from 'react';
import type { RowDto } from '@/api/types';
import type { QuerySort, TableQuery } from './tableQuery';

/**
 * The small, eagerly loaded part of the table filter/sort feature (integ-table-filter-sort).
 *
 * ⛔ The engine (`tableQuery.ts`) and the query bar are NOT statically imported by the grid: they would push the grid
 * chunk over the client budget (`scripts/check-bundle-budget.mjs`, 185 KB gzip). The grid imports values only from
 * here; the engine is loaded with `import()` when a query is non-empty or the query bar is shown.
 */

export const EmptyQuery: TableQuery = { filters: [], sort: [] };

export function isEmptyQuery(query: TableQuery): boolean {
  return query.filters.length === 0 && query.sort.length === 0;
}

/** A row that carries data (not structure): not Group/Header/Balance/Note. Every «N rows» on the screen counts these. */
export function isDataRow(row: Pick<RowDto, 'rowKind'>): boolean {
  const kind = row.rowKind;
  return kind !== 'Group' && kind !== 'Header' && kind !== 'Balance' && kind !== 'Note';
}

/**
 * Next sort state after a header click: asc → desc → removed.
 * Without Shift — a single level (replaces the others); with Shift — adds/toggles this column's level, keeps the rest.
 */
export function nextSort(sort: readonly QuerySort[], col: string, additive: boolean): readonly QuerySort[] {
  const current = sort.find((item) => item.col === col);
  const step = (dir: 'asc' | 'desc' | undefined): QuerySort | null =>
    dir === undefined ? { col, dir: 'asc' } : dir === 'asc' ? { col, dir: 'desc' } : null;
  const next = step(current?.dir);
  if (additive) {
    const rest = sort.filter((item) => item.col !== col);
    if (next === null) return rest;
    return current === undefined ? [...rest, next] : sort.map((item) => (item.col === col ? next : item));
  }

  return next === null ? [] : [next];
}

/** The lazy filter/sort engine module. */
export type TableQueryEngine = typeof import('./tableQuery');

let loaded: TableQueryEngine | null = null;
let loading: Promise<TableQueryEngine> | null = null;

/** The engine if its module is already loaded, otherwise `null`. */
export function loadedTableQueryEngine(): TableQueryEngine | null {
  return loaded;
}

/** Loads the engine (once per app). */
export function loadTableQueryEngine(): Promise<TableQueryEngine> {
  return (loading ??= import('./tableQuery').then((module) => (loaded = module)));
}

/**
 * The engine for the grid: read synchronously when already loaded (the query bar loads it before the user can apply
 * anything, so Apply costs one render), otherwise loaded when `needed` (a query restored from the link or session).
 */
export function useTableQueryEngine(needed: boolean): TableQueryEngine | null {
  const [engine, setEngine] = useState(loaded);

  useEffect(() => {
    if (needed && engine === null) void loadTableQueryEngine().then(setEngine);
  }, [needed, engine]);

  return engine ?? loaded;
}

/** No stale rows (a stable empty set: the grid columns do not rebuild for it). */
export const NoStaleRows: ReadonlySet<string> = new Set();
