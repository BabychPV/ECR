/**
 * A part of the page that was not loaded and is answered for in its own place (`lazyPart`, a part loaded in advance, a second attempt).
 *
 * ⛔ Vite says every failed `import()` to the whole page (`vite:preloadError`), and `app/staleVersion.tsx` answers with «A new version is installed …
 * Reload page». Over a part with a «Try again» of its own that contradicts it, also after the part has come, and the reload loses what was typed.
 */
const listeners = new Set<(error: unknown) => void>();

/** The failure is answered for: the page says nothing of it. */
export function claimPartFailure(error: unknown): void {
  for (const listener of listeners) listener(error);
}

/** @returns removes the listener. */
export function onPartFailureClaimed(listener: (error: unknown) => void): () => void {
  listeners.add(listener);
  return () => void listeners.delete(listener);
}

/** Loads a part in advance. A failure is silent: the part says it itself in its place, when it is shown. */
export function preloadPart(load: () => Promise<unknown>): void {
  void load().catch(claimPartFailure);
}

/** Two attempts, then the failure goes on: for a part that has an empty form of its own. */
export function loadTwice<T>(load: () => Promise<T>): Promise<T> {
  const attempt = (): Promise<T> =>
    load().catch((error: unknown) => {
      claimPartFailure(error);
      throw error;
    });

  return attempt().catch(attempt);
}
