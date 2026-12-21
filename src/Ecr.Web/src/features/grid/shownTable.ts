import { useSyncExternalStore } from 'react';

/**
 * ✎ integ-sheet-open-table AC-2: which sheet table the workspace shows (`SheetWorkspace`) when the address does not name one
 * (no `?table=` - chosen by memory/problems/data). The table chat (`useChatTable`) takes the same one, so the discussion
 * is not bound to a different table than the one on screen. The choice does NOT change the address: a link "without a table" stays
 * as it was opened.
 *
 * ⚠ A dependency-free module: written by the grid chunk, read by the chat chunk (`D-132`).
 */
let shown: string | null = null;
const listeners = new Set<() => void>();

/** Key of the shown table (`tableUrlKey`); `null` - the workspace is not mounted. */
export function publishShownTable(key: string | null): void {
  if (shown === key) return;
  shown = key;
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

const read = (): string | null => shown;

/** Key of the shown table with subscription. */
export function useShownTable(): string | null {
  return useSyncExternalStore(subscribe, read, read);
}
