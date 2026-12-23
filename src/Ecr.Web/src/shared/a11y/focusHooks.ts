import { useCallback, useEffect, useRef, useState, type RefObject } from 'react';
import { focusSoon } from './focus';

// Apart from `focus.ts`: the hooks are for dialogs and lists, the grid takes only the functions (chunk budget).

/**
 * For a dialog mounted conditionally: remembers where the focus was when it
 * opened and returns it there on unmount.
 */
export function useReturnFocusOnUnmount(): void {
  // ⚠ A state initializer, not an effect: an effect runs AFTER the dialog has
  // taken the focus and would remember a node inside the dialog itself.
  const [origin] = useState<HTMLElement | null>(() => {
    const active = document.activeElement;
    return active instanceof HTMLElement && active !== document.body ? active : null;
  });

  useEffect(() => () => focusSoon(origin, true), [origin]);
}

/**
 * A button that becomes `loading` during a request: `arm()` in `onClick`, and when `busy`
 * is gone the focus returns to the button if it was lost meanwhile.
 *
 * ⚠ For buttons in table rows (one mutation for all rows) - `arm(event.currentTarget)`:
 * the pressed button gets the focus back, and no `ref` is needed.
 */
export function useFocusAfterBusy<T extends HTMLElement = HTMLButtonElement>(
  busy: boolean,
): { readonly ref: RefObject<T | null>; readonly arm: (target?: HTMLElement) => void } {
  const ref = useRef<T | null>(null);
  const armed = useRef<HTMLElement | 'ref' | null>(null);

  useEffect(() => {
    if (busy || armed.current === null) return;
    const target = armed.current === 'ref' ? ref.current : armed.current;
    armed.current = null;
    focusSoon(target, true);
  }, [busy]);

  const arm = useCallback((target?: HTMLElement) => {
    armed.current = target ?? 'ref';
  }, []);

  return { ref, arm };
}

/**
 * A list with "Add" / "Remove" (rules, new fields): after adding, the focus goes
 * to the first field of the new (last) row with the attribute `data-focus-row`, after
 * removing - to "Add".
 *
 * ⚠ Without it "Add" keeps the focus on the button and the new row has to be found
 * with `Tab` through the whole list; "Remove" takes away with the row the button
 * that had the focus - and it falls to `<body>`.
 */
export function useListFocus(length: number): {
  readonly container: RefObject<HTMLDivElement | null>;
  readonly addButton: RefObject<HTMLButtonElement | null>;
  readonly added: () => void;
  readonly removed: () => void;
} {
  const container = useRef<HTMLDivElement | null>(null);
  const addButton = useRef<HTMLButtonElement | null>(null);
  const pending = useRef<'added' | 'removed' | null>(null);

  useEffect(() => {
    const what = pending.current;
    pending.current = null;

    if (what === 'added') {
      const rows = container.current?.querySelectorAll('[data-focus-row]') ?? [];
      const last = rows[rows.length - 1];
      last
        ?.querySelector<HTMLElement>('input:not([disabled]):not([type="hidden"]), select:not([disabled]), textarea:not([disabled])')
        ?.focus();
    } else if (what === 'removed') {
      addButton.current?.focus();
    }
  }, [length]);

  const added = useCallback(() => {
    pending.current = 'added';
  }, []);
  const removed = useCallback(() => {
    pending.current = 'removed';
  }, []);

  return { container, addButton, added, removed };
}
