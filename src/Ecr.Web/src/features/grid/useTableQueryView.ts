import { useCallback, useMemo, useRef, useState } from 'react';
import type { TableSliceDto } from '@/api/types';
import type { QueryContext, QueryResult, TableQuery } from './tableQuery';
import { isEmptyQuery, type TableQueryEngine } from './tableQueryBasics';

export interface TableQueryView {
  /** The slice the grid shows (the same object as `base` when there is no query). */
  readonly view: TableSliceDto | undefined;
  readonly result: QueryResult | null;
  /** Keys of rows added after the query was applied (at the bottom, marked). */
  readonly newKeys: ReadonlySet<string>;
  /** Re-apply the query (with the current values). */
  readonly refresh: () => void;
}

interface Baseline {
  readonly queryKey: string;
  readonly seq: number;
  readonly result: QueryResult;
  readonly known: ReadonlySet<string>;
}

/**
 * The view of a slice under a query (AC-D).
 *
 * ⛔ Membership and order are computed ONCE — on a query change, the first slice or "Refresh" — and then held by
 * `rowKey`: editing a row so it no longer matches neither removes nor moves it until the query is applied again.
 * New rows (absent when applied) go to the bottom. Edited values are read from `contextRef` at the moment of
 * applying, so `pending` is NOT a dependency: typing in a cell does not rebuild the view.
 * The engine is lazy (`tableQueryBasics.ts`): while it loads, the grid shows the unfiltered slice.
 */
export function useTableQueryView(
  base: TableSliceDto | undefined,
  query: TableQuery,
  contextRef: { readonly current: QueryContext },
  engine: TableQueryEngine | null,
): TableQueryView {
  const [seq, setSeq] = useState(0);
  const baseline = useRef<Baseline | null>(null);
  const refresh = useCallback(() => setSeq((n) => n + 1), []);
  const queryKey = useMemo(() => JSON.stringify(query), [query]);

  return useMemo(() => {
    if (base === undefined || isEmptyQuery(query) || engine === null) {
      baseline.current = null;
      return { view: base, result: null, newKeys: EmptyKeys, refresh };
    }
    let current = baseline.current;
    if (current === null || current.queryKey !== queryKey || current.seq !== seq) {
      const result = engine.applyQuery(base, query, contextRef.current);
      current = { queryKey, seq, result, known: new Set(base.rows.map((row) => row.rowKey)) };
      baseline.current = current;
    }
    const byKey = new Map(base.rows.map((row) => [row.rowKey, row]));
    const rows = [];
    for (const key of current.result.order) {
      const row = byKey.get(key);
      if (row !== undefined) rows.push(row);
    }
    const newKeys = new Set<string>();
    for (const row of base.rows) {
      if (!current.known.has(row.rowKey)) {
        rows.push(row);
        newKeys.add(row.rowKey);
      }
    }

    const view = asViewOf({ ...base, rows }, base);

    return { view, result: current.result, newKeys, refresh };
  }, [base, query, queryKey, seq, refresh, contextRef, engine]);
}

const EmptyKeys: ReadonlySet<string> = new Set();

const viewBases = new WeakMap<TableSliceDto, TableSliceDto>();

/** Marks `view` as a view of `base` (`wholeTableOf`). */
export function asViewOf(view: TableSliceDto, base: TableSliceDto): TableSliceDto {
  viewBases.set(view, base);

  return view;
}

/** The whole table behind a filtered view: the grid's columns must not depend on which rows the filter shows. */
export const wholeTableOf = (slice: TableSliceDto): TableSliceDto => viewBases.get(slice) ?? slice;
