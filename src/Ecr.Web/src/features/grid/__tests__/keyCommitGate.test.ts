import { renderHook } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { installBodyPasteRedirect } from '../bodyPaste';
import { deferWhileCommitting, hasWaitingKeys, MaxQueuedKeys, MaxQueuedText, installCopyDefer, installKeyCommitGate, installPasteQueue } from '../keyCommitGate';
import { closeCellSplit, requestCellSplit } from '@/features/permits/history/splitRequest';
import { useEditAfterMarks } from '@/features/permits/history/useEditAfterMarks';

/**
 * T3-01 (P2): a fast sequence `Enter, 1, Enter, Enter, 2, Enter` with no pauses
 * merged the values and wrote them into the wrong cell.
 *
 * ⚠ The real RevoGrid does not mount in jsdom (see `keyboardCompat.test.ts`),
 * so this is a MODEL of its TIMING behaviour, measured in Chromium:
 * (`@revolist/revogrid` 4.11, `revogr-overlay-selection` + `keyboard.service`):
 *  - Enter in the editor saves the value and closes the editor (blur) immediately;
 *  - focus moves to the next row after ~70 ms (`timeout(RESIZE_INTERVAL + 30)`),
 *    after which `focuscell` fires;
 *  - Enter/a character OUTSIDE the editor opens the editor on the current cell, with its
 *    value; the `<input>` gets focus only on the next tick (`await timeout()`).
 * The model itself was confirmed by a live browser run: without the queue values
 * are lost or land in the wrong cell, with the queue each goes to its own.
 */
const FocusMoveMs = 70;

interface Grid {
  container: HTMLElement;
  values: string[];
  press: (key: string) => void;
  /** A double click: the editor opens on the value of the cell, by no key. */
  doubleClick: () => void;
  dispose: () => void;
}

/**
 * T5-01: slow transition - this is how RevoGrid behaves in `DocumentGrid` under
 * load (live log at CPU x4: `celledit` -> `focuscell` 176 ms,
 * old editor still in the DOM ~450 ms; `setedit` -> focus on `<input>` ~150 ms).
 */
interface SlowTransition {
  /** Focus-move delay after Enter in the editor, ms (instead of `FocusMoveMs`). */
  readonly focusMoveMs?: number;
  /** How many ms after opening the `<input>` gets focus. */
  readonly openFocusMs?: number;
  /** A1-03: DOM focus returns to the grid this many ms AFTER `focuscell` (`<body>` in between). */
  readonly domFocusLagMs?: number;
  /** A1-03: focus of the FIRST opened editor - later than the window ceiling (hung machine). */
  readonly firstOpenFocusMs?: number;
  /** Like the real RevoGrid: `celledit` on save and `setedit` on open. */
  readonly revoEvents?: boolean;
}

function mountGrid(
  rows: number,
  startRow: number,
  withGate: boolean,
  lingeringEditor = false,
  slow: SlowTransition = {},
): Grid {
  const focusMoveMs = slow.focusMoveMs ?? FocusMoveMs;
  const container = document.createElement('div');
  const overlay = document.createElement('revogr-overlay-selection');
  const holder = document.createElement('div');
  holder.tabIndex = 0;
  overlay.appendChild(holder);
  container.appendChild(overlay);
  document.body.appendChild(container);

  const values = Array.from({ length: rows }, () => '');
  let row = startRow;
  let editor: HTMLInputElement | null = null;
  let opens = 0;

  const open = (initial: string): void => {
    const wrapper = document.createElement('div');
    wrapper.className = 'edit-input-wrapper';
    const input = document.createElement('input');
    input.value = initial;
    wrapper.appendChild(input);
    overlay.appendChild(wrapper);
    editor = input;
    if (slow.revoEvents === true) container.dispatchEvent(new CustomEvent('setedit', { bubbles: true }));
    opens += 1;
    const focusMs = opens === 1 && slow.firstOpenFocusMs !== undefined ? slow.firstOpenFocusMs : slow.openFocusMs ?? 0;
    setTimeout(() => input.focus(), focusMs);
  };

  /** Grid focus move (`keyChangeSelection`): only after a pause, with `focuscell`. */
  const moveFocus = (delta: number): void => {
    setTimeout(() => {
      row = Math.min(Math.max(row + delta, 0), rows - 1);
      if (slow.domFocusLagMs === undefined) {
        holder.focus();
        container.dispatchEvent(new CustomEvent('focuscell', { bubbles: true }));
        return;
      }
      holder.blur();
      container.dispatchEvent(new CustomEvent('focuscell', { bubbles: true }));
      setTimeout(() => holder.focus(), slow.domFocusLagMs);
    }, focusMoveMs);
  };

  overlay.addEventListener('keydown', (event) => {
    if (editor !== null) {
      // A1-03: Tab in `TextEditor` saves with `preventFocus`; without the Tab code RevoGrid goes nowhere
      // and the editor STAYS open (only a focus change closes it). Escape
      // closes without saving. Arrows in edit mode belong to the `<input>` cursor.
      if (event.key === 'Tab') {
        values[row] = editor.value;
        if (slow.revoEvents === true) editor.dispatchEvent(new CustomEvent('celledit', { bubbles: true }));
        editor.blur();
        return;
      }

      if (event.key === 'Escape') {
        editor.parentElement?.remove();
        editor = null;
        return;
      }

      if (event.key === 'Enter') {
        values[row] = editor.value;
        if (slow.revoEvents === true) editor.dispatchEvent(new CustomEvent('celledit', { bubbles: true }));
        editor.blur();
        const closing = editor;
        // ⚠ T4-01: the real RevoGrid keeps the old editor in the DOM until the
        // focus move and removes it AFTER `focuscell` (a few ms).
        if (!lingeringEditor) {
          closing.parentElement?.remove();
          editor = null;
        }

        setTimeout(() => {
          row = Math.min(row + 1, rows - 1);
          holder.focus();
          container.dispatchEvent(new CustomEvent('focuscell', { bubbles: true }));
          if (lingeringEditor) {
            setTimeout(() => {
              closing.parentElement?.remove();
              editor = null;
            }, 2);
          }
        }, focusMoveMs);
      }

      return;
    }

    if (event.key === 'ArrowDown') moveFocus(1);
    else if (event.key === 'ArrowUp') moveFocus(-1);
    else if (event.key === 'Enter') open(values[row] ?? '');
    // ⚠ RevoGrid does not open the editor from a shortcut (Ctrl/Alt + character).
    else if (event.key.length === 1 && !event.ctrlKey && !event.altKey) open(event.key);
  });

  holder.focus();
  const dispose = withGate ? installKeyCommitGate(container) : () => undefined;

  const press = (key: string): void => {
    const target: EventTarget = document.activeElement ?? document.body;
    const event = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true });
    target.dispatchEvent(event);

    // A regular key types a character into the focused `<input>` - like a browser.
    if (!event.defaultPrevented && target instanceof HTMLInputElement && key.length === 1) {
      target.value += key;
    }
  };

  return { container, values, press, doubleClick: () => open(values[row] ?? ''), dispose };
}

/** Sends keys with a `gapMs` pause between them and waits for the transitions to finish. */
function type(grid: Grid, keys: string[], gapMs: number): void {
  for (const key of keys) {
    grid.press(key);
    vi.advanceTimersByTime(gapMs);
  }

  vi.advanceTimersByTime(2000);
}

