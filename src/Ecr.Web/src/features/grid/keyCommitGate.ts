/**
 * Serialization of fast keyboard input in grid cells (T3-01, P2,
 * data corruption risk).
 *
 * ⛔ Defect (tester, pass 3): the sequence `Enter, 1, Enter, Enter, 2,
 * Enter` without pauses glued the values together (`R2.QTY = 12` instead of 1 and 2,
 * `NAME = aaabbbccc`) and wrote them to the WRONG cell. With a pause of >= 0.1 s everything
 * worked; triggers: barcode scanner, macro, auto-typing.
 *
 * ⛔ Root cause (RevoGrid 4.11, `revogr-overlay-selection` +
 * `keyboard.service`): Enter in the editor SYNCHRONOUSLY saves the cell and closes the
 * editor, but focus moves to the next row via `focusNext()` →
 * `keyChangeSelection()`, which first waits `timeout(RESIZE_INTERVAL + 30)`
 * (~70 ms). In this window focus is still on the SAME cell while the editor is already
 * closed - so the next Enter (the "non-editing" mode) opens the editor
 * again on it, and the editor shows the value just saved; the next character
 * is appended to it (`1` + `2` = `12`). Then the late "arrow down"
 * moves focus, and the rest of the input lands in the wrong place. Likewise, after opening, the editor
 * focuses its `<input>` only after `await timeout()`, so
 * characters that arrive before that are lost.
 *
 * ⚠ The fix is not a second copy of the commit logic (see `keyboardCompat.ts`) but a
 * key QUEUE in the container's capture phase: as soon as Enter/Tab has committed the cell
 * (or Enter/a character has opened the editor), subsequent keys are held and
 * replayed in order once RevoGrid has finished the transition (the
 * `focuscell` event / focus on the editor's `<input>`) or a fallback timeout passes. This way
 * each value lands in its own cell, in input order; normal human
 * typing speed is not delayed - the window opens only after Enter/Tab.
 */

import { cellSplitRequest, splitAskedIn } from '@/features/permits/history/splitRequest';
import { acceptsOutsidePaste, ModalSelector } from './bodyPaste';
import { gridShortcut } from './shortcutKey';
import { isContainerRendered } from './containerRendered';
import { isEnterKeyEvent } from './keyboardCompat';
import { CopiedEntriesType } from './listClipboard';

/** Fallback timeout for the end of the focus transition (last row - there will be no `focuscell`). */
export const CommitSettleMs = 250;
/** Fallback timeout for focus on the `<input>` of a just-opened editor. */
export const OpenSettleMs = 200;
/**
 * T5-01: window ceiling. The fallback timeouts above do not "release anything": while
 * the RevoGrid transition is STILL IN PROGRESS (saved editor in the DOM, or opened one not yet
 * focused), the window stays held, but no longer than this ceiling.
 */
export const MaxHoldMs = 1500;
/** The grid draws a field on the next frame or two; with this many gone by it will not come. Counted in frames: a hidden page has none. */
const MaxHoldFrames = 60;
/** F255: the window for a shared month may still be loading; no key goes to the cells behind it for that long. Then its part of the page is lost. */
const MaxWindowLoadMs = 15_000;
/** Step for checking the end of the transition while the window is open. */
const PollMs = 4;

const EditWrapper = '.edit-input-wrapper';

/**
 * A1-03: keys that move grid focus through RevoGrid's `keyChangeSelection` - i.e.
 * with the same ~70 ms pause (`timeout(RESIZE_INTERVAL + 30)`) as after Enter.
 */
