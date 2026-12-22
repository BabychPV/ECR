import { useEffect, useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import type { SliceFrame } from './pageFetch';
import type { PagedTotals, TotalsStatus } from './pagedTotals';

export interface PagedTotalsState {
  readonly status: TotalsStatus;
  readonly view: PagedTotals['view'] | null;
}

const Loading: PagedTotalsState = { status: 'loading', view: null };

/**
 * Server totals of a table longer than one page; `null` - the table fits one page, its totals are summed here (`gridTotals.ts`).
 * The work is in a lazy chunk (`pagedTotals.ts`), asked for after the first screen is painted.
 */
export function usePagedTotals(documentId: number, tableInstanceId: number, periodKey: number, frame: SliceFrame | undefined, hidden: boolean): PagedTotalsState | null {
  const client = useQueryClient();
  const long = frame !== undefined && frame.totalRows > frame.pageRows;
  const key = `${String(tableInstanceId)}:${String(periodKey)}`;
  const [state, setState] = useState<PagedTotalsState & { readonly key: string }>({ ...Loading, key });
  const engine = useRef<PagedTotals | null>(null);
  // A hidden grid asks nothing; shown again, it asks if the table was read meanwhile (`ask` skips a read it already asked for).
  const wanted = useRef<SliceFrame | undefined>(undefined);
  wanted.current = hidden ? undefined : frame;

  useEffect(() => {
    if (!long) return undefined;
    let live = true;
    void import('./pagedTotals').then(
      ({ createPagedTotals }) => {
        if (!live) return;
        const made = createPagedTotals(client, documentId, { tableInstanceId, periodKey }, (status) => {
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
