import type { QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { SliceAddress } from './pageCache';

/**
 * Per-view state (`['table-slice', inst, period, 'view', queryHash]`, DESIGN §3 R4). ⛔ The #1434 "edited out of the filter"
 * set lives HERE, keyed by `rowKey`, not in page entries: the 12-page LRU may drop and re-read any page, and a re-read page
 * takes its hatch mark from this set. Never evicted by the LRU; «Refresh» (a new query) starts a new view.
 */
export interface ViewState {
  /** Rows shown by the frozen view that no longer match its conditions after an edit. */
  readonly hatch: ReadonlySet<string>;
}

const Empty: ViewState = { hatch: new Set() };

export function viewStateOf(client: QueryClient, at: SliceAddress, queryHash: string): ViewState {
  return client.getQueryData<ViewState>(queryKeys.slices.view(at.tableInstanceId, at.periodKey, queryHash)) ?? Empty;
}

/**
 * Merges the local predicate's verdict for the EDITED rows (`rowKey → still matches`) into the view's hatch set.
 * Rows not named keep their mark: the set does not depend on which pages are loaded.
 */
export function mergeHatch(client: QueryClient, at: SliceAddress, queryHash: string, verdicts: ReadonlyMap<string, boolean>): ViewState {
  const current = viewStateOf(client, at, queryHash);
  const hatch = new Set(current.hatch);
  for (const [rowKey, matches] of verdicts) {
    if (matches) hatch.delete(rowKey);
    else hatch.add(rowKey);
  }
  const next: ViewState = { ...current, hatch };
  client.setQueryData(queryKeys.slices.view(at.tableInstanceId, at.periodKey, queryHash), next);

  return next;
}

/** «Refresh»: the view is re-queried, its marks start empty. */
export function clearView(client: QueryClient, at: SliceAddress, queryHash: string): void {
  client.removeQueries({ queryKey: queryKeys.slices.view(at.tableInstanceId, at.periodKey, queryHash), exact: true });
}
