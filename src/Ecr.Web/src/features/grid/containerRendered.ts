/**
 * Whether the grid container is painted RIGHT NOW (N3-12): itself and all its ancestors without `display: none` (in single-table
 * mode a hidden grid is not unmounted but hidden — `SheetTables.tsx`, so its `document` listeners are alive).
 *
 * ⚠ Not `getClientRects().length === 0`: jsdom has no layout and returns an empty list for EVERY element,
 * so the check would consider every grid in tests hidden. Walking ancestors by computed `display` works
 * the same in the browser and in jsdom (`style`/`hidden` are honoured by both).
 */
export function isContainerRendered(container: HTMLElement): boolean {
  const view = container.ownerDocument.defaultView;
  if (view === null) return true;

  for (let node: HTMLElement | null = container; node !== null; node = node.parentElement) {
    if (view.getComputedStyle(node).display === 'none') return false;
  }

  return true;
}
