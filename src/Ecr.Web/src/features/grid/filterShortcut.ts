import { useEffect, useRef } from 'react';
import type { RefObject } from 'react';

/** Ctrl+Shift+L — to «+ Filter», as in Excel. */
export function isFilterShortcut(event: KeyboardEvent): boolean {
  return event.ctrlKey && event.shiftKey && event.key.toLowerCase() === 'l';
}

/** Where the focus stood when the shortcut was pressed with no «+ Filter» on the page; `null` — nothing waits. */
export type EarlyFilterShortcut = RefObject<Element | null>;

/**
 * «+ Filter» comes with the rows, and with it the listener of its shortcut: a key pressed before that was lost without a word. It is kept here, and
 * the button takes it when it comes (`takeEarlyShortcut`). Another key or a click means that the person has gone on: then nothing waits.
 */
export function useEarlyFilterShortcut(): EarlyFilterShortcut {
  const early = useRef<Element | null>(null);
  useEffect(() => {
    const onKey = (event: KeyboardEvent): void => {
      if (isFilterShortcut(event)) {
        event.preventDefault();
        early.current = document.activeElement;
      } else early.current = null;
    };
    const onMouseDown = (): void => {
      early.current = null;
    };
    document.addEventListener('keydown', onKey, true);
    document.addEventListener('mousedown', onMouseDown, true);

    return () => {
      document.removeEventListener('keydown', onKey, true);
      document.removeEventListener('mousedown', onMouseDown, true);
    };
  }, []);

  return early;
}

/** `true` — the shortcut waited for the button, and the focus has not gone anywhere since. */
export function takeEarlyShortcut(early: EarlyFilterShortcut | undefined): boolean {
  const from = early?.current ?? null;
  if (early !== undefined) early.current = null;

  return from !== null && from === document.activeElement;
}
