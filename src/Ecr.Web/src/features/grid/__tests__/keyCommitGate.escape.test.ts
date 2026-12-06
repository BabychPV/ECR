import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { installKeyCommitGate } from '../keyCommitGate';

/**
 * ⛔ integ-fx-grid-freshness AC-4 (тестер A-15; той самий випадок бачив агент b51 у CI — `issuesFresh.spec.ts`): Enter → ввід →
 * Esc → ввід → Enter — редактор лишився відкритим і блокував кліки.
 *
 * Модель RevoGrid 4.11 (як у `keyCommitGate.test.ts`, але зі слухачем клавіатури на ДОКУМЕНТІ, як у бібліотеки): поза
 * редактором Enter/символ відкриває редактор, поле якого отримує фокус лише за ~30 мс; у режимі редагування клавіші сітці
 * не належать — Enter/Esc обробляє саме поле. Esc прибирає поле разом із фокусом: DOM-фокус переходить на `<body>`.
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
      // Клавіші поля до сітки не доходять (у бібліотеки — режим редагування).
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