const NavKeys = new Set(['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'Tab']);
const ArrowKeys = new Set(['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight']);

/** `<input>` types where the selection API works (`setRangeText`). */
const TextLike = new Set(['text', 'search', 'url', 'tel', 'password']);

function inEditor(target: EventTarget | null): boolean {
  return target instanceof Element && target.closest(EditWrapper) !== null;
}

/** Event from the field of an open cell editor (RevoGrid light DOM bubbles up to the grid wrapper). */
export function isInCellEditor(target: EventTarget | null): boolean {
  return inEditor(target);
}

function isPrintable(event: KeyboardEvent): boolean {
  // Modifier combinations were filtered out earlier (`onKeyDown`); only a character here.
  return event.key.length === 1;
}

/**
 * AltGr character (`@`, `€`, `{`, `\`...). In a browser on Windows AltGr = ctrlKey +
 * altKey at once (T4-07), on other OSes - `getModifierState('AltGraph')`.
 * This is a PRINTABLE character, not a shortcut: it must be queued like a regular
 * letter, otherwise it is lost when it arrives < 30 ms after Enter.
 *
 * ⚠ Ctrl+Alt+letter on a layout without AltGr (key matches the letter of the code -
 * `KeyQ`/`q`, `Digit1`/`1`) remains a shortcut and is not held.
 */
function isAltGrChar(event: KeyboardEvent): boolean {
  if (event.key.length !== 1 || event.metaKey) return false;
  if (event.getModifierState('AltGraph')) return true;
  if (!(event.ctrlKey && event.altKey)) return false;

  const sameAsCode = event.code === `Key${event.key.toUpperCase()}` || event.code === `Digit${event.key}`;

  return !sameAsCode;
}

interface QueuedKey {
  readonly init: KeyboardEventInit;
  readonly target: EventTarget | null;
  /** Not a key but a paste, in its place among the keys. */
  readonly paste?: QueuedPaste;
  /** Not a key but the mouse on a cell: carried out when the keys before it have done their work. */
  readonly mouse?: QueuedMouse;
  /** The value typed before a click outside has been saved: the table lets go of its selection, as after any click outside. */
  readonly finish?: true;
}

interface QueuedMouse {
  readonly type: string;
  readonly init: MouseEventInit;
  /** The place the person pressed: the element, and where it stands - its section, row and column. */
  readonly target: Element;
  readonly section: string;
  readonly row: string | null;
  readonly column: string | null;
  /** The pointer inside the cell. */
  readonly dx: number;
  readonly dy: number;
}

interface QueuedPaste {
  readonly text: string;
  readonly run: (text: string) => void;
  /** Nothing is pasted, and the person is told why. */
  readonly refused: (why: PasteRefusal) => void;
}

/** `nowhere` - no next cell, the value just typed is still the selected one; `field` - the open editor takes no text; `closed` - the table is gone. */
export type PasteRefusal = 'nowhere' | 'field' | 'closed';

/** Why something typed was not carried out: a click came before its cell, or its field was not there (`late`). */
export type TypedLost = 'click' | 'late';

/** So many keys wait at most: a key held down on a page that does not draw must not fill the memory. More than anybody types ahead. */
export const MaxQueuedKeys = 500;
/** So much pasted text waits at most, in characters; a single paste is taken whatever its size, as without the queue. */
export const MaxQueuedText = 10_000_000;

/** A key that would change a cell: a character, Delete, Backspace; or a paste. */
const isTyped = ({ init: { key = '' }, paste }: QueuedKey): boolean => paste !== undefined || key.length === 1 || key === 'Delete' || key === 'Backspace';

/** State of the commit hold of the grid container (for deferring copy, AN-39/L8-16, and for the pastes in the queue). */
interface GateState {
  isCommitting(): boolean;
  afterSettled(run: () => void): void;
  /** `false` - nothing is held, the paste goes its ordinary way. */
  enqueue(paste: QueuedPaste): boolean;
  /** Something typed is not in a field yet: closing the page now would lose it. */
  waiting(): boolean;
}

const gates = new WeakMap<HTMLElement, GateState>();

/**
 * T5-03: the grid the user is working with now (last `focuscell`/focus/key in it). After
 * commit, DOM focus sometimes stays on `<body>` (live Chromium: first Enter after
 * load), while RevoGrid still drives the arrows. Only for this grid does an arrow from `<body>` open
 * the "navigation" window - other grids on the page (a lazy document page - up to 91 tables) are
 * not affected.
 */
let activeGrid: HTMLElement | null = null;

/**
 * AN-39/L8-16: Ctrl+V 70-250 ms after Enter (macro, scanner) pasted into the PREVIOUS cell:
 * focus had not moved yet, and the native `paste` is not queued. Here the paste is deferred
 * until the end of the commit window.
 *
 * @returns `true` - `run` is deferred and will execute after the window; `false` - no window,
 * the caller performs the paste itself, immediately.
 */
export function deferWhileCommitting(container: HTMLElement, run: () => void): boolean {
  const gate = gates.get(container);
  if (gate === undefined || !gate.isCommitting()) return false;

  gate.afterSettled(run);

  return true;
}

/** A key pressed now waits for the step of the grid (an arrow, Enter) and is typed into the cell it leads to. */
export const isStepping = (container: HTMLElement): boolean => gates.get(container)?.isCommitting() === true;

/**
 * T5-02 (T4-08 remained): Ctrl+C in the commit window is deferred at the `document` level, not only
 * via the wrapper's React `onCopy`. Live Chromium (Enter, Ctrl+C within 0-30 ms): when the editor is already
 * removed from the DOM, focus is on `<body>`, and `copy` fires on `<body>` - it never reaches the wrapper, and
 * RevoGrid puts nothing into the clipboard (the old content stayed). Here `copy` from `<body>` or from the grid,
 * while the window is open, is cancelled (without `stopImmediatePropagation` the other listeners
 * would record the old content), and `run` executes after the window, when the selection is already new.
 *
 * ⚠ Copying from a foreign field outside the grid (target is not `<body>` and not in the container) is left alone.
 *
 * ⚠ The listener does NOT change queue/window state (it only reads `isCommitting`) and acts only in the 'commit' window
 * (and, since T5-03, in the "navigation" window after an arrow).
 * Known narrow case: Ctrl+C while Enter is still queued and the editor is not open (`holding` =
 * 'open') is not deferred - so as not to disturb the key queue (the `keyCommitGateLive` gate).
 */
export function installCopyDefer(container: HTMLElement, run: () => void): () => void {
  const doc = container.ownerDocument;

  const onCopy = (event: ClipboardEvent): void => {
    const target = event.target;
    const inside = target instanceof Node && container.contains(target);
    const detached = target === doc.body || target === doc.documentElement;
    if (!inside && !detached) return;
    if (!deferWhileCommitting(container, run)) return;

    event.preventDefault();
    event.stopImmediatePropagation();
  };

  doc.addEventListener('copy', onCopy, true);

  return () => doc.removeEventListener('copy', onCopy, true);
}

/**
 * fx-paste-right-after-enter: Ctrl+V while the grid is still busy with the keys before it stands in THEIR queue. ⛔ Before that a paste within ~100 ms
 * after Enter went into the cell just left (the editor was only opening, Enter itself was still waiting) or was lost without a word (it fell on the
 * closing editor of the cell before and counted as a paste into its field).
 *
 * Caught on the document, before the wrapper and before RevoGrid: right after the editor has closed the focus is on `<body>`. Such a paste is taken
 * by the rule of `bodyPaste.ts` only: with a window open or the focus on a button elsewhere it isn't for the grid.
 */
export function installPasteQueue(container: HTMLElement, run: (text: string, data: (type: string) => string) => void, refused: (why: PasteRefusal) => void): () => void {
  const doc = container.ownerDocument;

  const onPaste = (event: ClipboardEvent): void => {
    const target = event.target;
    const inside = target instanceof Node && container.contains(target);
    if (!inside && !acceptsOutsidePaste(container, target)) return;
    const text = event.clipboardData?.getData('text/plain') ?? '';
    if (text.length === 0) return;
    // The clipboard is readable only in this event; what our own copy put beside the text goes along with it.
    const entries = event.clipboardData?.getData(CopiedEntriesType) ?? '';
    const paste = (later: string): void => run(later, (type) => (type === CopiedEntriesType ? entries : type === 'text/plain' ? later : ''));
    if (gates.get(container)?.enqueue({ text, run: paste, refused }) !== true) return;

    event.preventDefault();
    event.stopImmediatePropagation();
  };

  doc.addEventListener('paste', onPaste, true);

  return () => doc.removeEventListener('paste', onPaste, true);
}

/**
 * Installs the key queue on the grid container; returns an unsubscribe function.
 *
 * @param onTypedLost keys (or a paste) that came faster than the grid could step were dropped: a click took the person elsewhere (`click`), or the
 *   field for them did not open in time or takes no text (`late`).
 */
export function installKeyCommitGate(container: HTMLElement, onTypedLost: (why: TypedLost) => void = () => undefined): () => void {
  const doc = container.ownerDocument;
  let holding: 'commit' | 'open' | 'nav' | null = null;
  let timer: ReturnType<typeof setTimeout> | null = null;
  let queue: QueuedKey[] = [];
  let afterSettled: (() => void)[] = [];
  // State of the current window (T5-01): when it opened, whether the cell was actually saved
  // (`celledit`), whether `focuscell` happened, whether RevoGrid started opening the editor
  // (`setedit`) and whether its wrapper has already appeared in the DOM.
  let startedAt = 0;
  let saved = false;
  /** The commit was made by Tab: only there does the grid leave the closing of the field to its step. */
  let byTab = false;
  let focusSeen = false;
  let editRequested = false;
  let editorSeen = false;
  /** The message about what was typed behind the window has been given in this hold. */
  let behindWindowSaid = false;
  // A1-03: how many arrow/Tab transitions are still without `focuscell`.
  let navPending = 0;
  // A1-03: when a character outside the editor started opening the editor (its field, which receives focus first,
  // is "typed-in"). Not tied to the "open" window: the fallback timeout may release it
  // before the `<input>` gets focus.
  let typedOpenAt: number | null = null;
  /**
   * fx-click-right-after-enter: steps of the grid that a click has made pointless and that are still to come. ⛔ The grid waits ~70 ms after
   * Enter (an arrow, Tab) and steps from the cell that has the focus THEN: after a click in between, from the clicked one. The click
   * itself is right (the grid knows its row and column), so only the late step is refused.
   */
  let staleSteps = 0;
  /** The deadline has passed once already (`overdue`). */
  let deadlineSeen = false;
  /** The field was told to close before the waiting click already: a field that stays open does not hold the click for ever. */
  let closedForClick = false;
  /** Something outside was clicked before the field was drawn: what was typed is still to be saved, and the table takes neither the focus nor new keys. */
  const finishing = (): boolean => queue.some((one) => one.finish === true);
  /** The mouse is down on something outside the table: where (screenX + screenY, as the grid counts it). */
  let pressedOutside: number | null = null;
  /**
   * The selection still stands on the value just typed: saved, and no step has come since. ⛔ In the last row or column none ever comes, and any
   * further key (an arrow, Shift) opens a new window that ends without a step too: a paste then replaced what had just been typed.
   */
  let onTyped = false;
  // A1-03: commit by arrow - no focus transition, the window only waits for the editor to close.
  let inPlace = false;
  // A1-03: our own synthetic commit keys must not end up in the queue.
  let passing = false;
  /**
   * A1-03: fields of an editor opened by TYPING a character (like Excel's "enter mode"): an arrow in
   * such a field commits the value and moves on, rather than moving the cursor. An editor opened via Enter/F2/double
   * click (or a field that was clicked with the mouse) - arrows move the cursor as before.
   */
  const typedEditors = new WeakSet<EventTarget>();

  gates.set(container, {
    /*
     * ⛔ T5-03: Ctrl+V/Ctrl+C 0-50 ms after an arrow (↓/↑ outside the editor) read the OLD
     * selection - focus moves only after ~70 ms (`keyChangeSelection`), so the paste landed
     * in the previous cell, and the previous one went to the clipboard. The "navigation" window (A1-03) defers them the same
     * way as the commit window. The 'open' window does not: there the selection is already in place.
     */
    isCommitting: () => holding === 'commit' || holding === 'nav',
    afterSettled: (run) => {
      afterSettled.push(run);
    },
    waiting: () => typedWaits() || queue.some((one) => one.paste !== undefined),
    enqueue: (paste) => {
      if (holding === null) return false;
      if (queueFull(paste.text.length)) return true;
      queue.push({ init: {}, target: null, paste });

      return true;
    },
  });

  const overlay = (): Element | null => container.querySelector('revogr-overlay-selection');
  const editorClosed = (): boolean => container.querySelector(EditWrapper) === null;

  /**
   * Whether the grid is still to draw what it has decided: a field for the cell it edits, or its removal. ⛔ It draws on a frame of the page, and
   * on a loaded machine or in a page that is not on the screen the frame comes after seconds: a limit in milliseconds let the keys go to a grid that
   * was editing without a field yet, and it ignores characters then (Enter, 20: the 20 was gone). `null` - this grid does not tell.
   */
  const drawingLate = (): 'field' | 'removal' | null => {
    let known = false;
    let editing = false;
    for (const one of container.querySelectorAll('revogr-overlay-selection')) {
      const store = (one as Element & { readonly selectionStore?: { readonly get: (key: 'edit') => unknown } }).selectionStore;
      if (store === undefined) continue;
      known = true;
      editing ||= (store.get('edit') ?? null) !== null;
    }
    if (!known || editing !== editorClosed()) return null;

    return editing ? 'field' : 'removal';
  };

  /** Frames since the window opened: that many of them without a change, and it is not a late frame any more. */
  let frames = 0;
  let frame: number | null = null;
  const countFrame = (): void => {
    frames += 1;
    frame = holding === null ? null : requestAnimationFrame(countFrame);
  };

  const resolveTarget = (queued: QueuedKey): EventTarget => {
    const active = document.activeElement;
    if (active instanceof HTMLInputElement && inEditor(active) && container.contains(active)) return active;

    // ⛔ integ-fx-grid-freshness AC-4 (tester A-15, CI b51): the fallback timeout released the "open" window, but the editor field
    // still had no focus - Enter went to the grid, which ignores it in edit mode, and the editor stayed open. The key for the
    // editor - into its field.
    const editorInput = container.querySelector(`${EditWrapper} input`);
    if (editorInput instanceof HTMLInputElement) return editorInput;

    const original = queued.target;
    if (original instanceof Node && original.isConnected && container.contains(original)) return original;

    return overlay() ?? container;
  };

  /** Text into the field of the open editor, as the browser would put it: at the cursor, in one line. `false` - this editor takes none. */
  const insert = (field: HTMLInputElement, text: string): boolean => {
    if (!TextLike.has(field.type)) return false;
    // AN-39/L8-04: `setRangeText` for date/number/... throws InvalidStateError - the rest of the
    // queue "hung" and was replayed into a different cell. Hence only text types and try.
    try {
      field.setRangeText(text, field.selectionStart ?? field.value.length, field.selectionEnd ?? field.value.length, 'end');
      field.dispatchEvent(new Event('input', { bubbles: true }));

      return true;
    } catch {
      return false; // a field without the selection API: nothing is entered, the queue goes on
    }
  };

  const replayPaste = ({ text, run, refused }: QueuedPaste): void => {
    const field = container.querySelector(`${EditWrapper} input`);
    if (field instanceof HTMLInputElement) {
      if (!insert(field, text.replace(/[\r\n]+$/, '').replace(/[\r\n]+/g, ' '))) refused('field');
    } else if (onTyped) refused('nowhere');
    else run(text);
  };

  const replay = (queued: QueuedKey): void => {
    const target = resolveTarget(queued);
    const event = new KeyboardEvent('keydown', { ...queued.init, bubbles: true, cancelable: true });
    target.dispatchEvent(event);

    // ⚠ A synthetic keydown does not enter a character into `<input>` - we append it ourselves,
    // only if nobody cancelled the event and the editor already has focus.
    if (
      !event.defaultPrevented &&
      target instanceof HTMLInputElement &&
      inEditor(target) &&
      isPrintable(event)
    ) {
      if (!insert(target, event.key)) onTypedLost('late');
    }
  };

  /** The first character is with the grid already, not in the queue, until its field is there. */
  const typedWaits = (): boolean =>
    queue.some((one) => one.paste === undefined && isTyped(one)) || (holding === 'open' && editRequested && typedOpenAt !== null && editorClosed());

  /** The queue takes no more; said once, until it has been worked off. */
  let fullSaid = false;
  const queueFull = (more = 0): boolean => {
    const text = queue.reduce((sum, one) => sum + (one.paste?.text.length ?? 0), 0);
    if (queue.length < MaxQueuedKeys && (text === 0 || text + more <= MaxQueuedText)) return false;
    if (!fullSaid) onTypedLost('late');
    fullSaid = true;

    return true;
  };

  const mouseWaits = (): boolean => queue.some((one) => one.mouse !== undefined);

  /** The section of the grid a cell stands in (pinned or not, the total row), as a selector. */
  const sectionOf = (cell: Element | null): string => {
    const section = cell?.closest('revogr-data');

    return `revogr-data${['type', 'col-type'].map((name) => (section?.hasAttribute(name) === true ? `[${name}="${String(section.getAttribute(name))}"]` : '')).join('')}`;
  };

  const enqueueMouse = (event: MouseEvent): void => {
    const target = event.target instanceof Element ? event.target : doc.documentElement;
    // A release somewhere else is the business of that place as well.
    if (container.contains(target)) {
      event.preventDefault();
      event.stopImmediatePropagation();
    }
    const cell = target.closest('.rgCell');
    const box = (cell ?? target).getBoundingClientRect();
    queue.push({
      init: {},
      target: null,
      mouse: {
        type: event.type,
        init: { screenX: event.screenX, screenY: event.screenY, button: event.button, buttons: event.buttons, detail: event.detail, shiftKey: event.shiftKey, ctrlKey: event.ctrlKey, altKey: event.altKey, metaKey: event.metaKey },
        target: cell ?? target,
        section: sectionOf(cell),
        row: cell?.getAttribute('data-rgrow') ?? null,
        column: cell?.getAttribute('data-rgcol') ?? null,
        dx: event.clientX - box.left,
        dy: event.clientY - box.top,
      },
    });
  };

  /** The click on the very cell the person pressed: the step before it may have scrolled the table, and the grid uses its elements again for other rows. */
  const replayMouse = ({ type, init, target, section, row, column, dx, dy }: QueuedMouse): void => {
    const same = target.isConnected && target.getAttribute('data-rgrow') === row && target.getAttribute('data-rgcol') === column;
    // ⛔ From the container: the grid may have built the whole section anew, and the old one is no longer on the page.
    const cell = same ? target : container.querySelector(`${section} .rgCell[data-rgrow="${String(row)}"][data-rgcol="${String(column)}"]`);
    if (cell === null) {
      // The cell has gone (scrolled away): what was typed after the click has no place.
      if (queue.some(isTyped)) onTypedLost('late');
      queue = [];
      return;
    }
    const box = cell.getBoundingClientRect();
    passing = true;
    try {
      cell.dispatchEvent(new MouseEvent(type, { ...init, bubbles: true, cancelable: true, composed: true, clientX: box.left + dx, clientY: box.top + dy }));
    } finally {
      passing = false;
    }
  };

  /** An editor was asked for and none has come. */
  const openedNothing = (): boolean => holding === 'open' && editRequested && !editorSeen && editorClosed();

  /** The split of a shared month comes instead of the field. */
  const windowComes = (): boolean => openedNothing() && cellSplitRequest() !== null;

  /** What was typed is not for the cell behind the window; the person hears about a lost character. */
  const dropBehindWindow = (): void => {
    if (queue.length === 0) return;
    if (typedWaits() && !behindWindowSaid) {
      behindWindowSaid = true;
      onTypedLost('late');
    }
    queue = [];
  };

  const release = (): void => {
    if (timer !== null) clearTimeout(timer);
    timer = null;
    // A window of the page has opened instead of the field (the split of a shared month): these keys are not for the cell behind it.
    // ⛔ F86: asked for is enough. Its part of the page may load for longer than the keys wait, and an arrow and a digit then wrote into the next cell.
    if (windowComes() || (openedNothing() && doc.querySelector(ModalSelector) !== null)) dropBehindWindow();
    holding = null;
    staleSteps = 0;
    if (drawingLate() === 'field') {
      // The page draws, and this field never came: the keys for it have no place.
      if (typedWaits() || queue.some(isTyped)) onTypedLost('late');
      queue = [];
    }

    // Replay may open the window again (Enter in the editor) - then the rest stays in the queue.
    fullSaid = false;
    const stuck = frames >= MaxHoldFrames;
    while (queue.length > 0 && holding === null) {
      // The key before (Esc) has closed a field that is still on the page: the next one must not go into it.
      if (!stuck && drawingLate() !== null) {
        hold('open');
        break;
      }
      const next = queue.shift();
      if (next === undefined) continue;
      if (next.finish === true) {
        // As above: a list without that entry stays open, and the grid drops its text now.
        if (!editorClosed()) onTypedLost('late');
        // A cell was clicked since: the selection is its own.
        if (queue.length > 0) continue;
        void container.querySelector<Element & { clearFocus?: () => Promise<void> }>('revo-grid')?.clearFocus?.();
        continue;
      }
      if (next.mouse !== undefined) {
        // ⛔ What was typed for the first cell belongs to it, whole: the field is closed as by Enter, and only then is the click carried out. Before,
        // the grid closed the field at the click with what had reached it by then: 75 was saved as 7.
        if (!closedForClick && !editorClosed()) {
          closedForClick = true;
          queue.unshift(next);
          replay({ init: { key: 'Enter', code: 'Enter' }, target: null });
          continue;
        }
        closedForClick = false;
        // Still open after Enter: a list without that entry. The grid drops such a text at the click, and the person hears about it.
        if (!editorClosed()) onTypedLost('click');
        replayMouse(next.mouse);
        continue;
      }
      if (next.paste !== undefined) {
        replayPaste(next.paste);
        continue;
      }
      replay(next);
    }

    // The window is truly closed (the queue did not open a new one) - a deferred copy takes the already new cell.
    if (holding === null && afterSettled.length > 0) {
      const due = afterSettled;
      afterSettled = [];
      for (const run of due) run();
    }
  };

  /*
   * ⛔ T5-01 (pass 5, 50–80 ms, ≈4 %; reproduced on `/_key-commit-gate/document`
   * under CPU ×4 - 3 of 200): the fallback timeout released the window while the RevoGrid
   * transition was STILL IN PROGRESS. In `DocumentGrid`, after commit the re-render (React state
   * of the edit, formula bar) drags the transition out to 250 ms: log - `celledit` R1 2659,
   * `focuscell` 2835, old `<input>` focused again 3124, replayed Enter
   * 3153 into IT - a second commit of R1 and a jump to R3 (R1=1, R2 empty, R3=2).
   * Second kind: the "open" window was released while the old editor was still in the DOM,
   * so the Enter that opens R2 did not set a new window, and the character after it
   * fell into the grid in edit mode - silently lost (1, empty, 3).
   *
   * Now the fallback timeout releases the window only when the transition has truly
   * ended: for commit - the saved editor is removed from the DOM; for open -
   * the editor does not open or is already closed. Otherwise the window stays held,
   * up to the `MaxHoldMs` ceiling.
   */
  /**
   * The fallback deadline, and one round after it. ⛔ On a page that was blocked for longer our timer runs first and sees the time gone,
   * while the grid's step (its timer was set earlier, but comes due later than our poll) still waits its turn: the keys were let go into
   * the old cell (CPU x4: ArrowDown, 2, 0 gave «2» in R1 and «0» in R2, 1 of 30).
   */
  const overdue = (elapsed: number): boolean => {
    if (elapsed < CommitSettleMs) return false;
    if (deadlineSeen) return true;
    deadlineSeen = true;

    return false;
  };

  /** Closes the field of a value that is saved already: Escape rolls nothing back then. */
  const closeSaved = (): void => {
    passing = true;
    try {
      container.querySelector(`${EditWrapper} input`)?.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', code: 'Escape', bubbles: true, cancelable: true }));
    } finally {
      passing = false;
    }
  };

  const settled = (): boolean => {
    const elapsed = Date.now() - startedAt;
    if (drawingLate() !== null && frames < MaxHoldFrames) return false;
    // F255: the page still asks whether this month is shared. The time for the field or the window begins with the answer.
    if (holding === 'open' && editRequested && splitAskedIn(container)) {
      startedAt = Date.now();
      frames = 0;

      return false;
    }
    // F255: the window has been asked for. The keys typed until now are dropped at once: it may be closed again before they are let go.
    if (windowComes()) {
      dropBehindWindow();
      if (doc.querySelector(ModalSelector) === null && elapsed < MaxWindowLoadMs) return false;
    }

    // Until the stale step has come, no key: the grid closes any open editor when its step is refused. It may never come (another section
    // of the grid took the focus).
    if (staleSteps > 0) {
      if (!overdue(elapsed)) return false;
      staleSteps = 0;
    }
    if (elapsed >= MaxHoldMs) return overdue(elapsed);

    // ⛔ `focuscell` arrives earlier than DOM focus returns to the grid (live CPU ×4 log:
    // focuscell 52074, `<body>` still active, focusin 52097): a character on `<body>` in this gap
    // bypassed the queue - the editor opened not "typed-in" ("204" instead of "20" and "4").
    if (holding === 'nav') return (navPending <= 0 && container.contains(doc.activeElement)) || overdue(elapsed);

    if (holding === 'commit') {
      if (inPlace) return editorClosed();

      // Enter did not save the cell (list without a variant, editor stayed open) - as before.
      if (!saved) return (focusSeen && editorClosed()) || overdue(elapsed);

      // ⛔ T4-01: `focuscell` arrives EARLIER than RevoGrid removes the old
      // editor (log at 50 ms interval: focuscell 1543 → focusin DIV 1545).
      // An Enter replayed at that moment hit the still-live `<input>` of the previous
      // cell. So the window closes only when the editor is no longer in the DOM.
      if (editorClosed()) return focusSeen || overdue(elapsed);
      // ⛔ Tab in the last column: the value is saved, no step comes, and the grid leaves the field open. What went into it then (a paste, a
      // character) was thrown away when it closed at last.
      if (byTab && !focusSeen && overdue(elapsed)) closeSaved();

      return false;
    }

    if (!editorClosed()) editorSeen = true;
    if (elapsed < OpenSettleMs) return false;

    // The editor is opening (`setedit` happened) but the `<input>` has no focus yet - waiting.
    return !(editRequested && (!editorSeen || !editorClosed()));
  };

  const tick = (): void => {
    timer = null;
    if (holding === null) return;

    if (settled()) release();
    else timer = setTimeout(tick, PollMs);
  };

  const hold = (kind: 'commit' | 'open' | 'nav'): void => {
    holding = kind;
    navPending = kind === 'nav' ? 1 : 0;
    inPlace = false;
    startedAt = Date.now();
    saved = false;
    focusSeen = false;
    editRequested = false;
    editorSeen = false;
    behindWindowSaid = false;
    deadlineSeen = false;
    frames = 0;
    frame ??= requestAnimationFrame(countFrame);
    if (timer !== null) clearTimeout(timer);
    timer = setTimeout(tick, PollMs);
  };

  const onKeyDown = (event: KeyboardEvent): void => {
    if (event.isComposing || passing) return;

    // ⚠ The listener is on `document`: for the duration of the transition the editor has already lost focus
    // (`blur` on commit) and the new one does not exist yet - the key goes to `<body>` and would not
    // reach the container at all, i.e. it would be silently lost.
    const target = event.target;
    const key = isEnterKeyEvent(event) ? 'Enter' : event.key;
    const inside = target instanceof Node && container.contains(target);
    if (finishing() && !inside) return;
    const detached = target === doc.body || target === doc.documentElement;
    if (inside) activeGrid = container;

    /*
     * ⛔ T5-03: an arrow from `<body>` (focus did not return to the grid after commit) - RevoGrid
     * moves the same way after ~70 ms, but there was no window: Ctrl+C at 0 ms copied the OLD cell
     * (live Chromium, 1 of 8). Only for the active grid and only an arrow without modifiers.
     */
    if (
      !inside &&
      detached &&
      holding === null &&
      activeGrid === container &&
      // ⛔ N3-12: a hidden (`display: none`) grid stayed "active" and deferred paste/copy.
      isContainerRendered(container) &&
      ArrowKeys.has(key) &&
      !(event.shiftKey || event.ctrlKey || event.metaKey || event.altKey)
    ) {
      hold('nav');

      return;
    }

    /*
     * ⛔ integ-fx-grid-freshness AC-4 (tester A-15: Enter → input → Esc → input → Enter - the editor stayed open and blocked
     * clicks): Esc removes the editor field together with focus - DOM focus then goes to `<body>`. RevoGrid still opens
     * the editor on a character from `<body>` (listener on the document), but there was no "open" window: the Enter after it arrived before the field got focus, and
     * the grid in edit mode ignored it. For the active grid, a character/Enter from `<body>` is treated as from inside.
     */
    /*
     * fx-enter-type-lost: the grid keeps the browser's focus on the cell element itself. When that row is drawn anew (a filtered or sorted table, new
     * data) the element goes and the focus falls to `<body>`. Arrows and characters still work, RevoGrid listens on the document; undo, redo and
     * save are ours, listened to on the table, and did nothing. The focus goes back and the key with it.
     */
    if (detached && activeGrid === container && (event.ctrlKey || event.metaKey) && gridShortcut(event) !== null && isContainerRendered(container) && doc.querySelector(ModalSelector) === null) {
      event.preventDefault();
      event.stopImmediatePropagation();
      const grid = container.querySelector<HTMLElement>('revo-grid') ?? container;
      grid.focus({ preventScroll: true });
      grid.dispatchEvent(new KeyboardEvent('keydown', { key: event.key, code: event.code, ctrlKey: event.ctrlKey, metaKey: event.metaKey, shiftKey: event.shiftKey, altKey: event.altKey, bubbles: true, cancelable: true }));

      return;
    }

    const openFromBody =
      !inside &&
      detached &&
      holding === null &&
      activeGrid === container &&
      isContainerRendered(container) &&
      !(event.ctrlKey || event.metaKey || event.altKey) &&
      (key === 'Enter' || isPrintable(event)) &&
      editorClosed();
    if (!inside && !openFromBody && !(holding !== null && detached)) return;

    // ⛔ Modifier combinations (Ctrl/Meta/Alt+key: C, V, Z, S, ...) are not
    // held AT ALL. Native `copy`/`paste` is produced by the default action of the
    // keydown ITSELF: `preventDefault` on a held key
    // silently swallowed Ctrl+C (proven by a live run: without the queue `copy` is present,
    // with the queue 5 ms after Enter - it is not), and synthetic replay does not
    // bring it back. They do not print a character, so they do not change input order.
    // Exception - AltGr character (T4-07): it is printed, so it is queued.
    const altGr = isAltGrChar(event);
    if (!altGr && (event.ctrlKey || event.metaKey || event.altKey)) return;
    // Shift+Insert is Ctrl+V by another name: held here, the browser never made a paste of it. Shift alone does nothing in the grid.
    if (key === 'Insert' || key === 'Shift') return;

    /*
     * A1-03: another arrow in the navigation window when the queue is empty passes through immediately (RevoGrid
     * counts the new step from focus AFTER the pause, so steps are not lost) and extends the window: otherwise
     * a held arrow (auto-repeat) would lag behind the keyboard by seconds.
     */
    if (holding === 'nav' && staleSteps === 0 && queue.length === 0 && NavKeys.has(key) && !inEditor(target)) {
      navPending += 1;
      startedAt = Date.now();
      deadlineSeen = false;

      return;
    }

    // Esc or Enter has just closed a field, and it is still on the page: keys wait for the drawing.
    if (holding === null && drawingLate() !== null) hold('open');

    if (holding !== null) {
      event.preventDefault();
      event.stopImmediatePropagation();
      if (queueFull()) return;
      queue.push({
        init: {
          key,
          code: event.code,
          shiftKey: event.shiftKey,
          // AltGr has already been "used" to compose the character: on replay
          // we strip the modifiers so that RevoGrid (isCopy/isPaste...) does not take the
          // character for a shortcut.
          ctrlKey: altGr ? false : event.ctrlKey,
          altKey: altGr ? false : event.altKey,
          metaKey: event.metaKey,
        },
        target: event.target,
      });

      return;
    }

    if (inEditor(event.target)) {
      if (ArrowKeys.has(key) && !event.shiftKey && typedEditors.has(event.target as EventTarget)) {
        commitAndMove(event, key);

        return;
      }

      if (key === 'Enter' || key === 'Tab') hold('commit');
      byTab = key === 'Tab';
      if (key === 'F2') typedEditors.delete(event.target as EventTarget);

      return;
    }

    // Any other key outside the editor (F2, Enter, arrow) - the editor is no longer "typed-in".
    typedOpenAt = null;

    /*
     * ⛔ A1-03: an arrow/Tab outside the editor moves focus only after ~70 ms (on a slow
     * machine - longer). A digit typed earlier opened the editor on the OLD cell: live
     * Chromium, `ArrowDown, 2, 0, Enter` with a pause of 0/20/50 ms - 5/5, 5/5, 3/5 failures ("20" in R1
     * or "2" in R1 and "0" in R2). So after it - a "navigation" window until `focuscell`.
     * Shift+arrow only extends the range (focus stays) - no window needed.
     */
    if (NavKeys.has(key) && (key === 'Tab' || !event.shiftKey)) {
      hold('nav');

      return;
    }

    // The editor is not open yet: Enter or a character will open it, and focus
    // on `<input>` it will not get immediately.
    if (container.querySelector(EditWrapper) === null && (key === 'Enter' || isPrintable(event))) {
      hold('open');
      if (key !== 'Enter') typedOpenAt = Date.now();
    }
  };

  /*
   * ⛔ A1-03 (A1 acceptance, ecr-msi build): "7", arrow down, "20" gave "720" in one
   * cell with ANY pause (live Chromium, 0/100/300/1000 ms - 8 of 8): the standard
   * RevoGrid editor in edit mode gives arrows to the `<input>` cursor, not to the grid. For an
   * Excel user this is "enter mode": an arrow commits what was typed and moves on.
   *
   * Commit - by the same path as Tab in the editor (`TextEditor` saves with
   * `preventFocus`), but WITHOUT the Tab key code, so RevoGrid does not move anywhere; the arrow itself
   * is queued and replayed on the grid after the editor closes - like regular navigation.
   */
  const commitAndMove = (event: KeyboardEvent, key: string): void => {
    const input = event.target as HTMLElement;
    event.preventDefault();
    event.stopImmediatePropagation();
    typedEditors.delete(input);

    hold('commit');
    inPlace = true;
    // ⚠ Tab without a code: `TextEditor` saves (`preventFocus`), but the editor stays open -
    // focus did not move. Escape closes it (`cancelChanges` after saving rolls
    // nothing back: `preventSaveOnClose` is already set). Both keys bypass the queue.
    passing = true;
    try {
      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Tab', bubbles: true, cancelable: true }));
      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', code: 'Escape', bubbles: true, cancelable: true }));
    } finally {
      passing = false;
    }
    // ⛔ At the START of the queue: the arrow could itself have come from the queue (typing without pauses, editor still without
    // focus), and the keys after it are already there - at the end they would overtake the transition.
    queue.unshift({ init: { key, code: event.code }, target: overlay() });
  };

  const onFocusCell = (): void => {
    activeGrid = container;
    onTyped = false;

    if (holding === 'nav') {
      navPending -= 1;
      if (timer !== null) clearTimeout(timer);
      /*
       * ⛔ T5-03: do not release SYNCHRONOUSLY in this listener. It sits before the `DocumentGrid`
       * selection listener (`trackSelection`), so a deferred paste/copy
       * ran BEFORE the anchor was updated and read the old cell (live Chromium, ↓ and Ctrl+V within
       * 0–40 ms: "42" in R1, 7 of 12). The next macrotask - after all `focuscell` listeners.
       */
      timer = setTimeout(tick, 0);

      return;
    }

    if (holding !== 'commit') return;

    focusSeen = true;
    if (timer !== null) clearTimeout(timer);
    // ⛔ As above: a paste or copy reads the selection, and that is noted by a listener after this one.
    if (afterSettled.length > 0 || queue.some((one) => one.paste !== undefined)) timer = setTimeout(tick, 0);
    else tick();
  };

  // RevoGrid signals (the `revogr-edit`/`revogr-overlay-selection` events bubble up to the container).
  const onCellEdit = (): void => {
    if (holding === 'commit') {
      saved = true;
      onTyped = true;
    }
  };

  /**
   * ⛔ F65: a double click opens an editor too, and there was no window for it: what was typed between the drawing of the field and its
   * focus went to the grid, which ignores it, and the Enter after it saved the old text again.
   * The wait for a shared month (`useEditAfterMarks`, up to 2 s) is inside this window, and its time begins after it (F255).
   */
  const onSetEdit = (): void => {
    if (holding === null) hold('open');
    if (holding === 'open') editRequested = true;
  };

  const onFocusIn = (event: FocusEvent): void => {
    activeGrid = container;
    const target = event.target;
    // The person is in another field already: the value is finished without taking the focus from there.
    const giveBack = finishing() && event.relatedTarget instanceof HTMLElement && !container.contains(event.relatedTarget) ? event.relatedTarget : null;
    if (giveBack !== null) activeGrid = null;
    if (!inEditor(target)) {
      giveBack?.focus();
      return;
    }

    // Only the standard text editor (`<input>` directly in the wrapper): custom editors
    // (list, date, units) have their own arrows.
    const typed = typedOpenAt !== null && (holding === 'open' || Date.now() - typedOpenAt < MaxHoldMs);
    typedOpenAt = null;
    if (typed && target instanceof HTMLInputElement && target.parentElement?.matches(EditWrapper) === true) {
      typedEditors.add(target);
    }

    if (holding === 'open') release();
    giveBack?.focus();
  };

  /** The grid's late step after a click: refused. A step carries `next` (its direction), the focus of a click does not. */
  const onStep = (event: Event): void => {
    if (staleSteps === 0) return;
    if (event.type === 'applyfocus' && (event as CustomEvent<{ next?: unknown }>).detail.next === undefined) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    staleSteps -= 1;
  };

  /**
   * A click on a cell while the grid is still stepping: the click goes on by itself, what belonged to the cell before it does not.
   * `true` - something the person did was dropped.
   */
  const clickAhead = (): boolean => {
    // ⛔ A paste or copy waiting for the step was meant for the cell below; after the click it would overwrite the clicked one.
    const waited = afterSettled.length > 0;
    afterSettled = [];
    // Only steps can be waiting here: with something typed among them the click waits as well (`onPointerDown`).
    queue = [];
    deadlineSeen = false;
    // The larger one: a second click must not forget the step the first one is still waiting for.
    staleSteps = Math.max(staleSteps, holding === 'open' ? 0 : holding === 'nav' ? navPending : focusSeen || inPlace ? 0 : 1);

    return waited;
  };

  // A mouse click in the field - Excel's "edit mode": arrows move the cursor again.
  const onPointerDown = (event: Event): void => {
    const onCell = event.target instanceof Element && !inEditor(event.target) && event.target.closest('.rgCell') !== null;
    // Something was typed and its field is only just opening (or a click already waits for that): the click waits its turn.
    // ⛔ Also while the cell before is still being left. A series «click, value, arrow» on a page that draws late lost every value but the first and
    // the last: each was typed while the grid was leaving the cell before it, and the next click dropped it with a message that is gone in seconds.
    if (onCell && !passing && holding !== null && (mouseWaits() || queue.some(isTyped) || (holding === 'open' && (queue.length > 0 || typedOpenAt !== null)))) {
      // A copy asked for before the click runs after the whole queue: by then it would take the clicked cell.
      if (afterSettled.length > 0) onTypedLost('click');
      afterSettled = [];
      enqueueMouse(event as MouseEvent);
      return;
    }
    if (!onCell && !inEditor(event.target)) fillField();
    if (onCell && holding !== null && clickAhead()) onTypedLost('click');
    if (onCell) onTyped = false;
    typedOpenAt = null;
    if (event.target !== null) typedEditors.delete(event.target);
  };

  /** The rest of a click that waits: its release, its second half. */
  const onMouseRest = (event: Event): void => {
    if (passing) return;
    if (mouseWaits()) enqueueMouse(event as MouseEvent);
    else if (pressedOutside !== null && event.type === 'mouseup') endOutside(event as MouseEvent);
  };

  /** A click on no cell (a header, a button, a tab, another document) does not wait: the field gets the rest of what was typed first, whatever closes it then. */
  const fillField = (): void => {
    if (!passing && holding === 'open' && queue.length > 0 && !editorClosed()) release();
  };

  /** Something outside the table is pressed; the edit goes on until the release (`endOutside`). */
  const leaveTable = (event: MouseEvent): void => {
    // ⛔ A click that still waits is older than this one: carried out later, it would take the selection and the next keys back.
    const first = queue.findIndex((one) => one.mouse !== undefined);
    if (first >= 0 && queue.splice(first).some(isTyped)) onTypedLost('click');
    closedForClick = false;
    pressedOutside = event.screenX + event.screenY;
    fillField();
  };

  /** ⛔ The grid ends the edit at the RELEASE outside and saves what the field holds then: it must be the whole value. Runs before the grid. */
  const endOutside = (event: MouseEvent): void => {
    // Moved further than this it is a drag for the grid (`mouseupHandle`): the edit goes on, and so do the keys.
    const dragged = Math.abs((pressedOutside ?? 0) - event.screenX - event.screenY) > 10;
    pressedOutside = null;
    if (dragged) return;
    if (finishing()) {
      // A second click outside: the first one has arranged everything. Another Enter would open the next cell.
      event.preventDefault();
      return;
    }
    if (holding === 'open' && editRequested && !editorSeen && editorClosed() && (typedOpenAt !== null || queue.some(isTyped))) {
      // ⛔ The field is not drawn yet. Ended here, the edit would lose what was typed, or save its first character (51336163607: 75 became 7).
      // The grid is asked to leave it (`mouseupHandle` heeds that), and the queue closes the field itself once the value is in it.
      event.preventDefault();
      queue.push({ init: { key: 'Enter', code: 'Enter' }, target: null }, { init: {}, target: null, finish: true });
    } else fillField();
  };

  // Focus or click OUTSIDE the grid (not `<body>`) - the grid is no longer active.
  const onOutside = (event: Event): void => {
    const target = event.target;
    if (event.type === 'mousedown' && !(target instanceof Node && container.contains(target))) leaveTable(event as MouseEvent);
    if (activeGrid !== container || target === doc.body || target === doc.documentElement) return;
    if (!(target instanceof Node && container.contains(target))) activeGrid = null;
  };

  doc.addEventListener('keydown', onKeyDown, true);
  doc.addEventListener('focusin', onOutside, true);
  doc.addEventListener('mousedown', onOutside, true);
  container.addEventListener('applyfocus', onStep, true);
  container.addEventListener('beforenextvpfocus', onStep, true);
  container.addEventListener('focuscell', onFocusCell);
  container.addEventListener('focusin', onFocusIn);
  container.addEventListener('celledit', onCellEdit);
  container.addEventListener('setedit', onSetEdit);
  container.addEventListener('mousedown', onPointerDown, true);
  doc.addEventListener('mouseup', onMouseRest, true);
  container.addEventListener('dblclick', onMouseRest, true);

  return () => {
    doc.removeEventListener('keydown', onKeyDown, true);
    doc.removeEventListener('focusin', onOutside, true);
    doc.removeEventListener('mousedown', onOutside, true);
    if (activeGrid === container) activeGrid = null;
    container.removeEventListener('applyfocus', onStep, true);
    container.removeEventListener('beforenextvpfocus', onStep, true);
    container.removeEventListener('focuscell', onFocusCell);
    container.removeEventListener('focusin', onFocusIn);
    container.removeEventListener('celledit', onCellEdit);
    container.removeEventListener('setedit', onSetEdit);
    container.removeEventListener('mousedown', onPointerDown, true);
    doc.removeEventListener('mouseup', onMouseRest, true);
    container.removeEventListener('dblclick', onMouseRest, true);
    if (timer !== null) clearTimeout(timer);
    if (frame !== null) cancelAnimationFrame(frame);
    for (const waiting of queue) waiting.paste?.refused('closed');
    if (typedWaits()) onTypedLost('late');
    queue = [];
    afterSettled = [];
    holding = null;
    if (gates.get(container) !== undefined) gates.delete(container);
  };
}

/** Something typed in this table still waits for its field (`beforeunload` asks then, as for an open field). */
export function hasWaitingKeys(container: HTMLElement): boolean {
  return gates.get(container)?.waiting() ?? false;
}
