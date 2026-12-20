import { useEffect, useLayoutEffect, useRef } from 'react';

/**
 * The menu button that owns the `element` item (Mantine: the dropdown has `role="menu"` and `aria-labelledby` = the button id).
 * `null` - the element is not in a menu.
 */
function menuTriggerOf(element: HTMLElement): HTMLElement | null {
  const labelledBy = element.closest('[role="menu"]')?.getAttribute('aria-labelledby');
  const trigger = labelledBy === null || labelledBy === undefined ? null : document.getElementById(labelledBy);

  return trigger instanceof HTMLElement ? trigger : null;
}

/** Last fallback: the page heading (`h1`), so focus does not land on `BODY` when there is neither an element nor a menu button. */
function focusHeading(): void {
  const heading = document.querySelector('h1');
  if (!(heading instanceof HTMLElement)) return;
  if (!heading.hasAttribute('tabindex')) heading.setAttribute('tabindex', '-1');
  heading.focus({ preventScroll: true });
}

/**
 * Returns focus to the element that opened a modal/drawer when it closed (Esc, close icon, Cancel) or
 * disappeared from the tree (PA-U-03).
 *
 * ⛔ Mantine's own `returnFocus` remembers the element only on a CHANGE of `opened` from `false` to `true`. The
 * Permits dialogs are mounted already open (`?dialog=` in the address, a lazy chunk after a click), so there was no change, nothing
 * was remembered, and after Esc focus fell on `BODY`. Here the element is taken in `useLayoutEffect` on the first
 * open commit — before the modal's focus trap moves focus inside.
 */
export function useRestoreFocus(opened: boolean, returnTo?: () => HTMLElement | null): void {
  const origin = useRef<HTMLElement | null>(null);
  const fallback = useRef<HTMLElement | null>(null);
  const wasOpened = useRef(false);
  const armed = useRef(false);
  const provider = useRef(returnTo);
  provider.current = returnTo;

  // ⛔ P3-F2: the dialog was opened by a MENU ITEM ("More" → "End this permit early…"): the item disappears together with the dropdown
  // (in the same commit or on transition), and the remembered element is no longer in the tree - focus fell on `BODY`. Fallback order:
  // element → the menu button that owned the item → the call's `returnTo` (a button the hook did not see) → page heading.
  const restore = (): void => {
    // The dialog was closed after being opened (not merely re-rendered closed): only then do we restore anything.
    if (!armed.current) return;
    armed.current = false;
    const element = origin.current;
    const trigger = fallback.current;
    origin.current = null;
    fallback.current = null;
    // ⛔ The menu button comes FIRST: the menu item is still in the tree while the dropdown fades out (`exit` transition), so Esc right after
    // opening the dialog would focus an item that is about to unmount, and focus fell on `BODY` (e2e permitPage trace:
    // `focus() on BUTTON[menuitem]` ... `removed menu`; CI run lane/integ-y31).
    if (trigger?.isConnected === true) {
      trigger.focus({ preventScroll: true });
      return;
    }

    if (element?.isConnected === true) {
      element.focus({ preventScroll: true });
      return;
    }

    const target = provider.current?.();
    if (target?.isConnected === true) {
      target.focus({ preventScroll: true });
    } else if (element !== null || trigger !== null || provider.current !== undefined) {
      focusHeading();
    }
  };

  useLayoutEffect(() => {
    const justOpened = opened && !wasOpened.current;
    wasOpened.current = opened;
    if (justOpened) {
      armed.current = true;
      const active = document.activeElement;
      origin.current = active instanceof HTMLElement && active !== document.body ? active : null;
      fallback.current = origin.current === null ? null : menuTriggerOf(origin.current);
    } else if (!opened) {
      restore();
    }
  });

  // Disappearance from the tree (the dialog renders only for `?dialog=`): closing without `opened === false`.
  useEffect(
    () => () => {
      restore();
      // StrictMode (dev, e2e stand) mounts effects twice: the second run must remember the element again.
      wasOpened.current = false;
    },
    // `restore` reads only a ref, so there are no dependencies.
    [],
  );
}