describe('installKeyCommitGate: швидкий ввід не склеює значення (T3-01)', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
    document.body.innerHTML = '';
  });

  const keys = ['Enter', '1', 'Enter', 'Enter', '2', 'Enter'];

  it('без пауз: кожне значення в СВОЇЙ комірці, у порядку введення', () => {
    const grid = mountGrid(4, 1, true);

    type(grid, keys, 0);

    expect(grid.values).toEqual(['', '1', '2', '']);
    grid.dispose();
  });

  it('три значення підряд з паузою 3 мс (темп сканера): жодне не губиться', () => {
    const grid = mountGrid(5, 1, true);

    type(grid, ['Enter', 'a', 'Enter', 'Enter', 'b', 'Enter', 'Enter', 'c', 'Enter'], 3);

    expect(grid.values).toEqual(['', 'a', 'b', 'c', '']);
    grid.dispose();
  });

  it('T4-01: редактор лишається в DOM після focuscell - інтервали 0..120 мс дають значення у СВОЇХ рядках', () => {
    for (const gap of [0, 10, 30, 50, 60, 65, 70, 80, 100, 120]) {
      const grid = mountGrid(5, 1, true, true);

      type(grid, keys, gap);

      expect(grid.values, `gap ${gap}`).toEqual(['', '1', '2', '', '']);
      grid.dispose();
      document.body.innerHTML = '';
    }
  });

  it('T5-01: перехід довший за запасний термін (250 мс) - вікно чекає кінця, значення у СВОЇХ рядках', () => {
    // ⛔ Mutation proof: with the window released by `CommitSettleMs` alone (the state before T5-01)
    // the replayed Enter hits the still-live editor R1 - a second commit, the values
    // land one row apart (as in the tester's run: R1=1, R2 empty, R3=2).
    for (const gap of [0, 30, 50, 60, 70, 80, 120]) {
      const grid = mountGrid(6, 1, true, true, { focusMoveMs: 400, revoEvents: true });

      type(grid, keys, gap);

      expect(grid.values, `gap ${gap}`).toEqual(['', '1', '2', '', '', '']);
      grid.dispose();
      document.body.innerHTML = '';
    }
  });

  it('T5-01: редактор отримує фокус пізніше за запасний термін відкриття (200 мс) - символ не губиться', () => {
    // ⛔ Mutation proof: with release by `OpenSettleMs` alone the character is replayed into
    // a grid already in edit mode with no focus on the `<input>`, and vanishes (1, empty, 3).
    for (const gap of [0, 50, 60, 70, 80]) {
      const grid = mountGrid(6, 1, true, true, { openFocusMs: 300, revoEvents: true });

      type(grid, ['Enter', '1', 'Enter', 'Enter', '2', 'Enter', 'Enter', '3', 'Enter'], gap);

      expect(grid.values, `gap ${gap}`).toEqual(['', '1', '2', '3', '', '']);
      grid.dispose();
      document.body.innerHTML = '';
    }
  });

  it('T5-01: редактор після збереження так і не зник - черга все одно відтворюється (стеля вікна)', () => {
    const container = document.createElement('div');
    const wrapper = document.createElement('div');
    wrapper.className = 'edit-input-wrapper';
    const input = document.createElement('input');
    wrapper.appendChild(input);
    container.appendChild(wrapper);
    document.body.appendChild(container);
    input.focus();

    const dispose = installKeyCommitGate(container);
    const replayed: string[] = [];
    container.addEventListener('keydown', (event) => replayed.push(event.key));

    // Enter saved the cell (`celledit`), but the editor stayed in the DOM.
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    input.dispatchEvent(new CustomEvent('celledit', { bubbles: true }));
    input.dispatchEvent(new KeyboardEvent('keydown', { key: '5', bubbles: true, cancelable: true }));
    const beforeRelease = replayed.length;

    vi.advanceTimersByTime(1000);
    expect(replayed.slice(beforeRelease)).toEqual([]);

    vi.advanceTimersByTime(1000);
    expect(replayed.slice(beforeRelease)).toEqual(['5']);
    dispose();
  });

  it('повільний ввід (пауза ≥ 0,1 с) поводиться як раніше', () => {
    const grid = mountGrid(4, 1, true);

    type(grid, keys, 150);

    expect(grid.values).toEqual(['', '1', '2', '']);
    grid.dispose();
  });

  /** Opens the delay window: Enter, a character, Enter (commit) - with no time to settle. */
  function openCommitWindow(grid: Grid): void {
    grid.press('Enter');
    vi.advanceTimersByTime(5);
    grid.press('1');
    grid.press('Enter');
  }

  /** keydown on `target`; returns whether it reached the `document` listener immediately. */
  function fire(target: EventTarget, init: KeyboardEventInit): { delivered: boolean; prevented: boolean } {
    let delivered = false;
    const listener = (): void => {
      delivered = true;
    };
    document.addEventListener('keydown', listener);
    const event = new KeyboardEvent('keydown', { bubbles: true, cancelable: true, ...init });
    target.dispatchEvent(event);
    document.removeEventListener('keydown', listener);

    return { delivered, prevented: event.defaultPrevented };
  }

  it('M2: клавіша в полі ПОЗА гридом (input/textarea/select/модалка) у вікні затримки не затримується', () => {
    const grid = mountGrid(4, 1, true);
    const modal = document.createElement('div');
    modal.setAttribute('role', 'dialog');
    const outside = [
      document.createElement('input'),
      document.createElement('textarea'),
      document.createElement('select'),
      modal,
    ];
    for (const element of outside) document.body.appendChild(element);

    openCommitWindow(grid);

    for (const element of outside) {
      const result = fire(element, { key: 'x' });
      expect(result.delivered, element.tagName).toBe(true);
      expect(result.prevented, element.tagName).toBe(false);
    }

    // And none of it is replayed into the grid later.
    vi.advanceTimersByTime(2000);
    expect(grid.values).toEqual(['', '1', '', '']);
    grid.dispose();
  });

  it('M3: Ctrl/Meta/Alt+клавіша (Ctrl+C/V/Z/S) у вікні затримки не затримується й не переупорядковується', () => {
    const grid = mountGrid(4, 1, true);
    const holder = grid.container.querySelector('div[tabindex]') ?? document.body;

    openCommitWindow(grid);

    const combos: KeyboardEventInit[] = [
      { key: 'c', ctrlKey: true },
      { key: 'v', metaKey: true },
      { key: 'z', ctrlKey: true },
      { key: 's', ctrlKey: true },
      { key: 'x', altKey: true },
    ];
    for (const init of combos) {
      for (const target of [holder, document.body]) {
        if (target === document.body && (init.key === 'z' || init.key === 's')) {
          // Undo and save are the table's own: from the page they are handed to it at once, not held either.
          const given: string[] = [];
          const note = (event: Event): void => { given.push((event as KeyboardEvent).key); };
          grid.container.addEventListener('keydown', note);
          expect(fire(target, init).prevented).toBe(true);
          grid.container.removeEventListener('keydown', note);
          expect(given).toEqual([init.key]);
          continue;
        }
        const result = fire(target, init);
        expect(result.delivered, `${init.key} -> ${target instanceof Element ? target.tagName : ''}`).toBe(true);
        expect(result.prevented).toBe(false);
      }
    }

    // A regular key in the same window is queued, as before.
    expect(fire(document.body, { key: 'q' }).delivered).toBe(false);
    grid.dispose();
  });

  it('T4-07: AltGr-символ (ctrl+alt або AltGraph) одразу після Enter ставиться в чергу й не губиться', () => {
    const variants: KeyboardEventInit[] = [
      { key: '@', code: 'Digit2', ctrlKey: true, altKey: true },
      { key: '@', code: 'Digit2', modifierAltGraph: true },
    ];

    for (const init of variants) {
      const grid = mountGrid(4, 1, true);

      openCommitWindow(grid);
      const result = fire(document.body, init);
      grid.press('Enter');
      vi.advanceTimersByTime(2000);

      expect(result.delivered, JSON.stringify(init)).toBe(false);
      expect(grid.values, JSON.stringify(init)).toEqual(['', '1', '@', '']);
      grid.dispose();
      document.body.innerHTML = '';
    }
  });

  it('T4-07: Ctrl+Alt+літера, що збігається з кодом клавіші (ярлик), не затримується', () => {
    const grid = mountGrid(4, 1, true);

    openCommitWindow(grid);

    const result = fire(document.body, { key: 'q', code: 'KeyQ', ctrlKey: true, altKey: true });

    expect(result.delivered).toBe(true);
    expect(result.prevented).toBe(false);
    grid.dispose();
  });

  it('AN-39 L8-04: date-редактор - друковані з черги не кидають, уся черга відтворюється', () => {
    const container = document.createElement('div');
    const wrapper = document.createElement('div');
    wrapper.className = 'edit-input-wrapper';
    const input = document.createElement('input');
    input.type = 'date';
    wrapper.appendChild(input);
    container.appendChild(wrapper);
    document.body.appendChild(container);
    input.focus();

    const dispose = installKeyCommitGate(container);
    const replayed: string[] = [];
    container.addEventListener('keydown', (event) => replayed.push(event.key));

    // Enter in the editor opens the delay window; subsequent characters go into the queue.
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
    input.dispatchEvent(new KeyboardEvent('keydown', { key: '1', bubbles: true, cancelable: true }));
    input.dispatchEvent(new KeyboardEvent('keydown', { key: '2', bubbles: true, cancelable: true }));
    const beforeRelease = replayed.length;

    expect(() => vi.advanceTimersByTime(2000)).not.toThrow();
    expect(replayed.slice(beforeRelease)).toEqual(['1', '2']);
    dispose();
  });

  it('контроль моделі: БЕЗ черги та сама послідовність псує дані', () => {
    // Proof that the test reproduces the defect rather than passing under any conditions.
    const grid = mountGrid(4, 1, false);

    type(grid, keys, 0);

    expect(grid.values).not.toEqual(['', '1', '2', '']);
  });

  it('останній рядок: фокус нікуди не переходить — клавіші все одно відтворюються після запасного терміну', () => {
    const grid = mountGrid(2, 1, true);

    type(grid, ['Enter', '7', 'Enter'], 0);

    expect(grid.values).toEqual(['', '7']);
    grid.dispose();
  });

  it('A1-03: «7», стрілка вниз, «20» - стрілка в редакторі, відкритому набором, фіксує й переходить', () => {
    // ⛔ Mutation proof: without `commitAndMove` the arrow goes to the `<input>` cursor, and with ANY pause
    // R1 = "720", R2 empty (live Chromium before the fix - 8 of 8 at 0/100/300/1000 ms).
    for (const gap of [0, 10, 30, 70, 150, 300, 1000]) {
      const grid = mountGrid(5, 1, true, false, { revoEvents: true });

      type(grid, ['7', 'ArrowDown', '2', '0', 'Enter'], gap);

      expect(grid.values, `gap ${gap}`).toEqual(['', '7', '20', '', '']);
      grid.dispose();
      document.body.innerHTML = '';
    }
  });

  it('A1-03: стрілка прийшла раніше, ніж редактор отримав фокус (з черги) - порядок клавіш збережено', () => {
    // ⛔ Mutation proof: arrow at the END of the queue - "2", "0" are replayed before the move, and
    // "20" overwrites "7" in R1 (live Chromium, pause 0 ms: 2 of 4).
    for (const gap of [0, 10, 30]) {
      const grid = mountGrid(5, 1, true, false, { revoEvents: true, openFocusMs: 60 });

      type(grid, ['7', 'ArrowDown', '2', '0', 'Enter'], gap);

      expect(grid.values, `gap ${gap}`).toEqual(['', '7', '20', '', '']);
      grid.dispose();
      document.body.innerHTML = '';
    }
  });

  it('A1-03: поле отримало фокус ПІСЛЯ вікна «відкриття» (повільна машина) - стрілка все одно фіксує', () => {
    // ⛔ Mutation proof: the "typed" field marker only inside the "open" window - without `setedit`
    // the window is released by the fallback timeout (200 ms), focus at 400 ms leaves the arrow to the cursor: "720".
    const grid = mountGrid(5, 1, true, false, { firstOpenFocusMs: 400 });

    type(grid, ['7'], 500);
    type(grid, ['ArrowDown', '2', '0', 'Enter'], 30);

    expect(grid.values).toEqual(['', '7', '20', '', '']);
    grid.dispose();
  });

  it('A1-03: стрілка поза редактором і одразу цифри - значення в НОВІЙ комірці, не в старій', () => {
    // ⛔ Mutation proof: without the "navigation" window the digit opens the editor on the OLD cell
    // before the focus move (~70 ms): "20" in R1 or "2" in R1 and "0" in R2.
    for (const gap of [0, 10, 30, 50, 60]) {
      const grid = mountGrid(5, 1, true, false, { revoEvents: true });

      type(grid, ['ArrowDown', '2', '0', 'Enter'], gap);

      expect(grid.values, `gap ${gap}`).toEqual(['', '', '20', '', '']);
      grid.dispose();
      document.body.innerHTML = '';
    }
  });

  it('A1-03: фокус ще на <body> після focuscell - символ у цій щілині теж чекає в черзі', () => {
    // ⛔ Mutation proof: the "navigation" window is released by `focuscell` alone - a character on
    // `<body>` bypasses the queue and the grid (live log CPU x4: "204" instead of "20" and "4").
    const grid = mountGrid(5, 1, true, false, { revoEvents: true, domFocusLagMs: 40 });

    grid.press('ArrowDown');
    vi.advanceTimersByTime(FocusMoveMs + 10);
    type(grid, ['2', '0', 'Enter'], 5);

    expect(grid.values).toEqual(['', '', '20', '', '']);
    grid.dispose();
  });

  it('A1-03: дві стрілки підряд без пауз - обидва кроки зараховано, цифра в комірці через одну', () => {
    const grid = mountGrid(6, 1, true, false, { revoEvents: true });

    type(grid, ['ArrowDown', 'ArrowDown', '4', 'Enter'], 0);

    expect(grid.values).toEqual(['', '', '', '4', '', '']);
    grid.dispose();
  });

  it('A1-03: редактор, відкритий Enter (режим правки), - стрілки, як і раніше, рухають курсор', () => {
    const grid = mountGrid(4, 1, true, false, { revoEvents: true });

    type(grid, ['Enter', '7', 'ArrowDown', '2', 'Enter'], 30);

    expect(grid.values).toEqual(['', '72', '', '']);
    grid.dispose();
  });

  it('A1-03: клік мишею в поле, відкрите набором, повертає стрілкам курсор', () => {
    const grid = mountGrid(4, 1, true, false, { revoEvents: true });

    grid.press('7');
    vi.advanceTimersByTime(300);
    grid.container.querySelector('input')?.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    type(grid, ['ArrowDown', '2', 'Enter'], 30);

    expect(grid.values).toEqual(['', '72', '', '']);
    grid.dispose();
  });

  /**
   * The page is blocked for 300 ms while the grid's step (70 ms after the key) is still to come. Afterwards our poll is due first and sees the
   * 250 ms deadline gone; the step runs right after it. Only the clock jumps here, the timers keep their order - as in a browser.
   */
  it.each([
    ['an arrow', ['ArrowDown', '2', '0', 'Enter'], ['', '', '20', '']],
    ['Enter', ['Enter', '7', 'Enter', '2', '0', 'Enter'], ['', '7', '20', '']],
  ] as const)('a page blocked beyond the deadline before the step of %s: the digits wait for the step', (_name, keyList, expected) => {
    const keys: readonly string[] = keyList;
    const grid = mountGrid(4, 1, true, false, { revoEvents: true });
    const step = keys.lastIndexOf(keys.includes('ArrowDown') ? 'ArrowDown' : 'Enter', keys.length - 2);
    for (const key of keys.slice(0, step)) {
      grid.press(key);
      vi.advanceTimersByTime(20);
    }
    grid.press(keys[step] as string);
    grid.press(keys[step + 1] as string);
    vi.advanceTimersByTime(FocusMoveMs - 5);
    vi.setSystemTime(Date.now() + 300);
    vi.advanceTimersByTime(20);
    for (const key of keys.slice(step + 2)) {
      grid.press(key);
      vi.advanceTimersByTime(20);
    }
    vi.advanceTimersByTime(2_000);
    expect(grid.values).toEqual(expected);
    grid.dispose();
  });

  it('контроль моделі A1-03: БЕЗ черги стрілка й одразу цифра пишуть у стару комірку', () => {
    const grid = mountGrid(5, 1, false);

    type(grid, ['ArrowDown', '2', '0', 'Enter'], 0);

    expect(grid.values).not.toEqual(['', '', '20', '', '']);
  });
});

