/**
 * Lifecycle dialogs that live in the `?dialog=` address. A separate small module: the page reads the address statically, and
 * the dialogs themselves (`LifecycleDialogs`) — lazily, so the constants cannot live in the dialogs chunk.
 */
export const LifecycleDialogIds = ['activate', 'end', 'renew', 'delete'] as const;
export type LifecycleDialogId = (typeof LifecycleDialogIds)[number];

/** Address parameter of the open dialog. */
export const DialogParam = 'dialog';

/** Dialog from the address; unknown — `null`. */
export function readLifecycleDialog(value: string | null): LifecycleDialogId | null {
  return (LifecycleDialogIds as readonly string[]).includes(value ?? '') ? (value as LifecycleDialogId) : null;
}
