import { useCallback, useRef } from 'react';

/**
 * Returning focus to whoever opened a LAZY dialog (`D-132`, WCAG 2.4.3).
 *
 * ⛔ Mantine remembers who had focus only when `opened` CHANGES to
 * `true` (`useFocusReturn` → `useDidUpdate`). A lazy dialog is mounted already
 * open, so on first opening there is nothing to remember — and Escape
 * left focus on `body` (`keyboardPath.spec.ts`, "a modal dialog keeps
 * focus and Escape returns it"). Here the opener is recorded at the moment of the click and
 * gets focus back after closing — for the first and later openings.
 *
 * ⚠ The same 10 ms as in Mantine: focus returns after
 * the dialog's focus trap is released.
 */
export function useOpenerFocusReturn(): { remember: () => void; restore: () => void } {
  const opener = useRef<HTMLElement | null>(null);

  const remember = useCallback(() => {
    const active = document.activeElement;
    opener.current = active instanceof HTMLElement && active !== document.body ? active : null;
  }, []);

  const restore = useCallback(() => {
    const target = opener.current;
    if (target === null) return;
    window.setTimeout(() => {
      if (target.isConnected) target.focus({ preventScroll: true });
    }, 10);
  }, []);

  return { remember, restore };
}