/**
 * T5-02 (T4-08 remained): live Chromium - Ctrl+C 0-30 ms after Enter put the old value
 * on the clipboard (`copy` went to `<body>` because the editor was already removed and the grid wrapper did not see the event) or
 * read the selection before the key queue finished. The `copy` listener on `document` defers the write
 * to the end of the window. Mutation (verified 2026-10-05): remove `deferWhileCommitting` in
 * `installCopyDefer` - the FIRST and third tests go red. Only the 'commit' window: Enter in the queue
 * (editor not open) does NOT defer copy - so the `keyCommitGateLive` gate is not affected.
 */
describe('installCopyDefer: Ctrl+C у вікні коміту (T5-02)', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
    document.body.innerHTML = '';
  });

  function fireCopy(target: EventTarget): ClipboardEvent {
    const event = new Event('copy', { bubbles: true, cancelable: true }) as ClipboardEvent;
    target.dispatchEvent(event);

    return event;
  }

  it('copy у <body> під час коміту: скасовано, run - лише після вікна, з уже новим станом', () => {
    const grid = mountGrid(4, 1, true);
    const seen: string[][] = [];
    const stop = installCopyDefer(grid.container, () => seen.push([...grid.values]));

    grid.press('Enter');
    vi.advanceTimersByTime(10);
    grid.press('Enter');
    (document.activeElement as HTMLElement | null)?.blur();

    const event = fireCopy(document.body);

    expect(event.defaultPrevented).toBe(true);
    expect(seen).toEqual([]);

    vi.advanceTimersByTime(2000);

    expect(seen).toEqual([['', '', '', '']]);
    stop();
    grid.dispose();
  });

  it('Enter у черзі (редактор не відкрито): copy не відкладається й НЕ чіпає чергу - ввід цілий', () => {
    const grid = mountGrid(4, 1, true);
    const seen: string[][] = [];
    const stop = installCopyDefer(grid.container, () => seen.push([...grid.values]));

    grid.press('Enter');
    grid.press('7');
    grid.press('Enter');

    const event = fireCopy(document.body);

    expect(event.defaultPrevented).toBe(false);

    vi.advanceTimersByTime(2000);

    expect(seen).toEqual([]);
    expect(grid.values).toEqual(['', '7', '', '']);
    stop();
    grid.dispose();
  });

  it('copy усередині сітки під час коміту теж відкладається', () => {
    const grid = mountGrid(4, 1, true);
    const seen: number[] = [];
    const stop = installCopyDefer(grid.container, () => seen.push(1));

    grid.press('Enter');
    vi.advanceTimersByTime(10);
    grid.press('Enter');

    const event = fireCopy(grid.container);

    expect(event.defaultPrevented).toBe(true);
    vi.advanceTimersByTime(2000);
    expect(seen).toEqual([1]);
    stop();
    grid.dispose();
  });

  it('поза вікном коміту copy не чіпаємо; copy з чужого поля поза сіткою - теж', () => {
    const grid = mountGrid(4, 1, true);
    const seen: number[] = [];
    const stop = installCopyDefer(grid.container, () => seen.push(1));
    const outside = document.createElement('input');
    document.body.appendChild(outside);

    expect(fireCopy(document.body).defaultPrevented).toBe(false);

    grid.press('Enter');
    vi.advanceTimersByTime(10);
    grid.press('Enter');

    expect(fireCopy(outside).defaultPrevented).toBe(false);
    vi.advanceTimersByTime(2000);
    expect(seen).toEqual([]);
    stop();
    grid.dispose();
  });
});

/**
 * T5-03: Ctrl+V/Ctrl+C 0-50 ms after down/up (outside the editor) read the OLD selection - grid
 * focus moves only after ~70 ms. Paste/copy are deferred until `focuscell` by the same
 * `deferWhileCommitting` as after Enter (AN-39/T4-08). Mutation proof: `isCommitting` only
 * for 'commit' - the first six tests go red; synchronous release in `focuscell` - the fourth;
 * without a window for an arrow from `<body>` (focus did not return) - the fifth and sixth.
 */
