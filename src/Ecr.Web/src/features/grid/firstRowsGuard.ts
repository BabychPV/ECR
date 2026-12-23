import { useEffect, useRef, type RefObject } from 'react';

/** The grid takes its keys again only after this pause: a word typed across the moment of arrival must not lose its beginning. */
export const QuietMs = 500;
/** One message for a series of attempts, not one for every key. */
const MessageEveryMs = 4_000;

/** Keys that move, select or close; everything else would change or copy something. */
const Harmless = new Set([
  'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'Tab', 'Home', 'End', 'PageUp', 'PageDown', 'Escape', 'Shift', 'Control', 'Alt', 'Meta', 'CapsLock', 'NumLock', 'AltGraph',
]);

function acts(event: KeyboardEvent): boolean {
  if (Harmless.has(event.key)) return false;
  // Shortcuts of the browser and of the page (Ctrl+F, Ctrl+K, F5) go on; those that edit, copy or save in the grid do not.
  if (event.ctrlKey || event.metaKey) return /^[acdrsvxyz]$/i.test(event.key) || event.key === 'Insert' || event.key === 'Enter';

  return event.key.length === 1 || ['Enter', 'F2', 'Delete', 'Backspace', 'Insert'].includes(event.key);
}

/**
 * fx-head-preview-raw-codes: while only the first rows of a table are there, it can be looked at, scrolled and selected in - nothing else, and an
 * attempt says why (`refused`). ⛔ Stopped at the window, before the key queue of the grid (`keyCommitGate.ts`): it holds keys and pastes for up to
 * 250 ms, and what was typed for the part would run on the whole table.
 */
export function useFirstRowsGuard(active: boolean, container: RefObject<HTMLElement | null>, refused: () => void): void {
  const now = useRef({ active, refused });
  now.current = { active, refused };

  useEffect(() => {
    let lastKey = -Infinity;
    let lastMessage = -Infinity;
    // After a click the grid may leave the focus on the page itself: such a key belongs to the table that was touched last.
    let touched = false;
    const touch = (event: Event): void => { touched = event.target instanceof Node && container.current?.contains(event.target) === true; };
    const stop = (event: Event): void => {
      const target = event.target;
      const inside = target instanceof Node && (container.current?.contains(target) === true || (target === document.body && touched));
      if (!inside) return;
      if (event instanceof KeyboardEvent && !acts(event)) return;
      const at = performance.now();
      if (!now.current.active && at - lastKey > QuietMs) return;
      event.preventDefault();
      event.stopImmediatePropagation();
      lastKey = at;
      if (at - lastMessage < MessageEveryMs) return;
      lastMessage = at;
      now.current.refused();
    };
    const kinds = ['keydown', 'paste', 'copy', 'cut', 'dblclick', 'beforeinput'];
    for (const kind of kinds) window.addEventListener(kind, stop, true);
    for (const kind of ['pointerdown', 'mousedown', 'focusin']) window.addEventListener(kind, touch, true);

    return () => {
      for (const kind of kinds) window.removeEventListener(kind, stop, true);
      for (const kind of ['pointerdown', 'mousedown', 'focusin']) window.removeEventListener(kind, touch, true);
    };
  }, [container]);
}
