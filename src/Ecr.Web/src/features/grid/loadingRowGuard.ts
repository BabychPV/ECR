import { useEffect, useRef, type RefObject } from 'react';
import { isStepping } from './keyCommitGate';

/** The cell takes its keys again only after this pause: a word typed across the moment of arrival must not lose its beginning. */
export const QuietMs = 500;
/** One message for a series of attempts, not one for every key. */
const MessageEveryMs = 4_000;

/** The place an action reaches; `why` - its rows are not here yet, in words for the person, `null` - they are. */
export interface LoadingPlace {
  readonly place: string;
  readonly why: string | null;
  /** The action reads its rows itself: it is not refused but goes this way. */
  readonly instead?: () => void;
}

/** What is about to act: `copy` and `cut` reach the whole selection, `fill` is Ctrl+D, everything else the selected cell. */
export type LoadingAction = 'edit' | 'copy' | 'cut' | 'fill';

/** By the place of the key: the letter is another one on a Russian or Kazakh keyboard. */
const isFillDown = (event: Event): boolean =>
  event instanceof KeyboardEvent && event.code === 'KeyD' && (event.ctrlKey || event.metaKey) && !event.shiftKey && !event.altKey;

/** Keys that change the selected cell. Shortcuts go on: undo and a paste read the rows they need first, saving does not touch the cell. */
function edits(event: KeyboardEvent): boolean {
  if ((event.ctrlKey || event.metaKey) && !event.getModifierState('AltGraph')) return event.key === 'Enter';

  return event.key.length === 1 || ['Enter', 'F2', 'Delete', 'Backspace'].includes(event.key);
}

/**
 * fx-head-preview-raw-codes with paging: a row that is not read yet can be looked at, scrolled over and selected - nothing else, and an attempt
 * says why. ⛔ Stopped at the window, before the key queue of the grid (`keyCommitGate.ts`): it holds keys for up to 250 ms, and what was typed for
 * the grey row would land when the row arrives. A key the queue carries out later comes here again and is judged by the cell it has reached.
 *
 * @param reached Read at the moment of the action; `null` - nothing here is waited for (read-only table, total row, no selection).
 */
export function useLoadingRowGuard(
  container: RefObject<HTMLElement | null>,
  reached: (action: LoadingAction) => LoadingPlace | null,
  refused: (why: string) => void,
): void {
  const now = useRef({ reached, refused });
  now.current = { reached, refused };

  useEffect(() => {
    let last = { place: '', at: -Infinity, why: '' };
    let told = { at: -Infinity, why: '' };
    // After a click the grid may leave the focus on the page itself: such a key belongs to the table that was touched last.
    let touched = false;
    const touch = (event: Event): void => { touched = event.target instanceof Node && container.current?.contains(event.target) === true; };
    const stop = (event: Event): void => {
      const target = event.target;
      const inside = target instanceof Node && (container.current?.contains(target) === true || (target === document.body && touched));
      // An open field belongs to a row that was here when it opened; its value finds the row by itself.
      if (!inside || (target instanceof Element && target.closest('input,textarea,select,[contenteditable="true"]') !== null)) return;
      const fill = isFillDown(event);
      if (event instanceof KeyboardEvent && !fill && !edits(event)) return;
      const cell = now.current.reached(event.type === 'copy' || event.type === 'cut' ? event.type : fill ? 'fill' : 'edit');
      if (cell === null) return;
      const at = performance.now();
      // The row has just come, and the person is still typing the word that was refused: its rest is refused as well.
      const rest = cell.instead === undefined && cell.place === last.place && at - last.at <= QuietMs;
      const why = cell.why ?? (rest ? last.why : null);
      if (why === null) return;
      // An arrow is still taking the person off this row: the key goes into the queue and comes here again. ⛔ No step came - the same cell - and it
      // is refused then, also when the row has arrived meanwhile. Before, a quick «↑ 851» lost the 8 and typed 51.
      if (cell.why !== null && !fill && event instanceof KeyboardEvent && container.current !== null && isStepping(container.current)) {
        last = { place: cell.place, at, why };
        return;
      }
      event.preventDefault();
      event.stopImmediatePropagation();
      if (cell.instead !== undefined) {
        cell.instead();
        return;
      }
      last = { place: cell.place, at, why };
      if (why === told.why && at - told.at < MessageEveryMs) return;
      told = { at, why };
      now.current.refused(why);
    };
    const kinds = ['keydown', 'copy', 'cut', 'dblclick', 'beforeinput'];
    for (const kind of kinds) window.addEventListener(kind, stop, true);
    for (const kind of ['pointerdown', 'mousedown', 'focusin']) window.addEventListener(kind, touch, true);

    return () => {
      for (const kind of kinds) window.removeEventListener(kind, stop, true);
      for (const kind of ['pointerdown', 'mousedown', 'focusin']) window.removeEventListener(kind, touch, true);
    };
  }, [container]);
}
