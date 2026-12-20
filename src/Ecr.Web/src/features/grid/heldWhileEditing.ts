import { useEffect, useReducer, useState } from 'react';

/**
 * ⛔ integ-fx-grid-freshness AC-3 (tester A-03: "100" typed at 60 ms/char into a fresh document, saved as "10"): a new
 * RevoGrid `source` (`dataSourceChanged` → `setData`) in the middle of typing redraws the editor - `revogr-edit` gets a new
 * `editCell` from the model, and what was typed after the first character is lost. A background re-read of the slice (end of recalculation, someone else's
 * edit, "Refresh") now does not reach the grid while the cell editor is open: new rows are handed over as soon as it closes.
 *
 * ⚠ Only the grid's `source` is held: the formula bar, totals and "needed value" read fresh rows, as before.
 */

const EditWrapper = '.edit-input-wrapper';

/** How often, while rows are held, to check whether the editor has already closed. */
export const EditorCloseCheckMs = 50;

/** Whether a RevoGrid cell editor is open in the container. */
export function editorOpenIn(container: ParentNode | null): boolean {
  return container !== null && container.querySelector(EditWrapper) !== null;
}

/**
 * `value`, but while an editor of a cell is open in `containerOf()` - the previous value; the new one is handed over after it closes.
 *
 * @param containerOf Grid container (read each time: the node appears after the first slice).
 */
export function useHeldWhileEditing<T>(value: T, containerOf: () => ParentNode | null): T {
  const [held, setHeld] = useState(value);
  const [, recheck] = useReducer((tick: number) => tick + 1, 0);
  const holding = held !== value && editorOpenIn(containerOf());

  // Derived state (an allowed React pattern): no editor - accept the new value.
  if (held !== value && !holding) setHeld(value);

  useEffect(() => {
    if (!holding) return undefined;
    const check = (): void => {
      if (!editorOpenIn(containerOf())) recheck();
    };
    // ✎ integ-fx-grid-requests AC-4: the editor disappears - new rows are handed over IMMEDIATELY with this (a DOM observer), not within ≤ 50 ms:
    // the grid draws the committed value from `source` (not from its own store), so in those milliseconds the cell "went back" to the old one.
    const container = containerOf();
    const observer = container !== null && typeof MutationObserver !== 'undefined' ? new MutationObserver(check) : null;
    if (container !== null) observer?.observe(container as Node, { childList: true, subtree: true });
    const timer = setInterval(check, EditorCloseCheckMs);

    return () => {
      observer?.disconnect();
      clearInterval(timer);
    };
  }, [holding, containerOf]);

  return holding ? held : value;
}
