import { useEffect, type RefObject } from 'react';

/**
 * ✎ DOCUX (live pass 27.11): Esc closes an open help under the table ("Cell markers", "Keyboard shortcuts") and returns
 * focus to its button.
 *
 * ⚠ Why not Mantine's `closeOnEscape`: it listens to keys only INSIDE the popup, and these helps have no
 * element that takes focus (`trapFocus` is off) - focus stays on the button or in the grid, and Esc never arrived. Here - a document
 * listener (capture, before RevoGrid), only while the popup is open; `preventDefault` - so that the same Esc does not leave full
 * screen (`SheetWorkspace.shouldExitOnEscape`) and does not cancel a cell edit.
 */
export function usePopoverEscape(opened: boolean, close: () => void, target: RefObject<HTMLElement | null>): void {
  useEffect(() => {
    if (!opened) return undefined;
    const onKey = (event: KeyboardEvent): void => {
      if (event.key !== 'Escape' || event.defaultPrevented) return;
      event.preventDefault();
      event.stopPropagation();
      close();
      target.current?.focus();
    };
    document.addEventListener('keydown', onKey, true);
    return () => document.removeEventListener('keydown', onKey, true);
  }, [opened, close, target]);
}
