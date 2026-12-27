import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createDebouncer } from '../autosave';
import { registerUnloadFlush } from '../documentPending';

/**
 * Autosave (`B-35`, `#38`).
 *
 * ⛔ Before the fix `useCellPatch.ts` PROMISED in a comment a ~500 ms debounce and
 * saving before the tab closes - and no mechanism existed. These tests
 * prove behavior, not the fact of a call: a fake timer and a
 * `beforeunload` event, without mounting the grid.
 */

describe('Дебаунс автозбереження', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('спрацьовує через 500 мс тиші після ОСТАННЬОГО виклику trigger', () => {
    const callback = vi.fn();
    const debouncer = createDebouncer(callback);

    debouncer.trigger();
    vi.advanceTimersByTime(300);
    // ⚠ A second edit RESTARTS the quiet window: without this the test would have proven
    // throttling, not debounce - and these are two different mechanisms with different risk
    // (throttling saves half-edits, debounce does not).
    debouncer.trigger();
    vi.advanceTimersByTime(300);

    expect(callback).not.toHaveBeenCalled();

    vi.advanceTimersByTime(200);

    expect(callback).toHaveBeenCalledTimes(1);
  });

  it('без жодного виклику trigger нічого не зберігає', () => {
    const callback = vi.fn();
    createDebouncer(callback);

    vi.advanceTimersByTime(5000);

    expect(callback).not.toHaveBeenCalled();
  });

  it('cancel знімає заплановане збереження', () => {
    const callback = vi.fn();
    const debouncer = createDebouncer(callback);

    debouncer.trigger();
    debouncer.cancel();
    vi.advanceTimersByTime(5000);

    expect(callback).not.toHaveBeenCalled();
  });
});

describe('Збереження перед закриттям вкладки (beforeunload)', () => {
  it('незбережені правки надсилаються перед вивантаженням сторінки', () => {
    // ⛔ D-134: WITHOUT the fix there is no `beforeunload` listener here at all
    // - `flush` is never called, and this `expect` fails with
    // "expected spy to be called once, but got 0 calls": the right reason,
    // not a stand error.
    const flush = vi.fn();
    const unregister = registerUnloadFlush(() => true, flush);

    window.dispatchEvent(new Event('beforeunload'));

    expect(flush).toHaveBeenCalledTimes(1);

    unregister();
  });

  it('без незбережених правок нічого не надсилає', () => {
    const flush = vi.fn();
    const unregister = registerUnloadFlush(() => false, flush);

    window.dispatchEvent(new Event('beforeunload'));

    expect(flush).not.toHaveBeenCalled();

    unregister();
  });

  it('відписка знімає слухача — подія після неї нічого не робить', () => {
    const flush = vi.fn();
    const unregister = registerUnloadFlush(() => true, flush);

    unregister();
    window.dispatchEvent(new Event('beforeunload'));

    expect(flush).not.toHaveBeenCalled();
  });

  it('не показує діалог підтвердження виходу', () => {
    // ⚠ The goal is to remove the NEED to ask the operator, not to replace explicit
    // saving with a warning that is habitually closed without reading.
    const event = new Event('beforeunload', { cancelable: true });
    const preventDefault = vi.spyOn(event, 'preventDefault');

    const unregister = registerUnloadFlush(() => true, vi.fn());
    window.dispatchEvent(event);
    unregister();

    expect(preventDefault).not.toHaveBeenCalled();
  });
});
