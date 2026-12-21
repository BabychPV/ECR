import { useEffect, useRef } from 'react';

/**
 * Intercepts ALL ways to leave the drawer (Esc, the cross, a click on the backdrop) while it has unsaved changes, and instead of closing
 * calls `onAttempt` - which shows the "Discard" confirmation.
 *
 * ⚠ Why not a `DetailDrawer` prop: the component (`shared/ui`) closes the drawer itself - it removes `?panel=` from the address before `onClose`,
 * so nothing can be refused from inside. Changing `shared/ui` was beyond this task, so the interception lives here, and
 * the drawer gets `closeOnEscape` = `false` while `active` (this hook handles Esc).
 *
 * ⚠ Known limitation (not a regression, audit d65ef23f8 P3-B): `active` is switched off during saving (`busy`) too, so a click on
 * another row at that moment switches the record without asking. The behaviour was deliberately left unchanged.
 *
 * ⛔ Esc is handled only when its target is inside THIS drawer (`[data-panel=panelId]`): Esc in a foreign modal, in a
 * list/calendar in a portal or with focus on the page is neither touched nor swallowed by the hook.
 *
 * ⛔ Click interception is in the capture phase on `document`: it runs before Mantine/React handlers and swallows the event entirely.
 * Without `active` the hook listens to nothing, so a clean form closes without questions.
 *
 * ⛔ An Esc that CLOSES the confirmation must not immediately open it again (live e2e, run 39921583289): Mantine's `Modal` listens to
 * Esc on `window` in the capture phase, closes the confirmation, React synchronously re-renders (a discrete event) and ENABLES this
 * hook - while the same event is still travelling up to `document` and would hit the just-added listener. This is not visible in jsdom:
 * a synchronous `dispatchEvent` does not let microtasks run between listeners. So the Esc listener is deaf until the end of the task in which it was
 * enabled (`fresh`).
 */
export function useDirtyDrawerExit(panelId: string, active: boolean, onAttempt: () => void): void {
  const attempt = useRef(onAttempt);
  attempt.current = onAttempt;

  useEffect(() => {
    if (!active) return undefined;

    let fresh = true;
    const settle = window.setTimeout(() => {
      fresh = false;
    }, 0);

    const inThisDrawer = (target: EventTarget | null): target is Element =>
      target instanceof Element && target.closest('[data-panel]')?.getAttribute('data-panel') === panelId;

    const onClick = (event: MouseEvent): void => {
      const target = event.target;
      if (!inThisDrawer(target)) return;
      if (target.closest('.mantine-Drawer-close, .mantine-Drawer-overlay') === null) return;

      event.preventDefault();
      event.stopPropagation();
      attempt.current();
    };

    const onKeyDown = (event: KeyboardEvent): void => {
      if (event.key !== 'Escape' || event.defaultPrevented || fresh) return;
      // Esc outside the drawer (another Modal, a dropdown or calendar in a portal, the page body) is not ours: neither a question nor swallowing.
      const target = event.target;
      if (!inThisDrawer(target)) return;
      // Esc in an open select list closes the list, not the drawer.
      if (target.closest('[aria-expanded="true"]') !== null) return;

      attempt.current();
    };

    document.addEventListener('click', onClick, true);
    document.addEventListener('keydown', onKeyDown);

    return () => {
      window.clearTimeout(settle);
      document.removeEventListener('click', onClick, true);
      document.removeEventListener('keydown', onKeyDown);
    };
  }, [panelId, active]);
}
