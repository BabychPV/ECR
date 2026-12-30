import { useLayoutEffect, useSyncExternalStore } from 'react';

/**
 * ✎ doc-header-redesign (layout v5, row 3): places in the document header for elements that live in other chunks —
 * the inspector buttons ("Issues · Discussion · History", `DocumentInspector`) and the collapsed "Document header"
 * (`DocumentHeaderPanel`). The header registers a place element by ref, the owners draw into it with a portal; while there is no place
 * (the header chunk is still loading, a separate render in tests), the owner draws in its own place, as before.
 */
/** ✎ doc-head-a2: `strip` — the place of the month strip in the document title row (`PageHeader` of the page). */
/** `changes` - "Changed since the submission", left of "Discussion"; `changesFull` - the same in the bar of the full-screen table. */
export type HeadSlotName = 'changes' | 'changesFull' | 'header' | 'headerTools' | 'inspector' | 'strip';

const slots: Record<HeadSlotName, HTMLElement | null> = {
  changes: null, changesFull: null, header: null, headerTools: null, inspector: null, strip: null,
};
const listeners = new Set<() => void>();

function setSlot(name: HeadSlotName, element: HTMLElement | null): void {
  if (slots[name] === element) return;
  slots[name] = element;
  for (const listener of listeners) listener();
}

/** Registers a place; the cleanup takes back only its own element (F387: another page may have registered its own meanwhile). */
const slotRef = (name: HeadSlotName) => (element: HTMLElement | null): (() => void) => {
  setSlot(name, element);

  return () => {
    if (slots[name] === element) setSlot(name, null);
  };
};

/** Ref callbacks of the places (stable: the same function between renders). */
export const headSlotRef = {
  changes: slotRef('changes'),
  changesFull: slotRef('changesFull'),
  header: slotRef('header'),
  inspector: slotRef('inspector'),
  /**
   * ✎ fx-doc-discussion-history-placement (owner 21.12, 22.12; replaces 19.12 "under the Approve buttons"): "Discussion · History" at
   * the right end of the "Document header" row. A document without that row has them next to Issues (`useHeaderRow`).
   */
  headerTools: slotRef('headerTools'),
  strip: slotRef('strip'),
} as const;

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

/** Place element in the header or `null` (no header — draw in its own place). */
export function useHeadSlot(name: HeadSlotName): HTMLElement | null {
  return useSyncExternalStore(
    subscribe,
    () => slots[name],
    () => null,
  );
}

/**
 * Whether the document has the "Document header" row: `pending` - its fields are still being read, `null` - nobody has said
 * (no `DocumentHeaderPanel` on the page). While it is `pending`, "Discussion · History" are not drawn: they would appear in one place
 * and jump to the other.
 */
export type HeaderRowState = 'pending' | 'present' | 'absent';

let headerRow: HeaderRowState | null = null;
let headerRowOwner: object | null = null;

/** `owner` is the instance that says it; `null` takes back only what this instance has said (F387). */
export function publishHeaderRow(state: HeaderRowState | null, owner: object): void {
  if (state === null && headerRowOwner !== owner) return;
  headerRowOwner = state === null ? null : owner;
  if (headerRow === state) return;
  headerRow = state;
  for (const listener of listeners) listener();
}

export function useHeaderRow(): HeaderRowState | null {
  return useSyncExternalStore(
    subscribe,
    () => headerRow,
    () => null,
  );
}

/** Suspense fallback of `DocumentHeaderPanel`: the row is not known yet, and nothing is drawn. */
export function HeaderRowPending(): null {
  useLayoutEffect(() => {
    const owner = {};
    publishHeaderRow('pending', owner);

    // The panel's chunk did not arrive: nobody else will answer, so the buttons must not wait for ever.
    return () => publishHeaderRow(null, owner);
  }, []);

  return null;
}
