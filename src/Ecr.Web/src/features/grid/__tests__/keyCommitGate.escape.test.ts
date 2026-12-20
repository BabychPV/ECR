import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { installKeyCommitGate } from '../keyCommitGate';

/**
 * ⛔ integ-fx-grid-freshness AC-4 (tester A-15; the same case was seen by agent b51 in CI — `issuesFresh.spec.ts`): Enter → input →
 * Esc → input → Enter — the editor stayed open and blocked clicks.
 *
 * RevoGrid 4.11 model (as in `keyCommitGate.test.ts`, but with the keyboard listener on the DOCUMENT, as in the library): outside
 * the editor Enter/a character opens the editor, whose field gets focus only after ~30 ms; in edit mode the keys do not
 * belong to the grid — Enter/Esc is handled by the field itself. Esc removes the field together with focus: DOM focus moves to `<body>`.
 */
const OpenFocusMs = 30;

function mount(): { values: string[]; editorOpen: () => boolean; press: (key: string) => void; dispose: () => void } {
  const container = document.createElement('div');
  const overlay = document.createElement('revogr-overlay-selection');
  const holder = document.createElement('div');
  holder.tabIndex = 0;
  overlay.appendChild(holder);
  container.appendChild(overlay);
  document.body.appendChild(container);
  const values = [''];
  let editor: HTMLInputElement | null = null;

  const open = (initial: string): void => {
    const wrapper = document.createElement('div');
    wrapper.className = 'edit-input-wrapper';
    const input = document.createElement('input');
    input.value = initial;
    input.addEventListener('keydown', (event) => {
      // Field keys do not reach the grid (in the library — edit mode).
      event.stopPropagation();
      if (event.key === 'Enter') {
        values[0] = input.value;
        wrapper.remove();
        editor = null;
        holder.focus();
      } else if (event.key === 'Escape') {
        wrapper.remove();
        editor = null;
      }
    });
    wrapper.appendChild(input);
    overlay.appendChild(wrapper);
    editor = input;
    container.dispatchEvent(new CustomEvent('setedit', { bubbles: true }));
    setTimeout(() => input.focus(), OpenFocusMs);
  };

  const onDocumentKey = (event: KeyboardEvent): void => {
    if (event.defaultPrevented || editor !== null) return;
    if (event.key === 'Enter') open(values[0] ?? '');
    else if (event.key.length === 1) open(event.key);
  };
  document.addEventListener('keydown', onDocumentKey);
  holder.focus();
  const dispose = installKeyCommitGate(container);

  const press = (key: string): void => {
    const target: EventTarget = document.activeElement ?? document.body;
    const event = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true });
    target.dispatchEvent(event);
    if (!event.defaultPrevented && target instanceof HTMLInputElement && key.length === 1) target.value += key;
  };

  return {
    values,
    editorOpen: () => container.querySelector('.edit-input-wrapper') !== null,
    press,
    dispose: () => {
      dispose();
      document.removeEventListener('keydown', onDocumentKey);
    },
  };
}

describe('keyCommitGate: Enter → ввід → Esc → ввід → Enter', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
    document.body.innerHTML = '';
  });

  it('після Esc фокус на <body>: другий ввід і Enter зберігають значення, редактор закривається', () => {
    const grid = mount();

    grid.press('Enter');
    vi.advanceTimersByTime(100);
    grid.press('5');
    vi.advanceTimersByTime(100);
    grid.press('Escape');
    vi.advanceTimersByTime(100);
    expect(document.activeElement).toBe(document.body);

    grid.press('7');
    grid.press('Enter');
    vi.advanceTimersByTime(2000);

    expect(grid.editorOpen()).toBe(false);
    expect(grid.values[0]).toBe('7');
    grid.dispose();
  });
});