describe('T5-03: Ctrl+V/Ctrl+C одразу після стрілки чекають переходу фокуса', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
    document.body.innerHTML = '';
  });

  function countFocus(container: HTMLElement): () => number {
    let n = 0;
    // capture: the counter must see `focuscell` BEFORE the queue listener (which releases the window).
    container.addEventListener(
      'focuscell',
      () => {
        n += 1;
      },
      true,
    );

    return () => n;
  }

  it('↓/↑ і за 0..50 мс вставка: виконується ПІСЛЯ переходу фокуса, не на старій комірці', () => {
    for (const key of ['ArrowDown', 'ArrowUp']) {
      for (const gap of [0, 10, 30, 50]) {
        const grid = mountGrid(5, 2, true, false, { revoEvents: true });
        const focused = countFocus(grid.container);
        const seenAt: number[] = [];

        grid.press(key);
        vi.advanceTimersByTime(gap);
        const deferred = deferWhileCommitting(grid.container, () => seenAt.push(focused()));

        expect(deferred, `${key} +${gap} мс`).toBe(true);
        expect(seenAt).toEqual([]);

        vi.advanceTimersByTime(2000);

        expect(seenAt, `${key} +${gap} мс`).toEqual([1]);
        grid.dispose();
        document.body.innerHTML = '';
      }
    }
  });

  it('copy у сітці одразу після ↓: скасовано, запис - після переходу фокуса', () => {
    const grid = mountGrid(4, 1, true, false, { revoEvents: true });
    const focused = countFocus(grid.container);
    const seenAt: number[] = [];
    const stop = installCopyDefer(grid.container, () => seenAt.push(focused()));

    grid.press('ArrowDown');
    vi.advanceTimersByTime(5);
    const event = new Event('copy', { bubbles: true, cancelable: true });
    grid.container.dispatchEvent(event);

    expect(event.defaultPrevented).toBe(true);
    vi.advanceTimersByTime(2000);
    expect(seenAt).toEqual([1]);
    stop();
    grid.dispose();
  });

  it('«7», ↓ (фіксація набору) і одразу вставка - теж після переходу', () => {
    const grid = mountGrid(5, 1, true, false, { revoEvents: true });
    const focused = countFocus(grid.container);
    const seenAt: number[] = [];

    grid.press('7');
    vi.advanceTimersByTime(30);
    grid.press('ArrowDown');
    vi.advanceTimersByTime(5);
    const deferred = deferWhileCommitting(grid.container, () => seenAt.push(focused()));

    expect(deferred).toBe(true);
    vi.advanceTimersByTime(2000);
    expect(seenAt).toEqual([1]);
    expect(grid.values).toEqual(['', '7', '', '', '']);
    grid.dispose();
  });

  it('вікно відпускається ПІСЛЯ решти слухачів focuscell (виділення DocumentGrid оновлене)', () => {
    // ⛔ Mutation proof: synchronous `tick()` in the `focuscell` listener - the deferred paste sees
    // the old anchor (live Chromium: down and Ctrl+V within 0-40 ms put "42" in R1, 7 of 12).
    const grid = mountGrid(4, 1, true, false, { revoEvents: true });
    let anchor = 1;
    // Like `trackSelection`: installed AFTER the queue, regular phase.
    grid.container.addEventListener('focuscell', () => {
      anchor += 1;
    });
    const seen: number[] = [];

    grid.press('ArrowDown');
    deferWhileCommitting(grid.container, () => seen.push(anchor));
    vi.advanceTimersByTime(2000);

    expect(seen).toEqual([2]);
    grid.dispose();
  });

  /** Arrow from `<body>`: RevoGrid drives it itself (listener on the document) - here we emulate the move. */
  function arrowFromBody(container: HTMLElement): void {
    document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true, cancelable: true }));
    setTimeout(() => container.dispatchEvent(new CustomEvent('focuscell', { bubbles: true })), FocusMoveMs);
  }

  it('фокус лишився на <body> після фіксації: стрілка з <body> теж відкладає вставку (активна сітка)', () => {
    // ⛔ Mutation proof: without a window for an arrow from <body> - paste immediately (live Chromium: Ctrl+C
    // 0 ms after up copied the old cell when focus had not returned to the grid).
    const grid = mountGrid(4, 1, true, false, { revoEvents: true });
    const focused = countFocus(grid.container);
    const seenAt: number[] = [];

    grid.press('ArrowDown');
    vi.advanceTimersByTime(2000);
    (document.activeElement as HTMLElement | null)?.blur();
    expect(document.activeElement).toBe(document.body);

    arrowFromBody(grid.container);
    const deferred = deferWhileCommitting(grid.container, () => seenAt.push(focused()));

    expect(deferred).toBe(true);
    vi.advanceTimersByTime(2000);
    expect(seenAt).toEqual([2]);
    grid.dispose();
  });

  it('стрілка з <body> не чіпає НЕактивну сітку і сітку після кліку поза нею', () => {
    const first = mountGrid(4, 1, true, false, { revoEvents: true });
    const second = mountGrid(4, 1, true, false, { revoEvents: true });

    // The active one is the second (focus was last in it).
    second.press('ArrowDown');
    vi.advanceTimersByTime(2000);
    (document.activeElement as HTMLElement | null)?.blur();

    arrowFromBody(second.container);
    expect(deferWhileCommitting(first.container, () => undefined)).toBe(false);
    expect(deferWhileCommitting(second.container, () => undefined)).toBe(true);
    vi.advanceTimersByTime(2000);

    // Click in a field outside the grids - none is active any more.
    const outside = document.createElement('input');
    document.body.appendChild(outside);
    outside.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    arrowFromBody(second.container);
    expect(deferWhileCommitting(second.container, () => undefined)).toBe(false);
    vi.advanceTimersByTime(2000);

    first.dispose();
    second.dispose();
  });

  it('N3-12: прихована (display: none) активна сітка не відкладає вставку на стрілку з <body>', () => {
    const grid = mountGrid(4, 1, true, false, { revoEvents: true });

    grid.press('ArrowDown');
    vi.advanceTimersByTime(2000);
    (document.activeElement as HTMLElement | null)?.blur();

    grid.container.style.display = 'none';
    arrowFromBody(grid.container);

    expect(deferWhileCommitting(grid.container, () => undefined)).toBe(false);
    vi.advanceTimersByTime(2000);
    grid.dispose();
  });

  it('після переходу і Shift+стрілка (лише діапазон) вставка не відкладається', () => {
    const grid = mountGrid(4, 1, true, false, { revoEvents: true });

    grid.press('ArrowDown');
    vi.advanceTimersByTime(2000);

    expect(deferWhileCommitting(grid.container, () => undefined)).toBe(false);

    const shift = new KeyboardEvent('keydown', { key: 'ArrowDown', shiftKey: true, bubbles: true, cancelable: true });
    (document.activeElement ?? document.body).dispatchEvent(shift);

    expect(deferWhileCommitting(grid.container, () => undefined)).toBe(false);
    grid.dispose();
  });
});

/** fx-click-right-after-enter: the grid's late step is told from the focus of a click by `next`; the real grid - `clickAfterEnterLive.spec.ts`. */
describe('a click while the grid is still stepping', () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); document.body.replaceChildren(); });

  function stand(): { container: HTMLElement; lost: ReturnType<typeof vi.fn>; enter: () => void; click: () => void; focus: (next?: object) => boolean; dispose: () => void } {
    const container = document.createElement('div');
    container.innerHTML = '<div class="rgCell"></div><div class="edit-input-wrapper"><input></div>';
    document.body.appendChild(container);
    const lost = vi.fn();
    const dispose = installKeyCommitGate(container, lost);
    const cell = container.querySelector('.rgCell') as HTMLElement;
    const send = (type: string, detail: object): boolean => cell.dispatchEvent(new CustomEvent(type, { bubbles: true, cancelable: true, detail }));

    return {
      container, lost, dispose,
      enter: () => {
        const input = container.querySelector('input') as HTMLInputElement;
        input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
        send('celledit', {});
        input.parentElement?.remove();
      },
      click: () => {
        cell.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
        if (send('applyfocus', {})) send('focuscell', {});
      },
      // What the grid does when its step comes; `false` - refused.
      focus: (next) => send('applyfocus', next === undefined ? {} : { next }),
    };
  }

  it('the step after Enter is refused once; the click and the steps after it are not', () => {
    const { enter, click, focus, dispose } = stand();
    enter();
    click();
    click(); // a second click does not forget the step
    expect(focus()).toBe(true);
    expect(focus({ y: 1 })).toBe(false);
    expect(focus({ y: 1 })).toBe(true);
    dispose();
  });

  it('without a click the step goes on', () => {
    const { enter, focus, dispose } = stand();
    enter();
    expect(focus({ y: 1 })).toBe(true);
    dispose();
  });

  it('a step that never comes (another section took the focus) does not refuse a later one', () => {
    const { enter, click, focus, dispose } = stand();
    enter();
    click();
    vi.advanceTimersByTime(400);
    expect(focus({ y: 1 })).toBe(true);
    dispose();
  });

  it('a paste or copy waiting for the step is dropped by a click, with a word; one asked for after the click runs', () => {
    const { container, lost, enter, click, focus, dispose } = stand();
    const early = vi.fn();
    const late = vi.fn();
    enter();
    expect(deferWhileCommitting(container, early)).toBe(true);
    click();
    expect(lost).toHaveBeenCalledTimes(1);
    expect(deferWhileCommitting(container, late)).toBe(true);
    focus({ y: 1 });
    vi.advanceTimersByTime(400);
    expect(early).not.toHaveBeenCalled();
    expect(late).toHaveBeenCalledTimes(1);
    dispose();
  });

  it('a copy asked for before the click never takes the clicked cell, also when typed keys make the click wait', () => {
    const { container, lost, enter, dispose } = stand();
    const copy = vi.fn();
    enter();
    expect(deferWhileCommitting(container, copy)).toBe(true);
    container.dispatchEvent(new KeyboardEvent('keydown', { key: '5', bubbles: true, cancelable: true }));
    container.querySelector('.rgCell')?.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
    container.querySelector('.rgCell')?.dispatchEvent(new CustomEvent('focuscell', { bubbles: true }));
    vi.advanceTimersByTime(2_000);

    expect(copy).not.toHaveBeenCalled();
    expect(lost).toHaveBeenCalledExactlyOnceWith('click');
    dispose();
    container.remove();
  });

  it('what was typed before the click is carried out first, then the click; an Enter alone does not hold the click', () => {
    for (const [key, waits] of [['5', true], ['Delete', true], ['Backspace', true], ['Enter', false]] as const) {
      const { container, lost, enter, focus, dispose } = stand();
      const log: string[] = [];
      container.addEventListener('keydown', (event) => log.push(event.key));
      container.addEventListener('mousedown', () => log.push('click'));
      enter();
      log.length = 0;
      container.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
      container.querySelector('.rgCell')?.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
      expect(log, key).toEqual(waits ? [] : ['click']);
      expect(focus({ y: 1 }), `${key}: the step`).toBe(waits);
      container.querySelector('.rgCell')?.dispatchEvent(new CustomEvent('focuscell', { bubbles: true }));
      vi.advanceTimersByTime(2_000);
      expect(log, key).toEqual(waits ? [key, 'click'] : ['click']);
      expect(lost, key).not.toHaveBeenCalled();
      dispose();
      container.remove();
    }
  });
});

/**
 * fx-click-waits-for-value: what was typed for a cell is saved whole before a click is carried out. The model is the real grid as measured: a character
 * opens a field that gets the focus later; a click moves the selection at once, and closes the field with what it holds by then.
 */
/**
 * fx-enter-type-lost: the grid draws and removes a field on a frame of the page. On a loaded machine, or in a page that is not on the screen, that
 * takes seconds, and the queue used to give up after 1.5 s: «20» typed after Enter went to a grid that ignores characters while it edits.
 */
