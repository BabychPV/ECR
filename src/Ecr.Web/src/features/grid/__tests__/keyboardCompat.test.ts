import { describe, expect, it } from 'vitest';
import { installEnterKeyCompat, isEnterKeyEvent } from '../keyboardCompat';

/**
 * Finding 1 (Critical, Stage 1): Enter did not confirm an edit in the cell —
 * the value was silently lost on navigating away, while Tab confirmed and
 * autosaved at once.
 *
 * ⛔ Root cause, proven with a live RevoGrid in a browser (Chrome DevTools Protocol,
 * a synthetic event without a modern `KeyboardEvent.key`): RevoGrid's built-in text
 * editor recognizes Enter ONLY by the strict comparison
 * `event.key === 'Enter'`, with no fallback to legacy `keyCode`/`which`
 * — input sources outside the standard keyboard (data-collection terminals,
 * scanner keyboard emulators, some RDP/Citrix proxies) traditionally
 * fill ONLY the numeric code. `keyboardCompat.ts` adds `key` EARLIER than
 * RevoGrid manages to read it.
 *
 * ⚠ RevoGrid is NOT mounted in these tests (as in `DocumentGrid.a11y-status.test.tsx`
 * — a real web component in jsdom only gets in the way): the pure
 * predicate and the DOM normalization mechanism itself are verified (a real `<input>` + a real
 * `KeyboardEvent`, without React and without RevoGrid).
 */

describe('isEnterKeyEvent — розпізнавання Enter без сучасного `key`', () => {
  it('сучасний `key === "Enter"` — Enter', () => {
    expect(isEnterKeyEvent({ key: 'Enter' })).toBe(true);
  });

  it('порожній `key`, legacy `keyCode === 13` — теж Enter', () => {
    expect(isEnterKeyEvent({ key: '', keyCode: 13 })).toBe(true);
  });

  it('порожній `key`, legacy `which === 13` — теж Enter', () => {
    expect(isEnterKeyEvent({ key: '', which: 13 })).toBe(true);
  });

  it('порожній `key` без жодного legacy-коду — НЕ Enter (немає підстави вгадувати)', () => {
    expect(isEnterKeyEvent({ key: '' })).toBe(false);
  });

  it('заповнений `key`, який НЕ "Enter" (наприклад, "Tab") — НЕ Enter, навіть якщо keyCode=13', () => {
    // ⚠ The legacy code is considered ONLY when the modern field is absent: if
    // the input source explicitly named the key otherwise, we trust it.
    expect(isEnterKeyEvent({ key: 'Tab', keyCode: 13 })).toBe(false);
  });

  it('legacy-код Tab (9) без сучасного `key` — НЕ Enter', () => {
    expect(isEnterKeyEvent({ key: '', keyCode: 9 })).toBe(false);
  });
});

describe('installEnterKeyCompat — нормалізація на реальному DOM (Finding 1)', () => {
  function mount(): { container: HTMLDivElement; input: HTMLInputElement } {
    const container = document.createElement('div');
    const input = document.createElement('input');
    container.appendChild(input);
    document.body.appendChild(container);
    return { container, input };
  }

  it('малформована подія Enter (порожній key, keyCode=13) доходить до `<input>` вже з key="Enter"', () => {
    const { container, input } = mount();
    const unregister = installEnterKeyCompat(container);

    const seen: string[] = [];
    input.addEventListener('keydown', (event) => seen.push(event.key));

    const event = new KeyboardEvent('keydown', { key: '', bubbles: true, cancelable: true });
    Object.defineProperty(event, 'keyCode', { value: 13, configurable: true });
    input.dispatchEvent(event);

    // ⛔ This is the proof of Finding 1: WITHOUT normalization the `<input>` (and hence the
    // RevoGrid editor inside it) sees `key === ''` — exactly what the library's `isEnterKeyValue`
    // silently does nothing on, and the typed input
    // is lost. With normalization the same `<input>` sees an ordinary Enter.
    expect(seen).toEqual(['Enter']);

    unregister();
    container.remove();
  });

  it('справжній Tab (key="Tab") не підмінюється на Enter', () => {
    const { container, input } = mount();
    const unregister = installEnterKeyCompat(container);

    const seen: string[] = [];
    input.addEventListener('keydown', (event) => seen.push(event.key));

    const event = new KeyboardEvent('keydown', { key: 'Tab', bubbles: true, cancelable: true });
    input.dispatchEvent(event);

    expect(seen).toEqual(['Tab']);

    unregister();
    container.remove();
  });

  it('справжній Enter (key="Enter") проходить без змін', () => {
    const { container, input } = mount();
    const unregister = installEnterKeyCompat(container);

    const seen: string[] = [];
    input.addEventListener('keydown', (event) => seen.push(event.key));

    const event = new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true });
    input.dispatchEvent(event);

    expect(seen).toEqual(['Enter']);

    unregister();
    container.remove();
  });

  it('відписка знімає нормалізацію — подія після неї доходить непоміненою', () => {
    const { container, input } = mount();
    const unregister = installEnterKeyCompat(container);
    unregister();

    const seen: string[] = [];
    input.addEventListener('keydown', (event) => seen.push(event.key));

    const event = new KeyboardEvent('keydown', { key: '', bubbles: true, cancelable: true });
    Object.defineProperty(event, 'keyCode', { value: 13, configurable: true });
    input.dispatchEvent(event);

    expect(seen).toEqual(['']);

    container.remove();
  });
});
