import { useSyncExternalStore } from 'react';

/**
 * Мінімальне сховище значення поза деревом React. Матриця на п'ять сотень рядків тримає в такому сховищі те, що міняється
 * найчастіше (виділення, вибір колонок, опис), — тоді змінюється лише підписаний на зміну рядок, а не вся таблиця.
 */
export interface ValueStore<T> {
  readonly subscribe: (listener: () => void) => () => void;
  readonly get: () => T;
  /** Нове значення; те саме посилання підписників не будить. */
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
