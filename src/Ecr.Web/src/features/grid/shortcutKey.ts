/**
 * Grid shortcuts Ctrl+S / Ctrl+Z / Ctrl+Y (AN-39 / L8-05).
 *
 * ⛔ `event.key` used to be compared: on a Cyrillic layout `key` = "я"/"н"/"і",
 * with CapsLock and Ctrl+Shift+Z — a capital letter, so undo/redo/save did not work,
 * and Ctrl+S was given to the browser ("save page"). The physical key is `event.code`.
 *
 * ⛔ N3-11: but `code` is the PHYSICAL key, not the letter: on QWERTZ Ctrl+Z (letter "z") sits on `KeyY`, and
 * on AZERTY "z" is on `KeyW`. So the Latin `key` goes FIRST (it is the shortcut's letter on this layout), and
 * `code` is a fallback only when `key` is not Latin (Cyrillic, Hebrew…) or empty.
 *
 * ⚠ Ctrl+Alt (AltGr on Windows, T4-07) is a printable character, not a shortcut:
 * `AltGr+Z` on a Polish layout gives "ż" and must not undo an edit.
 *
 * ⚠ An empty `code` (synthetic events, old agents) — `key` case-insensitively.
 */
export type GridShortcut = 'save' | 'undo' | 'redo';

export function gridShortcut(event: {
  code: string;
  key: string;
  shiftKey: boolean;
  altKey: boolean;
}): GridShortcut | null {
  if (event.altKey) return null;

  const key = event.key.toLowerCase();
  const letter = /^[a-z]$/.test(key)
    ? key
    : event.code === 'KeyS'
      ? 's'
      : event.code === 'KeyZ'
        ? 'z'
        : event.code === 'KeyY'
          ? 'y'
          : event.code === ''
            ? key
            : '';

  if (letter === 's') return 'save';
  if (letter === 'z') return event.shiftKey ? 'redo' : 'undo';
  if (letter === 'y') return 'redo';

  return null;
}

/**
 * F9 — sheet recalculation (`UI-41`, mockup `screen-document.js`: `k === 'F9'` → `doRecalc`).
 *
 * ⚠ Only a "bare" F9: Ctrl/Alt/Shift/Meta+F9 are others' combinations (OS, browser, screen reader).
 * ⚠ `code` first, `key` as a fallback for synthetic events and agents without `code`.
 */
export function isRecalculateKey(event: {
  code: string;
  key: string;
  ctrlKey: boolean;
  altKey: boolean;
  shiftKey: boolean;
  metaKey: boolean;
}): boolean {
  if (event.ctrlKey || event.altKey || event.shiftKey || event.metaKey) return false;

  return event.code === 'F9' || (event.code === '' && event.key === 'F9');
}

/**
 * ✎ DOCUX L2: F8 — to the next empty required cell of the sheet, Shift+F8 — to the previous (`needsInputStore`).
 * F8 is free in browsers and in the grid. `1` — next, `-1` — previous, `null` — not this key (also with Ctrl/Alt/Meta).
 */
export function needsInputStepKey(event: {
  code: string;
  key: string;
  ctrlKey: boolean;
  altKey: boolean;
  shiftKey: boolean;
  metaKey: boolean;
}): 1 | -1 | null {
  if (event.ctrlKey || event.altKey || event.metaKey) return null;
  if (!(event.code === 'F8' || (event.code === '' && event.key === 'F8'))) return null;

  return event.shiftKey ? -1 : 1;
}

/**
 * Shift+F5 — re-read the sheet's tables from the server (LIVE-REFRESH B3), without reloading the page.
 *
 * ⚠ Only Shift without Ctrl/Alt/Meta: a bare F5 and Ctrl+F5 stay with the browser (reload). The grid
 * does not take Shift+F5 (`gridShortcut`, `isRecalculateKey`, `isFullToggleKey`, `f2Edit.ts`).
 */
export function isRefreshKey(event: {
  code: string;
  key: string;
  ctrlKey: boolean;
  altKey: boolean;
  shiftKey: boolean;
  metaKey: boolean;
}): boolean {
  if (!event.shiftKey || event.ctrlKey || event.altKey || event.metaKey) return false;

  return event.code === 'F5' || (event.code === '' && event.key === 'F5');
}

/**
 * Whether the keypress came from a place where the key belongs to input, not to the page: a field, a cell
 * editor, a dialog. There F9 does not start a recalculation — otherwise an uncommitted entry in the editor
 * (`keyCommitGate`) would be bypassed, and an action behind a modal window would happen "behind its back".
 */
export function isTypingOrDialogTarget(target: EventTarget | null): boolean {
  if (!(target instanceof Element)) return false;
  if (target.closest('[role="dialog"], [role="alertdialog"]') !== null) return true;
  if (target instanceof HTMLElement && target.isContentEditable) return true;

  return target.closest('input, textarea, select, [contenteditable="true"]') !== null;
}
