import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { showApiError, showWarning } from '@/shared/ui/notify';
import type { QueryContext, QueryResult, TableQuery } from '../tableQuery';
import { EmptyQuery, isEmptyQuery } from '../tableQueryBasics';
import { ViewPrefix } from './pageCache';
import type { SliceFrame } from './pageFetch';
import type { QueryView } from './usePagedSlice';

type Module = typeof import('./serverQuery');
const load = (): Promise<Module> => import('./serverQuery');

interface Applied extends QueryView {
  readonly query: TableQuery;
  readonly result: QueryResult;
}

export interface ServerQuery {
  /** The table is longer than one page: this is its engine. Otherwise the local one, no requests here. */
  readonly long: boolean;
  /** The view on the screen is of the current query. */
  readonly current: boolean;
  /** The frozen view; `null` - the natural order is shown. */
  readonly view: Applied | null;
  /** The query is on its way: the grid still shows the rows of the previous one. */
  readonly busy: boolean;
  /** Rows of the view that no longer match after edits (#1434; kept per view, whatever pages are loaded). */
  readonly staleCount: number;
  /** Judges the edited rows of the view again. */
  readonly mark: (rows: TableSliceDto, edited: Iterable<string>, context: QueryContext) => void;
  readonly refresh: () => void;
  /** Apply, a sort click, a removed condition: unsaved edits are saved first, a refused save leaves the query as it was. */
  readonly change: (next: TableQuery) => void;
  readonly distinct: (columnCode: string) => ReturnType<Module['readDistinct']>;
  /** An own row added while a view is shown goes to its end, as in the local engine. */
  readonly append: (rowKey: string) => void;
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
): ServerQuery {
  const client = useQueryClient();
  const at = useMemo(() => ({ tableInstanceId, periodKey }), [tableInstanceId, periodKey]);
  // Read at render: the grid renders again with every new frame (`usePagedSlice` observes it).
  const frame = client.getQueryData<SliceFrame>(queryKeys.slices.frame(tableInstanceId, periodKey));
  const enabled = frame !== undefined && frame.totalRows > frame.pageRows;
  const [view, setView] = useState<Applied | null>(null);
  const [seq, setSeq] = useState(0);
  const [busy, setBusy] = useState(false);
  const [marked, setMarked] = useState({ token: '', count: 0 });
  const viewRef = useRef(view);
  viewRef.current = view;
  const live = useRef({ setQuery, columnName });
  live.current = { setQuery, columnName };

  const text = useMemo(() => JSON.stringify(query), [query]);
  const none = isEmptyQuery(query);
  useEffect(() => {
    const leave = (): void => {
      const token = viewRef.current?.token;
      if (token !== undefined) void load().then((module) => module.leaveView(client, at, token));
    };
    if (!enabled || none) {
      leave();
      setView(null);
      setBusy(false);
      return undefined;
    }
    // Back to the query on the screen (a refused save, a failed request): nothing to ask.
    if (viewRef.current !== null && JSON.stringify(viewRef.current.query) === text && viewRef.current.token.endsWith(`:${String(seq)}`)) return undefined;

    const abort = new AbortController();
    setBusy(true);
    void load()
      .then((module) => (abort.signal.aborted ? null : module.runQuery(client, documentId, at, JSON.parse(text) as TableQuery, abort.signal)))
      .then((outcome) => {
        if (outcome === null || abort.signal.aborted) return;
        setBusy(false);
        if (outcome.kind === 'columnsGone') {
          showWarning(t('grid.query.columnGone', { columns: outcome.columns.map(live.current.columnName).join(', ') }));
          live.current.setQuery(outcome.query);
          return;
        }
        leave();
        const drop = (rowKeys: readonly string[]): void => {
          const gone = new Set(rowKeys);
          setView((now) => (now === null ? null : { ...now, order: now.order.filter((rowKey) => !gone.has(rowKey)) }));
        };
        setView({
          token: `${ViewPrefix}${String((applies += 1))}:${String(seq)}`,
          order: outcome.result.order,
          onGone: drop,
          query: JSON.parse(text) as TableQuery,
          result: outcome.result,
        });
      })
      .catch((error: unknown) => {
        if (abort.signal.aborted) return;
        // ⛔ Never the unfiltered rows under the condition's chip: the query goes back to what is on the screen.
        setBusy(false);
        showApiError(error);
        live.current.setQuery(viewRef.current?.query ?? EmptyQuery);
      });

    return () => abort.abort();
  }, [client, documentId, at, enabled, none, text, seq]);

  const change = useCallback(
    (next: TableQuery): void => {
      if (!enabled || isEmptyQuery(next)) live.current.setQuery(next);
      else void load().then((module) => module.afterSaving(() => live.current.setQuery(next)), showApiError);
    },
    [enabled],
  );
  const refresh = useCallback(() => {
    void load().then((module) => module.afterSaving(() => setSeq((n) => n + 1)), showApiError);
  }, []);
  const distinct = useCallback((columnCode: string) => load().then((module) => module.readDistinct(documentId, at, columnCode)), [documentId, at]);
  const append = useCallback((rowKey: string) => setView((now) => (now === null ? null : { ...now, order: [...now.order, rowKey] })), []);

  const mark = useCallback(
    (rows: TableSliceDto, edited: Iterable<string>, context: QueryContext): void => {
      const now = viewRef.current;
      if (now === null || now.query.filters.length === 0) return;
      const { token, query: shown } = now;
      void load().then((module) => {
        const count = module.markEdited(client, at, token, rows, shown, edited, context);
        setMarked((known) => (known.token === token && known.count === count ? known : { token, count }));
      });
    },
    [client, at],
  );

  const shown = enabled && !none ? view : null;

  return {
    long: enabled, current: shown !== null && !busy && JSON.stringify(shown.query) === text, view: shown, busy, staleCount: marked.token === shown?.token ? marked.count : 0, mark, refresh, change, distinct, append,
  };
}
