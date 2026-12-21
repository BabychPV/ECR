import type { KeyboardEvent } from 'react';

/**
 * `Enter` in a dialog field = the primary action (G1, tester 06.12: B-01…B-06 - «Enter does not submit» in the dialogs of a new
 * version, sheet, row, user, channel).
 *
 * The primary action is the button with `data-dialog-primary`, and without a mark - the ONLY filled (`filled`, no `variant` or
 * `variant="filled"`) dialog button (several without a mark are ambiguous, `Enter` presses nothing). Works in the `FormModal` and `ResizableModal` shells (and through them - in `ConfirmModal`,
 * `ReasonModal`, `Wizard` and dialogs that moved to `FormModal`).
 *
 * ⛔ When `Enter` presses NOTHING:
 * - not from a text field (button, link, checkbox) - there `Enter` does its native thing;
 * - `textarea` and editor (`contenteditable`) - there `Enter` inserts a line break; `Ctrl+Enter` from a `textarea` is the action;
 * - a list field (`role="combobox"`, `aria-haspopup`): `Enter` picks a list item, and does not save the form;
 * - the event was already taken by someone else (`defaultPrevented`), IME composition, modifiers;
 * - the primary button is disabled or busy (`data-loading`) - a disabled button promises no action;
 * - a dangerous action (color `statusError`) without an explicit mark: `ConfirmModal` keeps focus on «Cancel» (`L6`), and
 *   `Enter` in the «type the name» field must not delete on the person's behalf.
 */
const NotFilled = new Set(['default', 'subtle', 'light', 'outline', 'transparent', 'white']);

function isDanger(button: HTMLElement): boolean {
  return (button.getAttribute('style') ?? '').includes('statusError');
}

function usable(button: HTMLButtonElement): boolean {
  return !button.disabled && button.getAttribute('data-disabled') !== 'true' && !button.hasAttribute('data-loading');
}

/**
 * The primary button of the `root` dialog or `null` if there is none or it would do nothing now.
 *
 * ✎ fx-dialogs-lows (AC-1): the explicit `data-dialog-primary` mark weighs the most; WITHOUT a mark the primary is only the ONLY
 * filled dialog button - not «the last of several» (guessing silently pressed «Add another» instead of «Save»). Several
 * filled ones without a mark are ambiguous, `Enter` presses nothing: the developer sets `data-dialog-primary`.
 * A dangerous one (`statusError`) - never, even if marked.
 */
export function dialogPrimary(root: ParentNode): HTMLButtonElement | null {
  const marked = root.querySelectorAll<HTMLButtonElement>('button[data-dialog-primary]');
  const explicit = marked.item(marked.length - 1) as HTMLButtonElement | null;
  if (explicit !== null) return usable(explicit) && !isDanger(explicit) ? explicit : null;

  const candidates = Array.from(root.querySelectorAll<HTMLButtonElement>('button.mantine-Button-root')).filter(
    (button) => !NotFilled.has(button.getAttribute('data-variant') ?? 'filled') && button.closest('[data-dialog-no-enter]') === null,
  );
  const only = candidates.length === 1 ? candidates[0] : undefined;
  if (only === undefined || isDanger(only)) return null;

  return usable(only) ? only : null;
}

/** Whether `Enter` from this node means «save the form», and not the node's own native action. */
export function isSubmitEnter(event: Pick<KeyboardEvent, 'key' | 'shiftKey' | 'altKey' | 'metaKey' | 'ctrlKey' | 'defaultPrevented' | 'target'> & {
  readonly nativeEvent?: { readonly isComposing?: boolean };
}): boolean {
  if (event.key !== 'Enter' || event.defaultPrevented || event.shiftKey || event.altKey || event.metaKey) return false;
  if (event.nativeEvent?.isComposing === true) return false;

  const target = event.target as HTMLElement | null;
  if (target === null || typeof target.tagName !== 'string') return false;
  if (target.closest('[data-dialog-no-enter]') !== null) return false;

  if (target.tagName === 'TEXTAREA') return event.ctrlKey;
  if (event.ctrlKey || target.tagName !== 'INPUT') return false;

  const input = target as HTMLInputElement;
  if (['button', 'submit', 'reset', 'checkbox', 'radio', 'file', 'range', 'color'].includes(input.type)) return false;
  if (input.getAttribute('role') === 'combobox' || input.hasAttribute('aria-haspopup')) return false;

  return true;
}

/**
 * The dialog `keydown` handler: `Enter` in a field presses the primary button.
 *
 * ⚠ After pressing - `preventDefault()`: the outer handler (the shell's `Modal` root) sees the event already taken and does not
 * press a second time.
 */
export function submitOnEnter(event: KeyboardEvent<HTMLElement>): void {
  if (!isSubmitEnter(event)) return;

  const scope = (event.target as HTMLElement).closest('[role="dialog"]') ?? event.currentTarget;
  const primary = dialogPrimary(scope);
  if (primary === null) return;

  event.preventDefault();
  primary.click();
}
