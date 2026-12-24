/**
 * Ctrl+V after the cell editor closes (T4-02, P1) - version 2, "armed".
 *
 * ⛔ Defect: Chrome determines the `paste` target for a non-editable element by the
 * text SELECTION, not by `activeElement`. After the editor opens/closes
 * the selection stays in a `<p>` outside the grid wrapper, so the wrapper's React
 * `onPaste` (`DocumentGrid`) does not see the event - the paste silently
 * does not happen until F5; after Esc focus is on `<body>` altogether.
 *
 * ⛔ Version 1 (e9028f0c) had a hole found by "Audit": the "last active
 * grid" was never reset, so after a click on a neutral area Ctrl+V from an
 * EXTERNAL buffer flew into the grid (and without a selection - to corner (0,0), silently
 * overwriting other cells). Now the listener lives only while the grid is ARMED:
 *  - arming: `focuscell`, `afteredit`, keydown inside the grid;
 *  - disarming: pointerdown/mousedown OUTSIDE the grid (including `<body>`),
 *    `focusin` on an element outside the grid, tab hide/window blur, unsubscribe
 *    (unmount) and a fuse - `ArmTtlMs` after the last activity in the grid;
 *  - `blur`/Esc->`<body>` itself does NOT disarm (this is exactly the T4-02 case);
 *  - paste only when there is a real selection (`hasSelection`); without it we
 *    do nothing and do NOT call `preventDefault`.
 * Paste into `<input>`/`<textarea>`/`select`/contenteditable (including the cell
 * editor), in a modal and inside the grid (React sees it) is not touched.
 */

import { isContainerRendered } from './containerRendered';

/** Fuse: arming expires this many ms after the last activity in the grid. */
export const ArmTtlMs = 30_000;

let armed: HTMLElement | null = null;

const EditableSelector = 'input, textarea, select, [contenteditable=""], [contenteditable="true"]';
export const ModalSelector = '[role="dialog"], [aria-modal="true"], dialog[open]';

const outsideOf = (container: HTMLElement, target: EventTarget | null): boolean => !(target instanceof Node && container.contains(target));

/**
 * Whether a paste that landed OUTSIDE the grid is meant for it: the grid was worked with last and is on the screen, no window is open, and
 * neither the target nor the focus is a foreign field or button. One rule for the redirect below and for the key queue (`keyCommitGate.ts`).
 */
export function acceptsOutsidePaste(container: HTMLElement, target: EventTarget | null): boolean {
  const doc = container.ownerDocument;
  if (armed !== container || !container.isConnected) return false;
  // ⛔ N3-12: a hidden (`display: none`) grid does not accept paste - it stayed armed for up to 30 s.
  if (!isContainerRendered(container)) return false;
  if (!outsideOf(container, target)) return false;
  if (target instanceof Element && target.closest(EditableSelector) !== null) return false;
  if (doc.querySelector(ModalSelector) !== null) return false;

  // Focus in a foreign element outside the grid - the paste is not for the grid. Focus on
  // `body` or inside the grid (the cell focus holder) - our case.
  const focused = doc.activeElement;

  return focused === null || focused === doc.body || focused === doc.documentElement || !outsideOf(container, focused);
}

export function installBodyPasteRedirect(
  container: HTMLElement,
  onPaste: (event: ClipboardEvent) => void,
  hasSelection: () => boolean,
): () => void {
  const doc = container.ownerDocument;
  const win = doc.defaultView;
  let ttl: ReturnType<typeof setTimeout> | null = null;

  const disarm = (): void => {
    if (ttl !== null) clearTimeout(ttl);
    ttl = null;
    if (armed === container) armed = null;
  };

  const arm = (): void => {
    armed = container;
    if (ttl !== null) clearTimeout(ttl);
    ttl = setTimeout(disarm, ArmTtlMs);
  };

  const outside = (target: EventTarget | null): boolean => outsideOf(container, target);

  const onPointerDown = (event: Event): void => {
    if (outside(event.target)) disarm();
  };

  const onFocusIn = (event: FocusEvent): void => {
    const target = event.target;
    if (target === doc.body || target === doc.documentElement) return;
    if (outside(target)) disarm();
  };

  const onVisibility = (): void => {
    if (doc.visibilityState === 'hidden') disarm();
  };

  const handler = (event: ClipboardEvent): void => {
    if (event.defaultPrevented || !acceptsOutsidePaste(container, event.target) || !hasSelection()) return;

    onPaste(event);
  };

  container.addEventListener('focuscell', arm);
  container.addEventListener('afteredit', arm);
  container.addEventListener('keydown', arm, true);
  doc.addEventListener('pointerdown', onPointerDown, true);
  doc.addEventListener('mousedown', onPointerDown, true);
  doc.addEventListener('focusin', onFocusIn, true);
  doc.addEventListener('visibilitychange', onVisibility);
  win?.addEventListener('blur', disarm);
  doc.addEventListener('paste', handler);

  return () => {
    container.removeEventListener('focuscell', arm);
    container.removeEventListener('afteredit', arm);
    container.removeEventListener('keydown', arm, true);
    doc.removeEventListener('pointerdown', onPointerDown, true);
    doc.removeEventListener('mousedown', onPointerDown, true);
    doc.removeEventListener('focusin', onFocusIn, true);
    doc.removeEventListener('visibilitychange', onVisibility);
    win?.removeEventListener('blur', disarm);
    doc.removeEventListener('paste', handler);
    disarm();
  };
}
