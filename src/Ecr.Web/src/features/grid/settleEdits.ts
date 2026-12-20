import { useCallback, useRef, useState } from 'react';
import { notifications } from '@mantine/notifications';
import { t } from '@/shared/i18n';
import { flushUnsaved, hasUnsavedChanges } from '@/shared/ui/unsavedSources';
import type { HeldEdit } from './pendingStore';

/**
 * AN-28 / L8-01: actions on a document (Submit, Approve/Reject, Validate, Export,
 * Import Apply, Recalculate, version migration) first save what the operator
 * just typed in the grid.
 *
 * Defect: these buttons did NOT call `flushUnsaved`. Typed a value -> immediately
 * Submit: POST /submit went before the PATCH (500 ms debounce + closing the
 * editor on the next frame), the server submitted without the value, and the later
 * PATCH got 403 `DocumentSubmitted` - the value was lost silently.
 */

/**
 * Waits until RevoGrid commits the open editor (frame + tick), and saves
 * everything. `false` - part could not be saved (server refusal, conflict, timeout).
 *
 * ⚠ A fallback timeout, because `requestAnimationFrame` does not fire in a background
 * tab: without it the action would hang until returning to the tab.
 */
export async function settleAndFlushEdits(): Promise<boolean> {
  await new Promise<void>((resolve) => {
    const fallback = setTimeout(resolve, 100);
    requestAnimationFrame(() => {
      clearTimeout(fallback);
      setTimeout(resolve, 0);
    });
  });

  return hasUnsavedChanges() ? flushUnsaved() : true;
}

/**
 * Who can show a held cell: switch the sheet, scroll, highlight.
 *
 * ⚠ Registered by the document page - only it knows the sheets and tables; the action buttons
 * (`SheetActions`, `ExportButton`, `ImportPanel`, ...) do not know about them.
 */
type HeldEditRevealer = (held: HeldEdit) => void;

let revealer: HeldEditRevealer | null = null;

/**
 * Where to get the held edit from. Set by `autosave.ts` (the store owner).
 *
 * ⛔ Not a static import of `pendingStore`: this module is pulled in by `SheetActions`/`ExportButton`,
 * and those by `PeriodsPage`; a store with `cellValue`/`decimal` added ~2.7 KB to the route (D-132).
 */
let heldEditLookup: (() => HeldEdit | null) | null = null;

export function registerHeldEditLookup(lookup: () => HeldEdit | null): void {
  heldEditLookup = lookup;
}

/** Sets the held-cell display; returns the unset (only its own). */
export function registerHeldEditRevealer(reveal: HeldEditRevealer): () => void {
  revealer = reveal;

  return () => {
    if (revealer === reveal) revealer = null;
  };
}

export interface WhenEditsSavedOptions {
  /**
   * The action only READS what is saved (Validate, Export): unsaved data does not block it -
   * it works on the saved data, and the operator sees a warning (AN-28 P2-1).
   * Only actions that change state or data are blocked: there a lost value
   * would be submitted without it.
   */
  readonly readOnly?: boolean;
}

/**
 * Explains why the unsaved data was not saved.
 *
 * ⛔ AN-28 P2-1: before - one general toast after 3 s of silence. Now a held
 * (rejected by the server) edit is named immediately, with the server's reason, and the
 * cell itself is shown (`revealer`): otherwise the operator would search for it across 91 tables.
 */
function explainUnsaved(options: WhenEditsSavedOptions): void {
  const held = heldEditLookup?.() ?? null;

  if (options.readOnly === true) {
    notifications.show({ color: 'statusWarning', message: t('document.unsavedNotIncluded') });
  } else if (held === null) {
    notifications.show({ color: 'statusError', message: t('document.unsavedBlocksAction') });
  } else {
    notifications.show({
      color: 'statusError',
      title: t('document.heldEditBlocksAction'),
      message: held.message,
    });
  }

  if (held !== null) revealer?.(held);
}

/**
 * Runs `action` ONLY after the unsaved data is successfully saved. If
 * saving failed - the action is not run (except `readOnly`), the operator sees
 * the reason, and the held cell is highlighted.
 *
 * @returns Whether `action` was run.
 */
export async function whenEditsSaved(
  action: () => void,
  options: WhenEditsSavedOptions = {},
): Promise<boolean> {
  const saved = await settleAndFlushEdits();

  if (!saved) explainUnsaved(options);

  if (saved || options.readOnly === true) {
    action();

    return true;
  }

  return false;
}

/** Button action: synchronous or a promise (`mutateAsync`) - then the button is busy until it ends. */
type SettledAction = () => void | Promise<unknown>;

/**
 * Document action button: busy state and single-flight for the WHOLE path
 * "save what was typed -> action" (AN-28 P2-2).
 *
 * ⛔ What was broken. `whenEditsSaved` lasts a frame + a PATCH round trip (up to 3 s), and
 * `loading={mutation.isPending}` during that time is false: the mutation has not started yet.
 * The button stayed active with no sign of work, and a second click queued a
 * second Submit/Approve/Apply/export (probe log: flush, flush,
 * POST submit, POST submit).
 *
 * ⚠ The guard is SYNCHRONOUS (`useRef`), not via React state: `disabled` takes effect only
 * on the next render, and a double click gets in earlier (the same lesson as
 * `recalculateInFlight` in `SheetActions`). `settling` is for display (`loading`).
 *
 * ⚠ If the action returns a promise (`mutateAsync`), the busy state is held until it
 * ends: otherwise there would be a gap between "saved" and the mutation's `isPending`.
 * The promise's failure is shown by the mutation itself (`onError`); here it is only swallowed.
 *
 * @param busy External busy state (the mutation is already in flight) - the click is ignored.
 */
export function useSettledAction(busy = false): {
  /** Saving of what was typed or the action itself is in progress. */
  readonly settling: boolean;
  /** Runs `action` after saving; a repeated call while the previous one is in progress does nothing. */
  readonly run: (action: SettledAction, options?: WhenEditsSavedOptions) => void;
} {
  const [settling, setSettling] = useState(false);
  const inFlight = useRef(false);
  const busyNow = useRef(busy);
  busyNow.current = busy;

  const run = useCallback((action: SettledAction, options: WhenEditsSavedOptions = {}): void => {
    if (inFlight.current || busyNow.current) return;

    inFlight.current = true;
    setSettling(true);

    let running: Promise<unknown> | undefined;
    void whenEditsSaved(() => {
      const result = action();
      if (result instanceof Promise) running = result;
    }, options)
      .then(async () => {
        await running?.catch(() => undefined);
      })
      .finally(() => {
        inFlight.current = false;
        setSettling(false);
      });
  }, []);

  return { settling, run };
}

/**
 * ✎ UI-14: shows the first held (rejected by the server) edit - the link
 * "Show" in the saving state above the grids. Retrying the save stays the grid's
 * "Retry save" button (`DocumentGrid.tsx`), here only the jump to it.
 *
 * @returns Whether there was anything to show.
 */
export function revealFirstHeldEdit(): boolean {
  const held = heldEditLookup?.() ?? null;
  if (held === null || revealer === null) return false;

  revealer(held);

  return true;
}
