import { useSyncExternalStore } from 'react';

/**
 * ✎ issue-recalc-action: the "Recalculate" action for the Issues item "results are stale" — THE SAME as in the page action row
 * (`useSheetActions().recalculate`: right, lock of approved/closed, confirmation, task). The action hook lives in
 * `DocumentActionBar`, while Issues is in the neighbouring `DocumentInspector`, so the action row only PUBLISHES the action here, and the list
 * reads it. There is no second mutation or second endpoint.
 *
 * ⚠ `run` is stable (reads the latest handler from `latest`), while the snapshot changes only when the visible changed: the inspector
 * renders on every cursor move (C1-02), extra updates are of no use to it.
 */
export interface IssueRecalcAction {
  readonly loading: boolean;
  readonly running: boolean;
  /** Why the action cannot be performed now (approved, closed); `null` — it can. */
  readonly blockedReason: string | null;
  readonly run: () => void;
}

export interface IssueRecalcSource {
  readonly loading: boolean;
  readonly running: boolean;
  readonly blockedReason: string | null;
  readonly run: () => void;
}

let snapshot: IssueRecalcAction | null = null;
let latest: (() => void) | null = null;
const listeners = new Set<() => void>();

const stableRun = (): void => latest?.();

/** The action row publishes the sheet action; `null` — the role does not have it (no right/grant) or there is no action row. */
export function publishIssueRecalcAction(source: IssueRecalcSource | null): void {
  latest = source === null ? null : source.run;
  const next: IssueRecalcAction | null =
    source === null ? null : { loading: source.loading, running: source.running, blockedReason: source.blockedReason, run: stableRun };
  const same =
    next === snapshot ||
    (next !== null && snapshot !== null && next.loading === snapshot.loading && next.running === snapshot.running && next.blockedReason === snapshot.blockedReason);
  if (same) return;

  snapshot = next;
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** Sheet recalculation action for Issues; `null` — none (no right or the action row is not mounted). */
export function useIssueRecalcAction(): IssueRecalcAction | null {
  return useSyncExternalStore(subscribe, () => snapshot, () => null);
}
