import { startTransition, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { TableSliceDto } from '@/api/types';
import { rowIndexOf } from './rowIndex';
import type { QueryContext, QueryResult, TableQuery } from './tableQuery';
import { EmptyQuery, isEmptyQuery, type TableQueryEngine } from './tableQueryBasics';
import { runSliced } from './slicedWork';

export interface TableQueryView {
  /** The slice the grid shows (the same object as `base` when there is no query). */
  readonly view: TableSliceDto | undefined;
  readonly result: QueryResult | null;
  /** Keys of rows added after the query was applied (at the bottom, marked). */
  readonly newKeys: ReadonlySet<string>;
  /** Re-apply the query (with the current values). */
  readonly refresh: () => void;
  /** The query is being worked out in slices: the view and `result` are still those of `applied`. */
  readonly busy: boolean;
  /** The table and the values the view was worked out with: while they are the same, no shown row can have stopped matching. */
  readonly basis: { readonly base: TableSliceDto; readonly context: QueryContext } | null;
  /** The query the view was made with (`EmptyQuery` - none): what a cancelled change goes back to. */
  readonly applied: TableQuery;
}

/** Up to this many rows the query is worked out in the render itself (a few ms); more - in slices, with the page alive. */
export const SyncRows = 2000;

interface Baseline {
  readonly basis: { readonly base: TableSliceDto; readonly context: QueryContext };
  readonly query: TableQuery;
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
 * ⛔ fx-table-filter-freeze-counts: a long table is worked through in slices (`runSliced`); meanwhile the grid keeps the previous view and
 * `busy` is set. A newer query, a new slice or a cleared query cancels the older work.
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

  const [finished, setFinished] = useState(0);
  const empty = isEmptyQuery(query);

  useEffect(() => {
    if (base === undefined || empty || engine === null || base.rows.length <= SyncRows) return undefined;
    if (isFresh(baseline.current, queryKey, seq)) return undefined;

    const basis = { base, context: contextRef.current };

    return runSliced(engine.applyQuerySteps(base, query, basis.context), (result) => {
      baseline.current = { basis, query, queryKey, seq, result, known: keysOf(base) };
      startTransition(() => setFinished((n) => n + 1));
    });
  }, [base, query, queryKey, empty, seq, contextRef, engine]);

  return useMemo(() => {
    if (base === undefined || empty || engine === null) {
      baseline.current = null;
      return { view: base, result: null, newKeys: EmptyKeys, refresh, busy: false, basis: null, applied: EmptyQuery };
    }
    if (base.rows.length <= SyncRows && !isFresh(baseline.current, queryKey, seq)) {
      const basis = { base, context: contextRef.current };
      const result = engine.applyQuery(base, query, basis.context);
      baseline.current = { basis, query, queryKey, seq, result, known: keysOf(base) };
    }
    const current = baseline.current;
    if (current === null) return { view: base, result: null, newKeys: EmptyKeys, refresh, busy: true, basis: null, applied: EmptyQuery };

    const { view, newKeys } = viewOf(base, current);

    return { view, result: current.result, newKeys, refresh, busy: !isFresh(current, queryKey, seq), basis: current.basis, applied: current.query };
  }, [base, query, queryKey, empty, seq, refresh, contextRef, engine, finished]);
}

function isFresh(baseline: Baseline | null, queryKey: string, seq: number): boolean {
  return baseline !== null && baseline.queryKey === queryKey && baseline.seq === seq;
}

function keysOf(slice: TableSliceDto): ReadonlySet<string> {
  return new Set(slice.rows.map((row) => row.rowKey));
}

interface MadeView {
  readonly view: TableSliceDto;
  readonly newKeys: ReadonlySet<string>;
}

/** Views by baseline: the same slice and the same baseline give the same object, so a pending query rebuilds nothing in the grid. */
const madeViews = new WeakMap<Baseline, { readonly base: TableSliceDto; readonly made: MadeView }>();

function viewOf(base: TableSliceDto, current: Baseline): MadeView {
  const known = madeViews.get(current);
  if (known?.base === base) return known.made;

  const byKey = rowIndexOf(base);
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
  const view = { ...base, rows };
  viewBases.set(view, base);
  const made = { view, newKeys };
  madeViews.set(current, { base, made });

  return made;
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
