import { useEffect, useRef, useState, type JSX, type ReactNode } from 'react';
import { Drawer, Group, Stack, Text } from '@mantine/core';
import { useMediaQuery } from '@mantine/hooks';
import { useUrlState } from '@/shared/ui/useUrlState';

/**
 * Right drawer with record details (`KIT.md` §6.9 `Drawer`, directive №15
 * §2, layer 2).
 *
 * ⛔ Two requirements that make it a drawer and not one more dialog:
 *
 *  1. **On a wide screen the page stays alive.** `withOverlay={false}`
 *     removes the dimming, but by itself guarantees nothing: with a focus
 *     trap and scroll lock the page behind is dead even without the
 *     overlay. So together with the overlay `trapFocus`, `lockScroll` and
 *     `closeOnClickOutside` are removed - otherwise the «drawer» would be a modal window without
 *     dimming, i.e. a worse modal window.
 *  2. **Address.** An open drawer lives in `?panel=` (`FR-14.29`), so it can be
 *     sent as a link and captured in an e2e snapshot. The state is NOT in `useState`: it
 *     survives neither a reload nor «Back».
 *
 * ⚠ Mantine hardcodes `role="dialog"` and `aria-modal={true}` in `ModalBaseContent`
 * AFTER spreading foreign props, so props cannot override them. ✎ batch-4 P3:
 * on a wide screen `aria-modal` is removed from the DOM by the effect below - a non-modal
 * drawer is no longer announced to the screen reader as a modal dialog, while `role="dialog"`
 * (a non-modal dialog is a correct role) stays. A narrow screen is a modal
 * layer, where the attribute is restored. Rule `L2` of the directive (§0) expects
 * `complementary` - with the Mantine `Drawer` this cannot be achieved without our own copy
 * `ModalBase`.
 */

/** Name of the address parameter. One place for the whole app. */
const DetailPanelParam = 'panel';

/**
 * The «wide» screen threshold.
 *
 * ⚠ 1200 px - verbatim from the directive. The value is exported so that the test checks
 * THE SAME condition the component reads, not its own copy of the string.
 */
export const WideViewportQuery = '(min-width: 1200px)';

/** Reading and writing `?panel=` - for the page that opens the drawer. */
export function useDetailPanel(): [string | null, (id: string | null) => void] {
  return useUrlState(DetailPanelParam);
}

export interface DetailDrawerProps {
  /** The `?panel=` value for which this drawer is open. */
  readonly panelId: string;

  readonly title: string;
  readonly subtitle?: string | undefined;
  readonly badge?: ReactNode | undefined;

  /**
   * ⛔ The close button label is a required prop, not a default
   * value. Mantine draws it as just an icon; without `aria-label` it is
   * announced as «button», and the only way to close the drawer from the keyboard,
   * other than `Esc`, becomes nameless. The string comes from outside because this PR
   * adds no new catalog keys (`09-seed.sql` - in the neighbouring PR).
   */
  readonly closeLabel: string;

  readonly footer?: ReactNode | undefined;
  readonly size?: string | undefined;

  /**
   * `false` - Esc does not close the drawer. Needed when a nested dialog (confirmation) is open above it: both Mantine `Modal`s
   * listen to `keydown` on `window`, so Esc would close both the dialog and the drawer under it. Default `true`.
   */
  readonly closeOnEscape?: boolean | undefined;

  /** ⚠ Called AFTER `?panel=` is removed from the address. */
  readonly onClose?: (() => void) | undefined;

  readonly children?: ReactNode | undefined;
}

