import { useCallback, useEffect } from 'react';

/**
 * ✎ DOCUX L7: "Details / Review" of a message opens the inspector messages tab (✎ D-584: "Messages", formerly
 * Status); "Show issues" (Cannot submit) — the Issues tab.
 *
 * ⚠ Without a router: messages are also published by grids (lazy chunk, in tests — without `Router`), and the address
 * (`?panel=…`) is set by the inspector itself, subscribed here (`useStatusRequests`).
 */
export type InspectorRequest = 'status' | 'issues';

const listeners = new Set<(tab: InspectorRequest) => void>();
/** A request came while the inspector (lazy chunk) is not there yet — it will perform it as soon as it mounts. */
let pending: InspectorRequest | null = null;

function request(tab: InspectorRequest): void {
  if (listeners.size === 0) {
    pending = tab;
    return;
  }
  for (const listener of listeners) listener(tab);
}

export function requestStatusTab(): void {
  request('status');
}

/** ✎ D-584: open Issues (the list of what must be fixed). */
export function requestIssuesTab(): void {
  request('issues');
}

/** The "open messages" action for message buttons. */
export function useOpenStatus(): () => void {
  return useCallback(() => requestStatusTab(), []);
}

/** Inspector: open the requested tab. */
export function useStatusRequests(open: (tab: InspectorRequest) => void): void {
  useEffect(() => {
    listeners.add(open);
    if (pending !== null) {
      const tab = pending;
      pending = null;
      open(tab);
    }
    return () => {
      listeners.delete(open);
    };
  }, [open]);
}
