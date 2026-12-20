import { useSyncExternalStore } from 'react';

/**
 * ✎ doc-header-redesign (layout v5, row 3): places in the document header for elements that live in other chunks —
 * the inspector buttons ("Issues · Discussion · History", `DocumentInspector`) and the collapsed "Document header"
 * (`DocumentHeaderPanel`). The header registers a place element by ref, the owners draw into it with a portal; while there is no place
 * (the header chunk is still loading, a separate render in tests), the owner draws in its own place, as before.
 */
/** ✎ doc-head-a2: `strip` — the place of the month strip in the document title row (`PageHeader` of the page). */
export type HeadSlotName = 'header' | 'inspector' | 'inspectorBelow' | 'strip';

const slots: Record<HeadSlotName, HTMLElement | null> = { header: null, inspector: null, inspectorBelow: null, strip: null };
const listeners = new Set<() => void>();

function setSlot(name: HeadSlotName, element: HTMLElement | null): void {
  if (slots[name] === element) return;
  slots[name] = element;
  for (const listener of listeners) listener();
}

/** Ref callbacks of the places (stable: the same function between renders). */
export const headSlotRef = {
  header: (element: HTMLElement | null): void => setSlot('header', element),
  inspector: (element: HTMLElement | null): void => setSlot('inspector', element),
  /** ✎ fx-sheet-header-ui: "Discussion · History" — a row UNDER the action buttons, on the right. */
  inspectorBelow: (element: HTMLElement | null): void => setSlot('inspectorBelow', element),
  strip: (element: HTMLElement | null): void => setSlot('strip', element),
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