describe('the grid draws late: no key is lost, however long it takes', () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); document.body.replaceChildren(); });

  /** The real grid as measured: what is edited is known at once (`selectionStore`), the field follows it on the next frame; frames come every `frameMs`. */
  function late(frameMs: number): { press: (...keys: string[]) => void; values: string[]; lost: ReturnType<typeof vi.fn>; dispose: () => void; neverDraws: () => void; click: (to: number) => void; at: () => number; root: HTMLElement; grid: HTMLElement } {
    vi.spyOn(window, 'requestAnimationFrame').mockImplementation((run) => setTimeout(() => run(performance.now()), frameMs) as unknown as number);
    vi.spyOn(window, 'cancelAnimationFrame').mockImplementation((id) => clearTimeout(id));
    const root = document.createElement('div');
    const grid = root.appendChild(document.createElement('revogr-overlay-selection'));
    document.body.appendChild(root);
    const values = ['', '', '', ''];
    let row = 0;
    let edit: string | null = null;
    let draws = true;
    Object.assign(grid, { selectionStore: { get: (key: string) => (key === 'edit' ? edit : null) } });
    const send = (type: string): boolean => grid.dispatchEvent(new CustomEvent(type, { bubbles: true, cancelable: true, detail: {} }));
    const draw = (): void => {
      requestAnimationFrame(() => {
        const drawn = grid.querySelector('.edit-input-wrapper');
        if (edit === null) drawn?.remove();
        else if (drawn === null && draws) {
          const wrapper = grid.appendChild(document.createElement('div'));
          wrapper.className = 'edit-input-wrapper';
          const input = wrapper.appendChild(document.createElement('input'));
          input.value = edit;
          input.addEventListener('keydown', (event) => {
            if (event.key === 'Tab') { values[row] = input.value; send('celledit'); }
            if (event.key === 'Escape') { edit = null; draw(); }
            if (event.key !== 'Enter' || edit === null) return;
            values[row] = input.value;
            send('celledit');
            setTimeout(() => { row += 1; edit = null; draw(); send('focuscell'); }, 70);
          });
          setTimeout(() => input.focus(), 0);
        }
      });
    };
    grid.addEventListener('keydown', (event) => {
      if (edit === null && event.key === 'ArrowDown') setTimeout(() => { row += 1; send('focuscell'); }, 70);
      if (edit !== null || (event.key !== 'Enter' && event.key.length !== 1)) return; // while it edits, the grid ignores every other key
      edit = event.key === 'Enter' ? '' : event.key;
      send('setedit');
      draw();
    });
    const cells = values.map((_, i) => {
      const cell = grid.appendChild(document.createElement('div'));
      cell.className = 'rgCell';
      cell.dataset['rgrow'] = String(i);
      return cell;
    });
    grid.addEventListener('mousedown', (event) => {
      row = Number((event.target as HTMLElement).dataset['rgrow']);
      edit = null;
      draw();
      send('focuscell');
    });
    const lost = vi.fn();
    const dispose = installKeyCommitGate(root, lost);
    send('focuscell');

    return {
      values, lost, dispose, root, grid,
      at: () => row,
      click: (to) => { cells[to]?.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true })); },
      neverDraws: () => { draws = false; },
      press: (...keys) => {
        for (const key of keys) {
          const active = document.activeElement;
          const target = active instanceof HTMLInputElement ? active : grid;
          const event = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true });
          target.dispatchEvent(event);
          if (!event.defaultPrevented && target instanceof HTMLInputElement && key.length === 1) target.value += key;
        }
      },
    };
  }

  it.each([16, 500, 1_000, 3_000, 20_000])('Enter, 20, Enter, Enter, 5, Enter with a frame every %d ms: both values whole, each in its row', (frameMs) => {
    const { press, values, lost, dispose } = late(frameMs);
    press('Enter', '2', '0', 'Enter', 'Enter', '5', 'Enter');
    vi.advanceTimersByTime(frameMs * 8 + 5_000);
    expect(values).toEqual(['20', '5', '', '']);
    expect(lost).not.toHaveBeenCalled();
    dispose();
  });

  it('typed without Enter: whole as well', () => {
    const { press, values, dispose } = late(3_000);
    press('2', '0', 'Enter');
    vi.advanceTimersByTime(30_000);
    expect(values[0]).toBe('20');
    dispose();
  });

  it('typed and left by an arrow, however late the field: the arrow leaves the cell, the next number goes into the next one', () => {
    const { press, values, dispose } = late(3_000);
    press('2', '0', 'ArrowDown', '5', 'Enter');
    vi.advanceTimersByTime(60_000);
    expect(values).toEqual(['20', '5', '', '']);
    dispose();
  });

  it.each([500, 3_000])('Tab, Esc and a paste keep their places, with a frame every %d ms', (frameMs) => {
    const one = late(frameMs);
    installBodyPasteRedirect(one.root, () => undefined, () => true);
    const ran: string[] = [];
    installPasteQueue(one.root, (text) => { ran.push(`${text} at ${String(one.at())}`); }, vi.fn());
    one.press('Enter', '2', '0', 'Escape', 'Enter', '5', 'Enter');
    const paste = new Event('paste', { bubbles: true, cancelable: true });
    Object.defineProperty(paste, 'clipboardData', { value: { getData: () => '42' } });
    one.grid.dispatchEvent(paste);
    one.press('ArrowDown', '8', 'Enter');
    vi.advanceTimersByTime(frameMs * 12 + 5_000);
    expect(one.values).toEqual(['5', '', '8', '']); // the 20 was given up by Esc
    expect(ran).toEqual(['42 at 1']);
    one.dispose();
  });

  it('a click on another cell while the frame is awaited: the number stays in its cell, the next one goes into the clicked cell', () => {
    const { press, click, values, lost, dispose } = late(3_000);
    press('Enter', '2', '0');
    click(2);
    press('5', 'Enter');
    vi.advanceTimersByTime(60_000);
    expect(values).toEqual(['20', '', '5', '']);
    expect(lost).not.toHaveBeenCalled();
    dispose();
  });

  it.each([16, 200, 1_000, 3_000])('a series of values, each clicked, typed and left by an arrow while the cell before is still being left (a frame every %d ms): all of them, nothing told', (frameMs) => {
    const { press, values, lost, click, dispose } = late(frameMs);
    press('7');
    vi.advanceTimersByTime(frameMs + 10); // the field is there, the person goes on
    press('ArrowDown');
    click(2);
    press('5', 'ArrowDown');
    click(1);
    press('3', 'ArrowDown');
    click(3);
    press('9', 'Enter');
    vi.advanceTimersByTime(frameMs * 20 + 10_000);
    expect(values).toEqual(['7', '3', '5', '9']);
    expect(lost).not.toHaveBeenCalled();
    dispose();
  });

  it('the table is closed while the frame is awaited: the keys are written nowhere, and it is said', () => {
    const { press, values, lost, dispose } = late(3_000);
    press('Enter', '2', '0', 'Enter');
    dispose();
    vi.advanceTimersByTime(60_000);
    expect(values).toEqual(['', '', '', '']);
    expect(lost).toHaveBeenCalledTimes(1);
  });

  it('Esc, and the next number before the field has gone from the page: it does not go into the old field', () => {
    const { press, values, dispose } = late(1_000);
    press('Enter', '2', '0');
    vi.advanceTimersByTime(1_200); // the field is there
    press('Escape');
    press('Enter', '5', 'Enter');
    vi.advanceTimersByTime(30_000);
    expect(values[0]).toBe('5');
    dispose();
  });

  it('the queue has an end: what is beyond it is not taken, and that is said once', () => {
    const { press, lost, dispose } = late(3_000);
    press('Enter', ...Array.from({ length: MaxQueuedKeys + 40 }, () => '1'));
    expect(lost).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(10_000);
    expect(document.querySelector<HTMLInputElement>('.edit-input-wrapper input')?.value).toHaveLength(MaxQueuedKeys);
    dispose();
  });

  it('a paste that waits is an unsaved change too, and the queue ends by the size of the text as well', () => {
    const one = late(3_000);
    installBodyPasteRedirect(one.root, () => undefined, () => true);
    const ran: number[] = [];
    installPasteQueue(one.root, (text) => { ran.push(text.length); }, vi.fn());
    const paste = (length: number): void => {
      const event = new Event('paste', { bubbles: true, cancelable: true });
      Object.defineProperty(event, 'clipboardData', { value: { getData: () => 'x'.repeat(length) } });
      one.grid.dispatchEvent(event);
    };
    one.press('ArrowDown');
    expect(hasWaitingKeys(one.root)).toBe(false);
    paste(MaxQueuedText + 1); // one alone is taken whatever its size
    expect(hasWaitingKeys(one.root)).toBe(true);
    expect(one.lost).not.toHaveBeenCalled();
    paste(5);
    paste(5);
    expect(one.lost).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(1_000);
    expect(ran).toEqual([MaxQueuedText + 1]);
    expect(hasWaitingKeys(one.root)).toBe(false);
    one.dispose();
  });

  it('frames come, but this field never does: the keys do not wait for ever, and it is said that they are gone', () => {
    const { press, values, lost, neverDraws, dispose } = late(16);
    neverDraws();
    press('Enter', '2', '0');
    vi.advanceTimersByTime(10_000);
    expect(lost).toHaveBeenCalledTimes(1);
    expect(values[0]).toBe('');
    dispose();
  });
});

