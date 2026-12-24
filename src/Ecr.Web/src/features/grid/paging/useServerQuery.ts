import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { TableSliceDto } from '@/api/types';
import { showApiError } from '@/shared/ui/notify';
import { usePendingSlice } from '../pendingStore';
import type { QueryContext, QueryResult, TableQuery } from '../tableQuery';
import { isEmptyQuery, NoStaleRows } from '../tableQueryBasics';
import type { ServerTotals } from '../totalsWatermark';
import { manualCountOptions } from './manualCount';
import { ViewPrefix } from './pageCache';
import type { SliceFrame } from './pageFetch';
import type { QueryView } from './usePagedSlice';

type Asked = import('./serverQuery').AskedQuery;
type Module = typeof import('./serverQuery');
export const loadQueryModule = (): Promise<Module> => import('./serverQuery');

export interface Applied extends QueryView {
  readonly query: TableQuery;
  /** The query with «only rows with manual values», as it was asked. */
  readonly asked: Asked;
  /** The set of manual cells it was made of, and when. */
  readonly manualToken: string | null;
  readonly askedAt: number;
  readonly result: QueryResult;
  /** Totals of its data rows, as they came with the Apply. */
  readonly totals: ServerTotals | undefined;
}

export interface ServerQuery {
  /** The table is longer than one page: this is its engine. Otherwise the local one, no requests here. */
  readonly long: boolean;
  /** Nothing more to wait for: the view of the current query is on the screen, the query is `failed`, or there is none. */
  readonly current: boolean;
  /** The query could not be run and no earlier view was there: it is kept, said to be not applied, the natural order is shown. */
  readonly failed: boolean;
  /** The frozen view; `null` - the natural order is shown. */
  readonly view: Applied | null;
  /** The query is on its way: the grid still shows the rows of the previous one. */
  readonly busy: boolean;
  /** Rows of the view that no longer match after edits (#1434; kept per view, whatever pages are loaded). */
  readonly staleRows: ReadonlySet<string>;
  /** Judges the rows of the view again: the edited ones and what a recalculation changed. */
  readonly mark: (rows: TableSliceDto, edited: Iterable<string>, context: QueryContext) => void;
  readonly refresh: () => void;
  /** Apply, a sort click, a removed condition: unsaved edits are saved first, a refused save leaves the query as it was. */
  readonly change: (next: TableQuery) => void;
  /** «Only rows with manual values» of a long table; on - after unsaved edits are saved, as `change`. */
  readonly filterManual: (on: boolean) => void;
  /** The place in the table's order of a row that is not loaded; `null` - the row is gone (said here). */
  readonly locate: (rowKey: string, ask: boolean) => Promise<number | null>;
  readonly distinct: (columnCode: string, search: string, signal: AbortSignal) => ReturnType<Module['readDistinct']>;
  /** An own row added while a view is shown goes to its end, as in the local engine. */
  readonly append: (rowKey: string) => void;
}

/** What the server's answer may change around the view. */
export interface QueryHost {
  readonly setQuery: (next: TableQuery) => void;
  readonly setManual: (on: boolean) => void;
  readonly columnName: (columnCode: string) => string;
}

let applies = 0;

/**
 * Filter and sort of a table longer than one page (DESIGN-doc-server-paging §2): one `POST …/query` per Apply, the order then FIXED until
 * «Refresh»; the rows come by key (`usePagedSlice`, `options.view`). The state is here because the grid needs the view before the rows;
 * what it does is a lazy chunk (`serverQuery.ts`).
 */
