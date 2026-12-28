import { useEffect, useSyncExternalStore } from 'react';
import { claimPartFailure } from './partFailures';

/** A module (or a few) loaded once for the whole application. */
export interface LoadedOnce<T> {
  /** One request for all who ask at the same time. ⛔ A failure is not kept: the next call loads anew, or «Try again» could never succeed. */
  readonly load: () => Promise<T>;
  /** What is loaded, otherwise `null`. */
  readonly now: () => T | null;
  /** Called when it has come, whoever has asked for it. @returns removes the listener. */
  readonly subscribe: (listener: () => void) => () => void;
}

export function loadOnce<T>(read: () => Promise<T>): LoadedOnce<T> {
  const listeners = new Set<() => void>();
  let loaded: T | null = null;
  let loading: Promise<T> | null = null;

  return {
    load: () =>
      (loading ??= read().then(
        (value) => {
          loaded = value;
          for (const listener of listeners) listener();
          return value;
        },
        (error: unknown) => {
          loading = null;
          throw error;
        },
      )),
    now: () => loaded,
    subscribe: (listener) => {
      listeners.add(listener);
      return () => void listeners.delete(listener);
    },
  };
}

/** Loads it at once, or after a failure once more. ⚠ The second failure is nobody's: the page speaks of it (`app/staleVersion.tsx`). */
export async function loadWithSecondTry<T>(piece: LoadedOnce<T>): Promise<T | null> {
  try {
    return await piece.load();
  } catch (error) {
    claimPartFailure(error);
    return piece.load().catch(() => null);
  }
}

/**
 * The piece in a component: at once if it is already loaded, otherwise loaded when `needed`. ⚠ It also comes when somebody else has loaded it
 * («Try again» of a part beside); a component that does not need it is not drawn again for that.
 */
export function useLoadedOnce<T>(piece: LoadedOnce<T>, needed: boolean): T | null {
  const value = useSyncExternalStore(piece.subscribe, () => (needed ? piece.now() : null));
  useEffect(() => {
    if (needed && piece.now() === null) void loadWithSecondTry(piece);
  }, [needed, piece]);

  return value ?? piece.now();
}