describe('a click while the field is only opening waits for the value', () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); document.body.replaceChildren(); });

  interface Table { press: (...keys: string[]) => void; mouse: (type: string, row: number, init?: MouseEventInit) => boolean; log: string[]; lost: ReturnType<typeof vi.fn>; root: HTMLElement; dispose: () => void }
  function table({ opens = 20, stays = false, drawn = 0, refuses = false }: { opens?: number; stays?: boolean; drawn?: number; refuses?: boolean } = {}): Table {
    const root = document.createElement('div');
    root.innerHTML = `<revogr-overlay-selection><revogr-data>${[0, 1, 2, 3, 4, 5].map((row) => `<div class="rgCell" data-rgrow="${String(row)}" data-rgcol="1"></div>`).join('')}</revogr-data></revogr-overlay-selection>`;
    document.body.appendChild(root);
    const grid = root.firstElementChild as HTMLElement;
    const log: string[] = [];
    let at = 0;
    let field: { input: HTMLInputElement; row: number } | null = null;
    const send = (type: string, detail: object = {}): boolean => grid.dispatchEvent(new CustomEvent(type, { bubbles: true, cancelable: true, detail }));
    let pending: ReturnType<typeof setTimeout> | undefined;
    let late = (): void => undefined;
    const close = (save: boolean): void => {
      if (field === null) return;
      const { input, row } = field;
      field = null;
      if (save && send('beforecellsave')) { log.push(refuses ? `refused ${input.value}` : `R${String(row)}=${input.value}`); send('celledit'); }
      input.parentElement?.remove();
    };
    const step = (by: number): void => {
      setTimeout(() => {
        if (at + by < 0 || at + by > 5 || !send('applyfocus', { next: { y: by } })) return;
        at += by;
        close(false);
        send('focuscell');
      }, 70);
    };
    const open = (text: string): void => {
      const wrapper = document.createElement('div');
      wrapper.className = 'edit-input-wrapper';
      const input = document.createElement('input');
      input.value = text;
      wrapper.appendChild(input);
      const draw = (): void => { grid.appendChild(wrapper); field = { input, row: at }; };
      // The real grid draws the field on its next frame.
      if (drawn === 0) draw();
      else { late = draw; pending = setTimeout(draw, drawn); }
      send('setedit');
      input.addEventListener('keydown', (event) => {
        if (event.key === 'Enter' && !stays) { close(true); step(1); }
        if (event.key === 'Tab') { log.push(`R${String(field?.row)}=${input.value}`); send('celledit'); }
        if (event.key === 'Escape') close(false);
        event.stopPropagation();
      });
      setTimeout(() => { if (input.isConnected) input.focus(); }, opens);
    };
    grid.addEventListener('keydown', (event) => {
      if (event.key === 'ArrowDown') step(1);
      else if (event.key === 'Enter') open('');
      else if (event.key.length === 1) open(event.key);
    });
    grid.addEventListener('mousedown', (event) => {
      close(!stays);
      at = Number((event.target as HTMLElement).dataset['rgrow']);
      log.push(`click R${String(at)}${event.shiftKey ? ' shift' : ''}`);
      if (send('applyfocus')) send('focuscell');
    });
    // As `mouseupHandle` of the grid: a release outside ends the edit, saves what the field holds and forgets one not drawn yet.
    let pressedAt = 0;
    document.addEventListener('mousedown', (event) => { pressedAt = event.screenX + event.screenY; });
    document.addEventListener('mouseup', (event) => {
      if (event.defaultPrevented || root.contains(event.target as Node) || Math.abs(pressedAt - event.screenX - event.screenY) > 10) return;
      // Real keys (51336163607): a field asked for but not drawn yet is still drawn, with the first character only, and closed at once with a save.
      if (pending !== undefined && field === null) { clearTimeout(pending); late(); }
      close(!stays);
    });
    for (const type of ['mouseup', 'dblclick']) grid.addEventListener(type, () => log.push(type));
    const lost = vi.fn();
    const dispose = installKeyCommitGate(root, lost);
    const cell = (row: number): HTMLElement => grid.querySelector(`.rgCell[data-rgrow="${String(row)}"]`) as HTMLElement;
    cell(0).dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    log.length = 0;

    return {
      log, lost, root, dispose,
      press: (...keys) => {
        for (const key of keys) {
          const target = document.activeElement !== null && root.contains(document.activeElement) ? document.activeElement : grid;
          const event = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true });
          target.dispatchEvent(event);
          if (!event.defaultPrevented && target instanceof HTMLInputElement && key.length === 1) target.value += key;
        }
      },
      mouse: (type, row, init = {}) => cell(row).dispatchEvent(new MouseEvent(type, { bubbles: true, cancelable: true, ...init })),
    };
  }

  // ⛔ Real keys (51325748387): 75, a key and at once a click - R2=7. The version of main fails here the same way.
  it.each([[], ['ArrowDown'], ['Tab'], ['Enter']])('75, %s, a click, 9: both values are whole, each in its cell', (...leave) => {
    for (const opens of [0, 20, 100]) {
      const { press, mouse, log, lost, dispose } = table({ opens });
      press('7', '5', ...leave);
      mouse('mousedown', 4);
      mouse('mouseup', 4);
      press('9', 'Enter');
      vi.advanceTimersByTime(3_000);
      expect(log, `field after ${String(opens)} ms`).toEqual(['R0=75', 'click R4', 'mouseup', 'R4=9']);
      expect(lost).not.toHaveBeenCalled();
      dispose();
      document.body.replaceChildren();
    }
  });

  it('two clicks, a double click and Shift are carried out in their order', () => {
    const { press, mouse, log, dispose } = table();
    press('7', '5');
    for (const type of ['mousedown', 'mouseup']) mouse(type, 3);
    mouse('mousedown', 5, { shiftKey: true });
    mouse('mouseup', 5);
    mouse('dblclick', 5);
    vi.advanceTimersByTime(3_000);
    expect(log).toEqual(['R0=75', 'click R3', 'mouseup', 'click R5 shift', 'mouseup', 'dblclick']);
    dispose();
  });

  it('the elements of the table are used again for other rows: the click goes to the row the person pressed', () => {
    const { press, mouse, log, root, dispose } = table();
    press('7', '5');
    mouse('mousedown', 4);
    for (const cell of root.querySelectorAll<HTMLElement>('.rgCell')) cell.dataset['rgrow'] = String(Number(cell.dataset['rgrow']) + 1);
    vi.advanceTimersByTime(3_000);
    expect(log).toEqual(['R0=75', 'click R4']);
    dispose();
  });

  it('that row is no longer drawn: the click is dropped, and what was typed after it is told as lost, not put elsewhere', () => {
    const { press, mouse, log, lost, root, dispose } = table();
    press('7', '5');
    mouse('mousedown', 4);
    press('9');
    root.querySelector('[data-rgrow="4"]')?.remove();
    vi.advanceTimersByTime(3_000);
    expect(log).toEqual(['R0=75']);
    expect(lost).toHaveBeenCalledTimes(1);
    dispose();
  });

  it('a field that Enter does not close (a list without that entry): the click comes all the same, with a word', () => {
    const { press, mouse, log, lost, dispose } = table({ stays: true });
    press('7', '5');
    mouse('mousedown', 4);
    vi.advanceTimersByTime(1_000);
    expect(log).toEqual(['click R4']);
    expect(lost).toHaveBeenCalledTimes(1);
    dispose();
  });

  it('a field that never gets the focus does not hold the click for ever', () => {
    const { press, mouse, log, dispose } = table({ opens: 60_000 });
    press('7', '5');
    mouse('mousedown', 4);
    vi.advanceTimersByTime(3_000);
    expect(log).toEqual(['R0=75', 'click R4']);
    dispose();
  });

  it('a click on something outside the table: the field has the whole value at that moment', () => {
    const { press, root, dispose } = table();
    const button = document.body.appendChild(document.createElement('button'));
    press('7', '5');
    button.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
    expect(root.querySelector('input')?.value).toBe('75');
    dispose();
  });

  it('a click waits and then something outside is pressed: the value stays whole, the click is not carried out after the newer one', () => {
    for (const later of [0, 40]) {
      const { press, mouse, log, lost, root, dispose } = table();
      const button = document.body.appendChild(document.createElement('button'));
      press('7', '5');
      mouse('mousedown', 4);
      press('9');
      vi.advanceTimersByTime(later); // 40: the field has been closed already, the click waits for the step
      button.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
      expect(later === 0 ? root.querySelector('input')?.value : log[0]).toBe(later === 0 ? '75' : 'R0=75');
      vi.advanceTimersByTime(3_000);
      expect(log.filter((one) => one.startsWith('click')), `${String(later)} ms`).toEqual([]);
      expect(lost).toHaveBeenCalledTimes(1); // the 9, typed for the cell of that click
      dispose();
      document.body.replaceChildren();
    }
  });

  // ⛔ The grid ends the edit at the RELEASE outside, not at the press: what is drawn in between is saved with what it holds then.
  it.each([
    ['released before the field is drawn', 0, ['7'], ['R0=7']],
    ['released before the field is drawn, two digits', 0, ['7', '5'], ['R0=75']],
    ['the field is drawn between press and release', 12, ['7', '5'], ['R0=75']],
    ['the field is drawn and in use before the release', 60, ['7', '5'], ['R0=75']],
  ] as const)('something outside is pressed before the field is drawn, %s: the whole value is saved', (_name, pause, keys, saved) => {
    const { press, log, lost, dispose } = table({ drawn: 10 });
    const button = document.body.appendChild(document.createElement('button'));
    press(...keys);
    button.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
    vi.advanceTimersByTime(pause);
    button.dispatchEvent(new MouseEvent('mouseup', { bubbles: true, cancelable: true }));
    vi.advanceTimersByTime(3_000);
    expect(log).toEqual(saved);
    expect(lost).not.toHaveBeenCalled();
    dispose();
  });

  const outside = (type: string, on: Element): boolean => on.dispatchEvent(new MouseEvent(type, { bubbles: true, cancelable: true }));

  // Review M1: the first character is with the grid, not in the queue.
  it('one digit, a click on a link that closes the table at once: it is said', () => {
    const { press, log, lost, dispose } = table({ drawn: 1_000 });
    const link = document.body.appendChild(document.createElement('a'));
    press('7');
    outside('mousedown', link);
    outside('mouseup', link);
    dispose();
    vi.advanceTimersByTime(3_000);
    expect(log).toEqual([]);
    expect(lost).toHaveBeenCalledTimes(1);
    expect(lost).toHaveBeenCalledWith('late');
  });

  it('one digit and the table is closed without a click: it is said; with nothing typed nothing is', () => {
    for (const [keys, times] of [[['7'], 1], [['Enter'], 0]] as const) {
      const { press, lost, dispose } = table({ drawn: 1_000 });
      press(...keys);
      dispose();
      expect(lost, keys.join()).toHaveBeenCalledTimes(times);
      document.body.replaceChildren();
    }
  });

  it('a double click outside before the field is drawn: the value is saved once, and no other cell opens', () => {
    const { press, log, lost, root, dispose } = table({ drawn: 1_000 });
    const button = document.body.appendChild(document.createElement('button'));
    const opened: string[] = [];
    root.addEventListener('setedit', () => opened.push('open'));
    press('7', '5');
    for (const type of ['mousedown', 'mouseup', 'mousedown', 'mouseup']) outside(type, button);
    vi.advanceTimersByTime(5_000);
    expect(log).toEqual(['R0=75']);
    expect(opened).toEqual(['open']);
    expect(root.querySelector('input')).toBeNull();
    expect(lost).not.toHaveBeenCalled();
    dispose();
  });

  it('a click outside, and the field takes no Enter (a list without that entry): it is said', () => {
    const { press, lost, dispose } = table({ drawn: 100, stays: true });
    const button = document.body.appendChild(document.createElement('button'));
    press('7', '5');
    outside('mousedown', button);
    outside('mouseup', button);
    vi.advanceTimersByTime(5_000);
    expect(lost).toHaveBeenCalledTimes(1);
    dispose();
  });

  it('a field that takes no text from the queue (a number or date field of the browser): the character is not dropped in silence', () => {
    const { press, root, lost, dispose } = table({ opens: 20 });
    press('7');
    (root.querySelector('input') as HTMLInputElement).type = 'date';
    press('5');
    vi.advanceTimersByTime(1_000);
    expect(lost).toHaveBeenCalledWith('late');
    dispose();
  });

  it('keys that wait are an unsaved change', () => {
    const { press, root, dispose } = table({ drawn: 1_000 });
    expect(hasWaitingKeys(root)).toBe(false);
    press('7');
    expect(hasWaitingKeys(root)).toBe(true);
    press('5', 'Enter');
    expect(hasWaitingKeys(root)).toBe(true);
    vi.advanceTimersByTime(5_000);
    expect(hasWaitingKeys(root)).toBe(false);
    dispose();
  });

  it('a field outside is clicked before ours is drawn: the value is saved, and that field keeps the focus and its own keys', () => {
    const { press, log, root, dispose } = table({ drawn: 1_000 });
    const other = document.body.appendChild(document.createElement('input'));
    press('7', '5');
    other.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
    other.focus();
    other.dispatchEvent(new MouseEvent('mouseup', { bubbles: true, cancelable: true }));
    const type = (key: string): boolean => (document.activeElement ?? document.body).dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
    let kept = 0;
    for (let i = 0; i < 60; i += 1) {
      vi.advanceTimersByTime(50);
      if (type('x')) kept += 1; // not held by the table
    }
    expect(log).toEqual(['R0=75']);
    expect(document.activeElement).toBe(other);
    expect(kept).toBe(60);
    expect(root.querySelector('input')).toBeNull();
    dispose();
  });

  it('a drag that ends outside does not end the edit: the value stays whole in its field', () => {
    const { press, lost, root, dispose } = table({ drawn: 10 });
    const button = document.body.appendChild(document.createElement('button'));
    press('7', '5');
    button.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true, screenX: 100 }));
    button.dispatchEvent(new MouseEvent('mouseup', { bubbles: true, cancelable: true, screenX: 200 }));
    vi.advanceTimersByTime(1_000);
    expect(root.querySelector('input')?.value).toBe('75');
    expect(lost).not.toHaveBeenCalled();
    dispose();
  });

  it('the click carried out has the place on the screen: the grid tells by it whether press and release were one click outside', () => {
    const { press, mouse, root, dispose } = table();
    const seen: number[] = [];
    root.addEventListener('mousedown', (event) => { seen.push(event.screenX, event.screenY); });
    press('7', '5');
    mouse('mousedown', 4, { screenX: 310, screenY: 220 });
    vi.advanceTimersByTime(3_000);
    expect(seen).toEqual([310, 220]);
    dispose();
  });

  it('the grid has built its section anew: the click still finds the pressed cell', () => {
    const { press, mouse, log, root, dispose } = table();
    press('7', '5');
    mouse('mousedown', 4);
    const section = root.querySelector('revogr-data') as HTMLElement;
    section.replaceWith(section.cloneNode(true));
    vi.advanceTimersByTime(3_000);
    expect(log).toEqual(['R0=75', 'click R4']);
    dispose();
  });

  it('the button is released outside the table: the release follows the click, the selection does not stay on the pointer', () => {
    const { press, mouse, log, dispose } = table();
    const released: string[] = [];
    const note = (event: Event): void => { released.push(`${log.at(-1) ?? 'nothing yet'} / ${(event.target as Element).nodeName}`); };
    press('7', '5');
    mouse('mousedown', 4);
    document.body.dispatchEvent(new MouseEvent('mouseup', { bubbles: true, cancelable: true }));
    document.addEventListener('mouseup', note);
    vi.advanceTimersByTime(3_000);
    document.removeEventListener('mouseup', note);
    expect(released).toEqual(['click R4 / BODY']);
    dispose();
  });

  it('a refused value: the field closes, nothing is saved, the click is carried out', () => {
    const { press, mouse, log, dispose } = table({ refuses: true });
    press('a', 'b');
    mouse('mousedown', 4);
    vi.advanceTimersByTime(3_000);
    expect(log).toEqual(['refused ab', 'click R4']);
    dispose();
  });

  it('a click on a column header: the field has the whole value at that moment', () => {
    const { press, root, dispose } = table();
    const header = root.appendChild(document.createElement('div'));
    header.className = 'rgHeaderCell';
    press('7', '5');
    header.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
    expect(root.querySelector('input')?.value).toBe('75');
    dispose();
  });

  it('the table is closed while characters wait: it is said', () => {
    const { press, lost, dispose } = table();
    press('7', '5');
    dispose();
    expect(lost).toHaveBeenCalledTimes(1);
  });

  it('nothing was typed: a click does not wait', () => {
    const { press, mouse, log, dispose } = table();
    press('ArrowDown');
    vi.advanceTimersByTime(500);
    press('Enter');
    mouse('mousedown', 4);
    expect(log.at(-1)).toBe('click R4');
    dispose();
  });
});