export function DetailDrawer({
  panelId,
  title,
  subtitle,
  badge,
  closeLabel,
  footer,
  size,
  closeOnEscape = true,
  onClose,
  children,
}: DetailDrawerProps): JSX.Element {
  const [panel, setPanel] = useDetailPanel();

  /*
   * ⚠ `getInitialValueInEffect: false` deliberately: with the default `true` the first
   * render ALWAYS returns the fallback value (narrow screen), and on a wide
   * screen the drawer would appear for one frame with dimming - i.e. the page
   * would manage to die and come back to life. There is no server rendering here, so there is also no hydration
   * mismatch that the default exists for.
   */
  const wide = useMediaQuery(WideViewportQuery, false, { getInitialValueInEffect: false }) === true;

  const opened = panel === panelId;

  /*
   * ⛔ The opener is remembered HERE, and does not rely on Mantine's `returnFocus`.
   * That catches the opener only on a `opened` TRANSITION inside an already
   * mounted drawer and only with the focus trap. But `ListPage` (Jobs,
   * Consistency) mounts the drawer already open and removes it together with `?panel=` -
   * and after Esc the focus fell on `<body>` (live run of batch-2-a, 1100 px).
   * Reading `activeElement` during render is deliberate: on the open frame the focus is still
   * on the button that changed the address.
   */
  const [wasOpened, setWasOpened] = useState(false);
  const [opener, setOpener] = useState<HTMLElement | null>(null);
  if (opened !== wasOpened) {
    setWasOpened(opened);
    if (opened) setOpener(focusedOutside(panelId));
  }

  /*
   * ⛔ WCAG 2.4.3 (a11y-pass): the drawer can be removed without `close` - `ListPage`
   * removes it from the tree together with `?panel=` (the «Back» button, navigation by
   * address). Then focus is returned on unmount by the same rule.
   */
  const openerRef = useRef<HTMLElement | null>(null);
  openerRef.current = opened ? opener : null;
  useEffect(() => () => returnFocusTo(openerRef.current, panelId), [panelId]);

  /*
   * ✎ batch-4 P3: `aria-modal` only where the drawer is really modal. React does not
   * restore a removed attribute by itself (the Mantine prop does not change), so the observer
   * only catches content mounted by a transition later than this effect.
   */
  useEffect(() => {
    if (!opened) return undefined;
    const sync = (): void => {
      for (const root of document.querySelectorAll('[data-panel]')) {
        if (root.getAttribute('data-panel') !== panelId) continue;
        for (const element of root.querySelectorAll('[role="dialog"]')) {
          if (wide) element.removeAttribute('aria-modal');
          else if (element.getAttribute('aria-modal') !== 'true') element.setAttribute('aria-modal', 'true');
        }
      }
    };
    sync();
    if (!wide) return undefined;
    const observer = new MutationObserver(sync);
    observer.observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ['aria-modal'] });
    return () => observer.disconnect();
  }, [opened, wide, panelId]);

  const close = (): void => {
    setPanel(null);
    onClose?.();
    returnFocusTo(opener, panelId);
  };

  return (
    <Drawer
      opened={opened}
      onClose={close}
      position="right"
      size={size ?? 'md'}
      withOverlay={!wide}
      trapFocus={!wide}
      lockScroll={!wide}
      closeOnClickOutside={!wide}
      closeOnEscape={closeOnEscape}
      returnFocus
      closeButtonProps={{ 'aria-label': closeLabel }}
      title={
        <Group gap="xs">
          <Text fw={600}>{title}</Text>
          {subtitle !== undefined && subtitle !== '' ? (
            <Text size="sm" c="dimmed">
              {subtitle}
            </Text>
          ) : null}
          {badge}
        </Group>
      }
      data-panel={panelId}
      data-wide={wide ? 'true' : 'false'}
    >
      <Stack gap="md">
        {children}

        {/* ⛔ `D15-06`: no footer - no empty button row either. */}
        {footer !== undefined && footer !== null && footer !== false ? (
          <Group justify="flex-end" gap="xs">
            {footer}
          </Group>
        ) : null}
      </Stack>
    </Drawer>
  );
}

/** What is currently focused, if it is not `<body>` and not the drawer itself. */
function focusedOutside(panelId: string): HTMLElement | null {
  const active = document.activeElement;
  if (!(active instanceof HTMLElement) || active === document.body) return null;

  return insidePanel(active, panelId) ? null : active;
}

/**
 * Returns focus to the opener after closing.
 *
 * ⚠ Only if focus is lost (on `<body>`) or stayed in the drawer that
 * is disappearing. On a wide screen the page is alive: the person may have already moved to
 * another field, and yanking them from there back to the opener is worse than nothing.
 * The timer lets the drawer finish disappearing from the address and the layout.
 */
function returnFocusTo(opener: HTMLElement | null, panelId: string): void {
  if (opener === null) return;

  window.setTimeout(() => {
    if (!opener.isConnected) return;

    const active = document.activeElement;
    const lost =
      active === null ||
      active === document.body ||
      !active.isConnected ||
      insidePanel(active, panelId);
    if (lost) opener.focus({ preventScroll: true });
  }, 0);
}

function insidePanel(element: Element, panelId: string): boolean {
  return element.closest('[data-panel]')?.getAttribute('data-panel') === panelId;
}
