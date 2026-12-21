/**
 * A2: F2 in the document grid opens the editor of the current cell (as in Excel).
 *
 * RevoGrid 4.11 does not know F2 at all (`KeyboardService.keyDown`: Enter → `change()`, a character →
 * `change(key)`, the rest is navigation), so in `DocumentGrid` F2 did nothing, although
 * TESTER-SCENARIOS item "Keyboard" mentions it.
 *
 * ⚠ Not our own opening path: F2 becomes Enter for ALL subsequent readers of this same event (as
 * `keyboardCompat.ts` does for legacy Enter). Then the permission check is the same as for Enter:
 * RevoGrid `canEdit()` (the grid's `readonly` attribute - closed period, view - and column `readonly`
 * from `decide()`, totals row); and the input queue `keyCommitGate.ts` sees a plain
 * Enter: it holds the "opening" window (a character right after F2 is not lost) and does NOT consider the editor
 * "typed into" (A1-03) - arrows move the cursor in the text, Esc cancels, Enter/Tab save.
 *
 * ⛔ The listener is on `window` in the capture phase: the input queue listens on `document` (capture) and must
 * already see Enter. `window` in the capture phase always runs before `document`.
 *
 * There is one difference from Enter: the cursor at the end of the value (Enter leaves it where the
 * browser put it).
 */

const EditWrapper = '.edit-input-wrapper';

/** How long after F2 we wait for the editor field focus to put the cursor at the end. */
const CaretWaitMs = 1500;

/** `<input>` types where the selection API works. */
const TextLike = new Set(['text', 'search', 'url', 'tel', 'password']);

function inEditor(target: EventTarget | null): boolean {
  return target instanceof Element && target.closest(EditWrapper) !== null;
}

/** Whether this is an F2 that should open the editor: no modifiers, outside the editor field. */
export function isOpenEditorF2(event: KeyboardEvent): boolean {
  if (event.key !== 'F2' || event.isComposing) return false;
  if (event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return false;

  return !inEditor(event.target);
}

/** Installs F2 on the grid container; returns an unsubscribe function. */
export function installF2Edit(container: HTMLElement): () => void {
  const doc = container.ownerDocument;
  const win = doc.defaultView;
  let caretUntil = 0;

  const onKeyDown = (event: KeyboardEvent): void => {
    if (!isOpenEditorF2(event)) return;

    const target = event.target;
    if (!(target instanceof Node) || !container.contains(target)) return;
    // The editor is already open (focus has not reached the field yet) - Enter here would save it.
    if (container.querySelector(EditWrapper) !== null) return;

    // ⚠ `key` on the prototype is only a getter: an own property shadows it for all subsequent
    // listeners of this event (input queue, RevoGrid). F2 has no default action in the browser.
    Object.defineProperty(event, 'key', { value: 'Enter', configurable: true });
    caretUntil = Date.now() + CaretWaitMs;
  };

  const onFocusIn = (event: FocusEvent): void => {
    if (caretUntil === 0) return;

    const target = event.target;
    if (!inEditor(target)) return;

    const due = Date.now() <= caretUntil;
    caretUntil = 0;
    if (!due || !(target instanceof HTMLInputElement) || !TextLike.has(target.type)) return;

    const end = target.value.length;
    target.setSelectionRange(end, end);
  };

  win?.addEventListener('keydown', onKeyDown, true);
  container.addEventListener('focusin', onFocusIn);

  return () => {
    win?.removeEventListener('keydown', onKeyDown, true);
    container.removeEventListener('focusin', onFocusIn);
  };
}