/** fx-paste-right-after-enter: a paste stands in the queue of the keys, in its place; the real grid - `pasteAfterKeyLive.spec.ts`. */
describe('a paste right after a key', () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); document.body.replaceChildren(); });

  interface Paste { readonly text: string; readonly at: number }
  function stand(lingering = false): { grid: Grid; pasted: Paste[]; refused: ReturnType<typeof vi.fn>; paste: (text: string, target?: Element) => boolean } {
    const grid = mountGrid(4, 0, true, lingering, { revoEvents: true });
    const pasted: Paste[] = [];
    const refused = vi.fn();
    // The selection of the page is noted by a listener that stands after the gate, as in `DocumentGrid`.
    let at = 0;
    grid.container.addEventListener('focuscell', () => { at += 1; });
    // As in `DocumentGrid`: whether a paste on the page itself is meant for the grid is decided by `bodyPaste.ts`.
    installBodyPasteRedirect(grid.container, () => undefined, () => true);
    installPasteQueue(grid.container, (text) => { pasted.push({ text, at }); }, refused);

    return {
      grid, pasted, refused,
      paste: (text, target = document.activeElement ?? document.body) => {
        const event = new Event('paste', { bubbles: true, cancelable: true });
        Object.defineProperty(event, 'clipboardData', { value: { getData: () => text } });

        return target.dispatchEvent(event);
      },
    };
  }

  it.each([0, 20, 60, 100])('typed, Enter, %d ms, Ctrl+V: into the next cell, the typed value stays', (delay) => {
    for (const lingering of [false, true]) {
      const { grid, pasted, paste } = stand(lingering);
      grid.press('7');
      grid.press('Enter');
      vi.advanceTimersByTime(delay);
      const went = paste('42');
      if (went) pasted.push({ text: '42', at: 1 }); // the window is over: the grid's own paste, into the cell of now
      vi.advanceTimersByTime(2_000);
      expect(grid.values[0], `lingering ${String(lingering)}`).toBe('7');
      expect(pasted, `lingering ${String(lingering)}`).toEqual([{ text: '42', at: 1 }]);
      grid.dispose();
      document.body.replaceChildren();
    }
  });

  it('a paste on the closing editor of the cell before is not the business of its field', () => {
    const { grid, pasted, paste } = stand(true);
    grid.press('7');
    vi.advanceTimersByTime(20);
    const field = document.querySelector('.edit-input-wrapper input') as HTMLInputElement;
    grid.press('Enter');
    vi.advanceTimersByTime(20);
    expect(paste('42', field)).toBe(false);
    vi.advanceTimersByTime(2_000);
    expect(field.value).toBe('7');
    expect(pasted).toEqual([{ text: '42', at: 1 }]);
    grid.dispose();
  });

  it('keys typed after the paste come after it', () => {
    const { grid, pasted, paste } = stand();
    grid.press('7');
    grid.press('Enter');
    paste('42');
    grid.press('ArrowDown');
    grid.press('9');
    grid.press('Enter');
    vi.advanceTimersByTime(3_000);
    expect(pasted).toEqual([{ text: '42', at: 1 }]);
    expect(grid.values).toEqual(['7', '', '9', '']);
    grid.dispose();
  });

  it('typed and pasted at once: the paste goes into the field that is opening, one line', () => {
    const { grid, pasted, paste } = stand();
    grid.press('7');
    paste('42\r\n');
    grid.press('Enter');
    vi.advanceTimersByTime(2_000);
    expect(pasted).toEqual([]);
    expect(grid.values[0]).toBe('742');
    grid.dispose();
  });

  /** The last row (or column): the grid takes no step from there, whatever the key. */
  function edge(): ReturnType<typeof stand> {
    const one = stand();
    for (let i = 0; i < 3; i += 1) { one.grid.press('ArrowDown'); vi.advanceTimersByTime(300); }
    one.grid.container.addEventListener('focuscell', (event) => { if (!(event as CustomEvent).detail) event.stopImmediatePropagation(); }, true);
    one.grid.press('7');
    vi.advanceTimersByTime(20);

    return one;
  }

  it.each([
    ['Enter', ['Enter']],
    ['an arrow out of the typed cell', ['ArrowDown']],
    ['Enter, then an arrow', ['Enter', 'ArrowDown']],
    ['Enter, then Shift', ['Enter', 'Shift']],
    ['Enter, an arrow, another arrow', ['Enter', 'ArrowDown', 'ArrowRight']],
  ])('at the edge of the table, %s: nothing is pasted over the typed value, and it is said', (_name, keys) => {
    for (const gap of [0, 60]) {
      const { grid, pasted, refused, paste } = edge();
      for (const key of keys) { grid.press(key); vi.advanceTimersByTime(gap); }
      paste('42');
      vi.advanceTimersByTime(2_000);
      expect(pasted, `gap ${String(gap)}`).toEqual([]);
      expect(refused).toHaveBeenCalledTimes(1);
      expect(refused).toHaveBeenCalledWith('nowhere');
      expect(grid.values[3]).toBe('7');
      grid.dispose();
      document.body.replaceChildren();
    }
  });

  it('Tab in the last column leaves the field open: it is closed, nothing is put into it, and it is said', () => {
    for (const gap of [0, 100, 400]) {
      const { grid, pasted, refused, paste } = stand();
      grid.press('7');
      vi.advanceTimersByTime(20);
      grid.press('Tab'); // the model takes no step here, as the grid in its last column
      vi.advanceTimersByTime(gap);
      const went = paste('42');
      vi.advanceTimersByTime(2_000);
      expect(document.querySelector('.edit-input-wrapper'), `gap ${String(gap)}`).toBeNull();
      expect(grid.values[0]).toBe('7');
      expect(pasted).toEqual([]);
      // Once the window is over the selection is seen on that very cell: a paste is an ordinary one.
      expect(went ? [] : refused.mock.calls, `gap ${String(gap)}`).toEqual(gap === 400 ? [] : [['nowhere']]);
      expect(went).toBe(gap === 400);
      grid.dispose();
      document.body.replaceChildren();
    }
  });

  it('at the edge, but a cell was clicked in between: the paste goes there', () => {
    const { grid, pasted, refused, paste } = edge();
    const other = document.createElement('div');
    other.className = 'rgCell';
    grid.container.appendChild(other);
    grid.press('Enter');
    other.dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
    grid.container.dispatchEvent(new CustomEvent('focuscell', { bubbles: true, detail: { focus: {} } }));
    paste('42');
    vi.advanceTimersByTime(2_000);
    expect(refused).not.toHaveBeenCalled();
    expect(pasted.map((one) => one.text)).toEqual(['42']);
    grid.dispose();
  });

  it('Shift+Insert reaches the browser (it makes the paste), and so does Shift alone', () => {
    const { grid } = stand();
    grid.press('7');
    grid.press('Enter');
    for (const key of ['Shift', 'Insert']) {
      const event = new KeyboardEvent('keydown', { key, shiftKey: true, bubbles: true, cancelable: true });
      (document.activeElement ?? document.body).dispatchEvent(event);
      expect(event.defaultPrevented, key).toBe(false);
    }
    grid.dispose();
  });

  it.each(['a dialog is open', 'the focus is on a button elsewhere', 'the table is hidden'])('a paste on the page itself while %s is not for the grid', (what) => {
    const { grid, pasted, paste } = stand();
    grid.press('7');
    grid.press('Enter');
    vi.advanceTimersByTime(20);
    const extra = document.createElement(what === 'a dialog is open' ? 'div' : 'button');
    if (what === 'a dialog is open') extra.setAttribute('role', 'dialog');
    document.body.appendChild(extra);
    if (what === 'the focus is on a button elsewhere') extra.focus();
    if (what === 'the table is hidden') { grid.container.style.display = 'none'; Object.defineProperty(grid.container, 'checkVisibility', { value: () => false }); }
    expect(paste('42', document.body)).toBe(true);
    vi.advanceTimersByTime(2_000);
    expect(pasted).toEqual([]);
    grid.dispose();
  });

  it('an open list or date field takes no text: said so, and not «no next cell»', () => {
    const { grid, pasted, refused, paste } = stand();
    grid.press('7');
    const field = document.querySelector('.edit-input-wrapper input') as HTMLInputElement;
    field.type = 'date';
    paste('42');
    vi.advanceTimersByTime(2_000);
    expect(pasted).toEqual([]);
    expect(refused).toHaveBeenCalledWith('field');
    grid.dispose();
  });

  it('the table is closed while a paste waits: it is said', () => {
    const { grid, refused, paste } = stand();
    grid.press('7');
    grid.press('Enter');
    paste('42');
    grid.dispose();
    expect(refused).toHaveBeenCalledWith('closed');
  });

  it('no window is open: the paste is left alone', () => {
    const { grid, pasted, paste } = stand();
    vi.advanceTimersByTime(500);
    expect(paste('42')).toBe(true);
    expect(pasted).toEqual([]);
    grid.dispose();
  });
});

