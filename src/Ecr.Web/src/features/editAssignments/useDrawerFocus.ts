import { useEffect, useRef } from 'react';

/** The document page's «More» button - the real opener of the drawer (the menu item disappears together with the menu). */
const DocumentMoreSelector = '[data-testid="document-more"]';

const Focusable = 'button:not([disabled]), [href], input:not([disabled]):not([type="hidden"]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

function panelDialog(panelId: string): HTMLElement | null {
  const root = [...document.querySelectorAll<HTMLElement>('[data-panel]')].find((element) => element.getAttribute('data-panel') === panelId);
  if (root === undefined) return null;

  return root.matches('[role="dialog"]') ? root : root.querySelector<HTMLElement>('[role="dialog"]');
}

function insidePanel(element: Element, panelId: string): boolean {
  return element.closest('[data-panel]')?.getAttribute('data-panel') === panelId;
}

/**
 * PB2-P2-3 (participants drawer): focus enters the drawer on opening and returns to «More» after Esc/closing.
 *
 * ⚠ The drawer is opened by the «More → Edit access» menu item, and the menu is removed from the tree together with the item: `DetailDrawer`
 * remembers as the opener what is in focus on the opening frame - here that is BODY, and there was nowhere to return focus. On a
 * wide screen there is no focus trap, so focus did not enter the drawer by itself either.
 *
 * @param ready The drawer data have arrived (the footer buttons are already mounted) - then focus on `[data-autofocus]`.
 */
export function useDrawerFocus(panelId: string, opened: boolean, ready: boolean): void {
  const wasOpened = useRef(false);

  useEffect(() => {
    if (!opened || !ready) return undefined;
    const timer = window.setTimeout(() => {
      const dialog = panelDialog(panelId);
      const active = document.activeElement;
      if (dialog === null || dialog.contains(active)) return;
      // A nested window is already open over the drawer - focus is its, not ours.
      if (active instanceof HTMLElement && active !== document.body && active.closest('[role="dialog"]') !== null) return;
      const target = dialog.querySelector<HTMLElement>('[data-autofocus]') ?? dialog.querySelector<HTMLElement>(Focusable) ?? dialog;
      target.focus({ preventScroll: true });
    }, 0);

    return () => window.clearTimeout(timer);
  }, [opened, ready, panelId]);

  useEffect(() => {
    if (opened) {
      wasOpened.current = true;

      return undefined;
    }
    if (!wasOpened.current) return undefined;
    wasOpened.current = false;
    // After `DetailDrawer`'s own return (timer 0): if it has already put focus somewhere - we do not touch it.
    const timer = window.setTimeout(() => {
      const active = document.activeElement;
      const lost = active === null || active === document.body || !active.isConnected || insidePanel(active, panelId);
      if (lost) document.querySelector<HTMLElement>(DocumentMoreSelector)?.focus({ preventScroll: true });
    }, 50);

    return () => window.clearTimeout(timer);
  }, [opened, panelId]);
}
