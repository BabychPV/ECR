import { useEffect, useState } from 'react';
import type { ColumnRegular } from '@revolist/revogrid';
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

/** `next` if its keys differ from `previous`, otherwise `previous` (keeps the identity — no column rebuild). */
export function sameOrNext(previous: ReadonlySet<string>, next: ReadonlySet<string>): ReadonlySet<string> {
  if (previous.size !== next.size) return next;
  for (const key of next) if (!previous.has(key)) return next;

  return previous;
}

/**
 * ✎ fx-table-filter-row-hatch: the row-level mark of a shown row that no longer matches the filter after an edit.
 *
 * The mark sits on the row's FIRST grid column (the row label, or the first data column when the table has no
 * labels): a side bar (`.ecr-row-stale`, an inset edge — not hatching, see `cellStateMeasured.test.ts`) plus
 * `aria-describedby` to the text "no longer matches the filter". Only the first column's `cellProperties` is wrapped,
 * and only while some row is stale; the other columns and the row models stay as they are.
 */
export function withStaleRowMark(
  columns: ColumnRegular[],
  stale: ReadonlySet<string>,
  describedBy: string,
  rowKeyOf: (model: unknown) => string,
): ColumnRegular[] {
  const first = columns[0];
  if (stale.size === 0 || first === undefined) return columns;
  const inner = first.cellProperties;
  const marked: ColumnRegular = {
    ...first,
    cellProperties: (props) => {
      const base = inner?.(props) ?? {};
      if (!stale.has(rowKeyOf(props.model))) return base;
      const own = base.class;
      const merged =
        typeof own === 'string'
          ? `${own} ecr-row-stale`
          : own !== null && typeof own === 'object'
            ? { ...(own as Record<string, boolean>), 'ecr-row-stale': true }
            : 'ecr-row-stale';

      const described = typeof base['aria-describedby'] === 'string' ? `${base['aria-describedby']} ${describedBy}` : describedBy;

      return { ...base, class: merged, 'data-row-stale': '', 'aria-describedby': described } as typeof base;
    },
  };

  return [marked, ...columns.slice(1)];
}
