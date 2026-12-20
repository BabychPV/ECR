import { useSyncExternalStore } from 'react';

/**
 * A minimal value store outside the React tree. A matrix of five hundred rows keeps in such a store what changes
 * most often (selection, column choice, description), — then only the row subscribed to the change changes, not the whole table.
 */
export interface ValueStore<T> {
  readonly subscribe: (listener: () => void) => () => void;
  readonly get: () => T;
  /** A new value; the same reference does not wake subscribers. */
  readonly set: (next: T) => void;
}

export function createValueStore<T>(initial: T): ValueStore<T> {
  let current = initial;
  const listeners = new Set<() => void>();
  return {
    subscribe: (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    get: () => current,
    set: (next) => {
      if (Object.is(next, current)) {
        return;
      }

      current = next;
      listeners.forEach((listener) => listener());
    },
  };
}

export function useStoreValue<T, S>(store: ValueStore<T>, select: (value: T) => S): S {
  return useSyncExternalStore(store.subscribe, () => select(store.get()));
}