describe('F65: keys typed right after a double click', () => {
  beforeEach(() => void vi.useFakeTimers());
  afterEach(() => {
    vi.useRealTimers();
    document.body.innerHTML = '';
  });

  it.each([0, 50, 150])('the field takes the focus 120 ms after it is drawn, keys after %i ms: all of them are in the value', (gapMs) => {
    const grid = mountGrid(3, 0, true, false, { revoEvents: true, openFocusMs: 120 });
    grid.values[0] = '11';
    grid.doubleClick();
    vi.advanceTimersByTime(gapMs);
    type(grid, ['7', '8', 'Enter'], 0);

    expect(grid.values).toEqual(['1178', '', '']);
    grid.dispose();
  });

  it('a window of the page opens instead of the editor: keys typed before it has the focus do not go to the cell behind it', () => {
    const grid = mountGrid(3, 0, true, false, { revoEvents: true });
    const lost = vi.fn();
    grid.dispose();
    const dispose = installKeyCommitGate(grid.container, lost);
    grid.container.dispatchEvent(new CustomEvent('setedit', { bubbles: true }));
    document.body.insertAdjacentHTML('beforeend', '<div role="dialog"></div>');
    type(grid, ['7', 'Enter'], 0);

    expect(grid.values).toEqual(['', '', '']);
    expect(grid.container.querySelector('.edit-input-wrapper')).toBeNull();
    expect(lost).toHaveBeenCalledExactlyOnceWith('late');
    dispose();
  });

  /** F86: the part of the page with that window comes over a slow network later than the longest wait of the keys. */
  it.each([
    { keys: ['7', 'Enter'], told: 1 },
    { keys: ['ArrowDown', '5', 'Enter'], told: 1 },
    { keys: ['ArrowDown'], told: 0 },
  ])('the window was asked for and is not drawn yet: $keys go to no cell, what was typed is told $told time(s)', ({ keys, told }) => {
    const grid = mountGrid(3, 0, true, false, { revoEvents: true });
    const lost = vi.fn();
    const moved = vi.fn();
    grid.dispose();
    const dispose = installKeyCommitGate(grid.container, lost);
    grid.container.addEventListener('focuscell', moved);
    requestCellSplit({ documentId: 1, periodKey: 202603, tableInstanceId: 2, tableDefId: 3, sheetCopyId: null, rowKey: 'r', columnCode: 'C' });
    grid.container.dispatchEvent(new CustomEvent('setedit', { bubbles: true }));
    type(grid, keys, 0);
    vi.advanceTimersByTime(5000);

    expect(grid.values).toEqual(['', '', '']);
    expect(moved).not.toHaveBeenCalled();
    expect(lost).toHaveBeenCalledTimes(told);
    closeCellSplit();
    dispose();
  });

  /** F255: the keys behind the window were let go into the next cell when the person closed it at once. */
  it.each([
    { at: 0, closeAt: 500 },
    // Longer than the longest wait of the keys, and the part of the page with the window is still loading.
    { at: 2500, closeAt: null },
  ])('the window was asked for: keys typed $at ms later go to no cell, also when it is closed at $closeAt', ({ at, closeAt }) => {
    const grid = mountGrid(3, 0, true, false, { revoEvents: true });
    const lost = vi.fn();
    grid.dispose();
    const dispose = installKeyCommitGate(grid.container, lost);
    requestCellSplit({ documentId: 1, periodKey: 202603, tableInstanceId: 2, tableDefId: 3, sheetCopyId: null, rowKey: 'r', columnCode: 'C' });
    grid.container.dispatchEvent(new CustomEvent('setedit', { bubbles: true }));
    vi.advanceTimersByTime(at);
    // At the pace of a person: one message for all of it.
    for (const key of ['ArrowDown', '5', '6', 'Enter']) {
      grid.press(key);
      vi.advanceTimersByTime(80);
    }
    vi.advanceTimersByTime(180);
    if (closeAt !== null) closeCellSplit();
    vi.advanceTimersByTime(20_000);

    expect(grid.values).toEqual(['', '', '']);
    expect(lost).toHaveBeenCalledTimes(1);
    closeCellSplit();
    dispose();
  });

  /** F255: which months two permits share comes later than the longest wait of the keys: they went to the next cell. */
  it.each([
    { shared: true, keys: ['ArrowDown', '5', 'Enter'], values: ['', '', ''], told: 1 },
    { shared: false, keys: ['7', 'Enter'], values: ['7', '', ''], told: 0 },
  ])('it is not known yet whether the month is shared ($shared): $keys wait for the answer', async ({ shared, keys, values, told }) => {
    const grid = mountGrid(3, 0, true, false, { revoEvents: true });
    const lost = vi.fn();
    grid.dispose();
    const dispose = installKeyCommitGate(grid.container, lost);
    const revo = Object.assign(grid.container, {
      getFocused: () => Promise.resolve({ model: {}, column: { prop: 'C' } }),
      setCellEdit: () => {
        grid.doubleClick();

        return Promise.resolve();
      },
    });
    let known = false;
    const openSplit = (): boolean => {
      if (known && shared) requestCellSplit({ documentId: 1, periodKey: 202603, tableInstanceId: 2, tableDefId: 3, sheetCopyId: null, rowKey: 'r', columnCode: 'C' });

      return known && shared;
    };
    const hook = renderHook(({ unknown }) => useEditAfterMarks(unknown, () => true, openSplit, () => 'r'), { initialProps: { unknown: true } });
    revo.addEventListener('beforeeditstart', (event) => hook.result.current(event as CustomEvent), { once: true });
    revo.dispatchEvent(new CustomEvent('beforeeditstart', { cancelable: true, detail: { prop: 'C', model: {}, rowIndex: 0 } }));
    revo.dispatchEvent(new CustomEvent('setedit', { bubbles: true }));
    for (const key of keys) grid.press(key);
    await vi.advanceTimersByTimeAsync(1900);
    expect(grid.values, 'nothing before the answer').toEqual(['', '', '']);
    known = true;
    hook.rerender({ unknown: false });
    await vi.advanceTimersByTimeAsync(5000);

    expect(grid.values).toEqual(values);
    expect(lost).toHaveBeenCalledTimes(told);
    hook.unmount();
    closeCellSplit();
    dispose();
  });

  it('Esc typed as early closes the editor and changes nothing', () => {
    const grid = mountGrid(3, 0, true, false, { revoEvents: true, openFocusMs: 120 });
    grid.values[0] = '11';
    grid.doubleClick();
    type(grid, ['7', 'Escape'], 0);

    expect(grid.values).toEqual(['11', '', '']);
    expect(grid.container.querySelector('.edit-input-wrapper')).toBeNull();
    grid.dispose();
  });
});
