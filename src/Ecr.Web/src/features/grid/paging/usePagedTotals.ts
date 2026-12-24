import { useEffect, useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import type { SliceFrame } from './pageFetch';
import { stopOwnEdits } from './ownEdits';
import type { PagedTotals, TotalsStatus } from './pagedTotals';
import type { Applied } from './useServerQuery';

export interface PagedTotalsState {
  readonly status: TotalsStatus;
  readonly view: PagedTotals['view'] | null;
}

const Loading: PagedTotalsState = { status: 'loading', view: null };

/**
 * Server totals of a table longer than one page, `view` - of the rows of a filtered view (its own totals, by the same rules); `null` - the table fits one page, its totals are summed here (`gridTotals.ts`).
 * The work is in a lazy chunk (`pagedTotals.ts`), asked for after the first screen is painted.
 */
export function usePagedTotals(documentId: number, tableInstanceId: number, periodKey: number, frame: SliceFrame | undefined, hidden: boolean, view: Applied | null): PagedTotalsState | null {
  const client = useQueryClient();
  const long = frame !== undefined && frame.totalRows > frame.pageRows;
  const token = view?.token ?? '';
  const key = `${String(tableInstanceId)}:${String(periodKey)}:${token}`;
  const viewRef = useRef(view);
  viewRef.current = view;
  const [state, setState] = useState<PagedTotalsState & { readonly key: string }>({ ...Loading, key });
  const engine = useRef<PagedTotals | null>(null);
  // A hidden grid asks nothing; shown again, it asks if the table was read meanwhile (`ask` skips a read it already asked for).
  const wanted = useRef<SliceFrame | undefined>(undefined);
  wanted.current = hidden ? undefined : frame;

  // The grid is gone: nobody adds own edits to totals any more.
  useEffect(() => () => stopOwnEdits(client, { tableInstanceId, periodKey }), [client, tableInstanceId, periodKey]);

  useEffect(() => {
    if (!long) return undefined;
    let live = true;
    const applied = viewRef.current;
    const at = { tableInstanceId, periodKey };
    void Promise.all([import('./pagedTotals'), applied === null ? null : import('./serverQuery')]).then(
      ([{ createPagedTotals, tableTotals }, queries]) => {
        if (!live) return;
        const source =
          applied === null || queries === null
            ? tableTotals(documentId, at)
            : queries.viewTotals(documentId, at, applied.asked, applied.totals, () => viewRef.current?.order ?? applied.order);
        const made = createPagedTotals(client, at, source, (status) => {
          setState({ key, status, view: made.view });
        });
        engine.current = made;
        if (wanted.current !== undefined) made.ask(wanted.current);
      },
      () => {
        if (live) setState({ key, status: 'unavailable', view: null });
      },
    );

    return () => {
      live = false;
      engine.current?.stop();
      engine.current = null;
    };
  }, [long, client, documentId, tableInstanceId, periodKey, key]);

  useEffect(() => {
    if (wanted.current !== undefined) engine.current?.ask(wanted.current);
  }, [frame, hidden]);

  if (!long) return null;

  return state.key === key ? state : Loading;
}
