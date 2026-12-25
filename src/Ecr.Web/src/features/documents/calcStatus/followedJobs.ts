import { useSyncExternalStore } from 'react';

/**
 * F80: the documents whose recalculation this page follows itself (`followRecalculation`): the formulas of an edit, a deleted row, an import.
 * `calc-status` learns of the job that comes after them only when they end, but the server refuses to submit all this time.
 *
 * A module without dependencies: the grid writes it, the buttons of the document read it, and no request is made. The number of jobs by
 * document; a document without one has no entry.
 */
const followed = new Map<number, number>();
const listeners = new Set<() => void>();

function change(documentId: number, by: 1 | -1): void {
  const count = (followed.get(documentId) ?? 0) + by;
  if (count > 0) followed.set(documentId, count);
  else followed.delete(documentId);
  for (const listener of listeners) listener();
}

/** The page has begun to follow a job of the document. @returns To be called once, when it no longer does: the job has ended or cannot be read. */
export function noteJobFollowed(documentId: number): () => void {
  change(documentId, 1);
  return () => change(documentId, -1);
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

/** Whether a recalculation of the document that this page has caused still runs. Any month: the server holds the whole document. */
export function useJobFollowed(documentId: number): boolean {
  const read = (): boolean => followed.has(documentId);
  return useSyncExternalStore(subscribe, read, read);
}
