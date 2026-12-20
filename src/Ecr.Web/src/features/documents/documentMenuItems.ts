import { useSyncExternalStore, type JSX } from 'react';

/**
 * ✎ perf-live-doc96 (route budget D-132): the document's "More" menu items (journal, case number, version transfer, edit
 * access, delete) are published by the lazy `DocumentMenuActionsHost` and read by the action row (`DocumentActionBar`, also lazy).
 * The document page does NOT read this store: otherwise every publication would re-render it together with the host — in a loop.
 *
 * ⛔ CI 48158453094 ("Client tests", the worker died on `DocumentPage.yearCalcIssues`): the host publishes NEW elements on each
 * of its renders, and waking the action row every time is a "host → action row → … → host" loop that ate CPU and heap endlessly. So
 * readers are woken only by a change of the VISIBLE (key, type and simple props of each item); the reader takes fresh closures on
 * any render of its own — the store always returns the latest published elements.
 */
type Items = readonly (JSX.Element | null)[];

const empty: Items = [];
let current: Items = empty;
let signature = '';
let version = 0;
const listeners = new Set<() => void>();

function typeName(type: unknown): string {
  if (typeof type === 'string') return type;
  if (typeof type === 'function') {
    const named = type as { displayName?: string; name?: string };
    return named.displayName ?? named.name ?? '?';
  }
  return '?';
}

/** Visible part of an item: key, type and simple props (strings, numbers, booleans; item text — a `children` string). Functions — no. */
function visibleOf(item: JSX.Element | null): string {
  if (item === null) return '-';
  const props = (item.props ?? {}) as Record<string, unknown>;
  const simple = Object.keys(props)
    .sort()
    .flatMap((name) => {
      const value = props[name];
      return value === null || typeof value === 'string' || typeof value === 'number' || typeof value === 'boolean'
        ? [`${name}=${String(value)}`]
        : [];
    });
  return `${String(item.key)}:${typeName(item.type)}{${simple.join(',')}}`;
}

/** The host publishes its items (new elements on each of its renders); `null` — the host is gone. */
export function publishDocumentMenuItems(items: Items | null): void {
  current = items ?? empty;
  const next = current.map(visibleOf).join('|');
  if (next === signature) return;
  signature = next;
  version += 1;
  for (const listener of listeners) listener();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

/** "More" menu items from the host; while it has not loaded — empty. */
export function useDocumentMenuItems(): Items {
  useSyncExternalStore(subscribe, () => version, () => 0);
  return current;
}
