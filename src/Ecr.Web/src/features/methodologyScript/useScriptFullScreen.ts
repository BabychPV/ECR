import { useCallback, useEffect, useRef, useState, type RefObject } from 'react';

/**
 * "Code full screen" of the script editor (✎ 24.11, person's requirement).
 *
 * ⛔ The STATE is toggled, not the markup: the same editor instance stays mounted (cursor, selection,
 * scrolling, unsaved edits and problem underlining are not lost), only its frame changes.
 *
 * Keys: `Ctrl+Shift+F` (`⌘+Shift+F`) toggles; `Esc` exits. `Esc` is not intercepted when someone else has already
 * handled it (Monaco suggestions, `defaultPrevented`) or when focus is in an open dialog, where `Esc` closes
 * the dialog, not the full-screen mode.
 */
export interface ScriptFullScreen {
  readonly full: boolean;
  readonly toggle: () => void;
  /** Toggle button: focus returns to it after exit. */
  readonly button: RefObject<HTMLButtonElement | null>;
}

export interface ScriptFullScreenOptions {
  /** After entering: focus into the editor and Monaco re-layout. */
  readonly onEnter?: () => void;
  /** After exiting: Monaco re-layout (the hook itself returns focus to the button). */
  readonly onExit?: () => void;
}

/** Whether this is the toggle key `Ctrl+Shift+F`. */
export function isFullScreenShortcut(event: Pick<KeyboardEvent, 'ctrlKey' | 'metaKey' | 'shiftKey' | 'altKey' | 'code' | 'key'>): boolean {
  return (
    (event.ctrlKey || event.metaKey) &&
    event.shiftKey &&
    !event.altKey &&
    (event.code === 'KeyF' || event.key.toLowerCase() === 'f')
  );
}

function insideDialog(target: EventTarget | null): boolean {
  return target instanceof Element && target.closest('[role="dialog"]') !== null;
}

export function useScriptFullScreen(options: ScriptFullScreenOptions = {}): ScriptFullScreen {
  const [full, setFull] = useState(false);
  const button = useRef<HTMLButtonElement | null>(null);
  const fullRef = useRef(full);
  fullRef.current = full;
  const optionsRef = useRef(options);
  optionsRef.current = options;

  const toggle = useCallback(() => {
    setFull((current) => !current);
  }, []);

  useEffect(() => {
    const onKey = (event: KeyboardEvent): void => {
      if (isFullScreenShortcut(event)) {
        event.preventDefault();
        setFull((current) => !current);
        return;
      }
      if (event.key === 'Escape' && fullRef.current && !event.defaultPrevented && !insideDialog(event.target)) {
        setFull(false);
      }
    };
    window.addEventListener('keydown', onKey);

    return () => {
      window.removeEventListener('keydown', onKey);
    };
  }, []);

  // Enter/exit: focus and re-layout AFTER the frame has changed (the frame after the commit).
  const previous = useRef(full);
  useEffect(() => {
    if (previous.current === full) return undefined;
    previous.current = full;

    // ⚠ The page under the frame does not scroll while code is full screen.
    const overflow = document.body.style.overflow;
    if (full) document.body.style.overflow = 'hidden';

    const frame = requestAnimationFrame(() => {
      if (full) {
        optionsRef.current.onEnter?.();
      } else {
        optionsRef.current.onExit?.();
        button.current?.focus();
      }
    });

    return () => {
      cancelAnimationFrame(frame);
      if (full) document.body.style.overflow = overflow;
    };
  }, [full]);

  return { full, toggle, button };
}
