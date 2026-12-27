import { useLayoutEffect, useSyncExternalStore } from 'react';

/**
 * F177: the documents and months whose recalculation, started with the button of this page, the header shows as waiting or running. `calc-status`
 * learns of such a job later than the page and sees its end earlier (the job itself is asked only after that), and for that moment the line above
 * the table said «Recalculated» under a header that said «Recalculating».
 *
 * The header writes it, the line reads it, no request is made. One entry for each header on the screen; it goes with the header.
 */
const shown = new Map<string, number>();
const listeners = new Set<() => void>();

const keyOf = (documentId: number, periodKey: number): string => `${String(documentId)}:${String(periodKey)}`;

function change(key: string, by: 1 | -1): void {
  const count = (shown.get(key) ?? 0) + by;
  if (count > 0) shown.set(key, count);
  else shown.delete(key);
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

/** The header says it. A layout effect: both texts change before the browser draws. */
export function useShownOwnRecalculation(documentId: number, periodKey: number, active: boolean): void {
  useLayoutEffect(() => {
    if (!active) return undefined;
    const key = keyOf(documentId, periodKey);
    change(key, 1);
    return () => change(key, -1);
  }, [documentId, periodKey, active]);
}

/** Whether the header shows a recalculation of this month started here. */
export function useOwnRecalculation(documentId: number, periodKey: number): boolean {
  const read = (): boolean => shown.has(keyOf(documentId, periodKey));
  return useSyncExternalStore(subscribe, read, read);
}