export function useServerQuery(
  documentId: number,
  tableInstanceId: number,
  periodKey: number,
  query: TableQuery,
  setQuery: (next: TableQuery) => void,
  columnName: (columnCode: string) => string,
  manual = false,
  setManual: (on: boolean) => void = () => undefined,
): ServerQuery {
  const client = useQueryClient();
  const at = useMemo(() => ({ tableInstanceId, periodKey }), [tableInstanceId, periodKey]);
  // Read at render: the grid renders again with every new frame (`usePagedSlice` observes it).
  const frame = client.getQueryData<SliceFrame>(queryKeys.slices.frame(tableInstanceId, periodKey));
  const enabled = frame !== undefined && frame.totalRows > frame.pageRows;
  const [view, setView] = useState<Applied | null>(null);
  const [seq, setSeq] = useState(0);
  const [busy, setBusy] = useState(false);
  const [failed, setFailed] = useState(false);
  const [marked, setMarked] = useState<{ readonly token: string; readonly rows: ReadonlySet<string> }>({ token: '', rows: NoStaleRows });
  const viewRef = useRef(view);
  viewRef.current = view;
  const live = useRef({ setQuery, columnName, setManual });
  live.current = { setQuery, columnName, setManual };

  // The marks of the view have no lifetime of their own (`viewState.ts`): the grid takes them along.
  const gone = useRef(false);
  useEffect(() => {
    gone.current = false;
    return () => {
      gone.current = true;
      const token = viewRef.current?.token;
      if (token !== undefined) void loadQueryModule().then((module) => module.leaveView(client, at, token));
    };
  }, [client, at]);

  const text = useMemo(() => JSON.stringify(manual ? { ...query, manualOnly: true } : query), [query, manual]);
  const none = isEmptyQuery(query) && !manual;
  useEffect(() => {
    setFailed(false);
    const leave = (): void => {
      const token = viewRef.current?.token;
      if (token !== undefined) void loadQueryModule().then((module) => module.leaveView(client, at, token));
    };
    if (!enabled || none) {
      leave();
      setView(null);
      setBusy(false);
      return undefined;
    }
    // Back to the query on the screen (a refused save, a failed request): nothing to ask.
    if (viewRef.current !== null && JSON.stringify(viewRef.current.asked) === text && viewRef.current.token.endsWith(`:${String(seq)}`)) return undefined;

    const abort = new AbortController();
    setBusy(true);
    const view = viewRef.current;
    void loadQueryModule()
      .then((module) => (abort.signal.aborted ? null : module.applyQuery(client, documentId, at, JSON.parse(text) as Asked, view, live.current, abort.signal)))
      .then(
        (outcome) => {
          if (outcome === null || abort.signal.aborted) return;
          setBusy(false);
          if (outcome === 'failed') setFailed(true);
          if (typeof outcome === 'string') return;
          leave();
          setView({
            ...outcome,
            token: `${ViewPrefix}${String((applies += 1))}:${String(seq)}`,
            onGone: (rowKeys) => {
              const gone = new Set(rowKeys);
              setView((now) => (now === null ? null : { ...now, order: now.order.filter((rowKey) => !gone.has(rowKey)) }));
            },
          });
        },
        // The chunk itself did not load.
        (error: unknown) => {
          if (abort.signal.aborted) return;
          setBusy(false);
          setFailed(true);
          showApiError(error);
        },
      );

    return () => abort.abort();
  }, [client, documentId, at, enabled, none, text, seq]);

  const change = useCallback(
    (next: TableQuery): void => {
      if (!enabled || isEmptyQuery(next)) live.current.setQuery(next);
      else void loadQueryModule().then((module) => module.afterSaving(() => live.current.setQuery(next)), showApiError);
    },
    [enabled],
  );
  const filterManual = useCallback(
    (on: boolean): void => {
      if (!on) live.current.setManual(false);
      else void loadQueryModule().then((module) => module.afterSaving(() => live.current.setManual(true)), showApiError);
    },
    [],
  );
  const refresh = useCallback(() => {
    void loadQueryModule().then((module) => module.afterSaving(() => setSeq((n) => n + 1)), showApiError);
  }, []);
  const distinct = useCallback(
    (columnCode: string, search: string, signal: AbortSignal) => loadQueryModule().then((module) => module.readDistinct(documentId, at, columnCode, search, signal)),
    [documentId, at],
  );
  const locate = useCallback((rowKey: string, ask: boolean) => loadQueryModule().then((module) => module.locateRow(client, documentId, at, rowKey, ask)), [client, documentId, at]);
  const append = useCallback((rowKey: string) => setView((now) => (now === null ? null : { ...now, order: [...now.order, rowKey] })), []);

  const mark = useCallback(
    (rows: TableSliceDto, edited: Iterable<string>, context: QueryContext): void => {
      const now = viewRef.current;
      if (now === null || now.query.filters.length === 0) return;
      const { token, query: shown } = now;
      void loadQueryModule().then((module) => {
        if (gone.current || viewRef.current?.token !== token) return;
        const stale = module.markStale(client, at, token, rows, shown, edited, context);
        setMarked((known) => {
          const next = module.sameOrNext(known.token === token ? known.rows : NoStaleRows, stale);
          return known.token === token && next === known.rows ? known : { token, rows: next };
        });
      });
    },
    [client, at],
  );

  const shown = enabled && !none ? view : null;

  // The set of manual cells changed under an active filter (a save, a value given back, somebody else): asked again, once per answer - and only when nothing is
  // unsaved here: a row somebody types in does not leave the screen before its value is saved.
  const unsaved = usePendingSlice(tableInstanceId, periodKey).size > 0;
  const marks = useQuery({ ...manualCountOptions(documentId, tableInstanceId, periodKey), enabled: enabled && manual });
  useEffect(() => {
    if (unsaved || shown === null || shown.manualToken === null || marks.data === undefined) return;
    if (marks.dataUpdatedAt > shown.askedAt && marks.data.token !== shown.manualToken) setSeq((n) => n + 1);
  }, [marks.data, marks.dataUpdatedAt, shown, unsaved]);

  return {
    long: enabled, current: none || failed || (shown !== null && !busy && JSON.stringify(shown.asked) === text), failed, view: shown, busy, staleRows: marked.token === shown?.token ? marked.rows : NoStaleRows, mark, refresh, change, filterManual, locate, distinct, append,
  };
}
