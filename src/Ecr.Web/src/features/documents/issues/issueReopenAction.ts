import { useSyncExternalStore } from 'react';

/**
 * "Reopen for edits" of the sheet on the screen, for the Issues list: THE SAME action, right and dialog as in the page action row
 * (`useSheetActions().reopen`), published like the recalculation (`issueRecalcAction.ts`).
 */
export interface IssueReopenAction {
  /** Months this person may reopen now. */
  readonly months: readonly number[];
  readonly ask: (periodKey: number) => void;
}

let snapshot: IssueReopenAction | null = null;
let latest: ((periodKey: number) => void) | null = null;
const listeners = new Set<() => void>();
const stableAsk = (periodKey: number): void => latest?.(periodKey);

/** The action row publishes the action of its sheet; `null` — the person has none. */
export function publishIssueReopenAction(source: IssueReopenAction | null): void {
  latest = source === null ? null : source.ask;
  if ((source === null && snapshot === null) || (source !== null && source.months.join() === snapshot?.months.join())) return;

  snapshot = source === null ? null : { months: [...source.months], ask: stableAsk };
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** The action of the sheet on the screen; `null` — none. */
export function useIssueReopenAction(): IssueReopenAction | null {
  return useSyncExternalStore(subscribe, () => snapshot, () => null);
}
