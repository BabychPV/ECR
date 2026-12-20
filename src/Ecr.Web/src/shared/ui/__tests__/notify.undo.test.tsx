import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { act, render, screen, cleanup, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { Notifications, notifications } from '@mantine/notifications';
import { showUndo } from '@/shared/ui/notify';

/**
 * A toast with an "undo" action (directive №15, §2, Layer 2: `notify.undo(message,
 * onUndo, ms = 8000)`; rule `L7`).
 *
 * ⛔ What exactly is proven here and why from both sides:
 *   • "undo" pressed → `onUndo` called, promise `true`;
 *   • window elapsed → `onUndo` NOT called, promise `false`.
 * Half of this proof without the other is worth nothing: a component that calls
 * `onUndo` always, and a component that never calls it, would each pass
 * exactly one half.
 *
 * ⚠ Both mechanisms from the directive ("after the timer expires" and "immediately with
 * compensation") rest on ONE fact - WHAT the promise returns;
 * so it is checked here by value, not by the fact of resolution.
 */
function mount(): void {
  render(
    <MantineProvider>
      <Notifications />
    </MantineProvider>,
  );
}

beforeEach(() => {
  notifications.cleanQueue();
  notifications.clean();
});

afterEach(() => {
  vi.useRealTimers();
  cleanup();
});

describe('showUndo: натиснута дія «назад»', () => {
  it('кличе onUndo рівно раз і розв’язує обіцянку значенням true', async () => {
    const onUndo = vi.fn();
    mount();

    let result: boolean | undefined;

    await act(async () => {
      // ⚠ The window is deliberately long: this test is about the PRESS, and the timer must not
      // be able to interfere with its result.
      void showUndo('Аркуш видалено.', onUndo, 100_000).then((value) => {
        result = value;
      });
    });

    expect(screen.getByText('Аркуш видалено.')).toBeDefined();

    await act(async () => {
      screen.getByRole('button', { name: 'Undo' }).click();
    });

    expect(onUndo).toHaveBeenCalledOnce();
    expect(result).toBe(true);

    /*
     * The toast disappears after cancelling: the decision window is closed.
     *
     * ✎ There was a synchronous `expect(...).toBeNull()` right after the click, and
     * it was GREEN locally, but on the CI runner it gave
     * `expected <p …(3)></p> to be null`. The cause is not the product: `notifications
     * .hide()` removes the toast via an EXIT TRANSITION, i.e. the node lives a frame or two
     * after the call. Locally it managed to disappear inside the same
     * `act()`, on a slower machine - it did not.
     *
     * ⛔ The assertion is NOT weakened: the toast must still disappear, and
     * `autoClose: 100_000` rules out a green from "collapsed by itself on the timer".
     * Only what is checked changed: the PROMISE ("disappears"), not
     * an undocumented moment ("disappears within one synchronous flush").
     */
    await waitFor(() => expect(screen.queryByText('Аркуш видалено.')).toBeNull());
  });

  it('кнопка «назад» має доступне ім’я, як і хрестик поруч', async () => {
    mount();

    await act(async () => {
      void showUndo('Аркуш видалено.', vi.fn(), 100_000);
    });

    expect(screen.getByRole('button', { name: 'Undo' })).toBeDefined();

    // ⚠ The same cross as on the other toasts (`notify.test.tsx`, F8):
    // adding the "undo" action had no right to lose it.
    expect(screen.getByRole('button', { name: 'Close notification' })).toBeDefined();
  });

  it('підпис дії задається параметром — літерал лише за замовчуванням', async () => {
    mount();

    await act(async () => {
      void showUndo('Аркуш видалено.', vi.fn(), 100_000, 'Повернути');
    });

    expect(screen.getByRole('button', { name: 'Повернути' })).toBeDefined();
    expect(screen.queryByRole('button', { name: 'Undo' })).toBeNull();
  });

  it('закритий хрестиком тост — це відповідь «ні»: onUndo не кличеться', async () => {
    const onUndo = vi.fn();
    mount();

    let result: boolean | undefined;

    await act(async () => {
      void showUndo('Аркуш видалено.', onUndo, 100_000).then((value) => {
        result = value;
      });
    });

    await act(async () => {
      screen.getByRole('button', { name: 'Close notification' }).click();
    });

    expect(onUndo).not.toHaveBeenCalled();
    expect(result).toBe(false);
  });
});

/**
 * ⛔ The other side of the proof. Rendering is deliberately not needed here: the promise is a contract
 * of the FUNCTION, and it must not depend on whether
 * `<Notifications />` is mounted (the screen may already have been unmounted when the window elapsed).
 */
describe('showUndo: вікно збігло', () => {
  it('onUndo не викликається, обіцянка — false', async () => {
    vi.useFakeTimers();

    const onUndo = vi.fn();
    const settled = vi.fn();

    void showUndo('Аркуш видалено.', onUndo, 1000).then(settled);

    await vi.advanceTimersByTimeAsync(1000);

    expect(onUndo).not.toHaveBeenCalled();
    expect(settled).toHaveBeenCalledWith(false);
  });

  /**
   * ⛔ This exact number from the directive - 8000, and it is checked by a BOUNDARY, not by
   * reading the constant. Mutation proof from both sides: decrease the default (4000)
   * - the first check fails (the promise resolved before 8 s); increase it
   * (12000) - the second fails (at 8 s it had not yet resolved). Remove the default
   * entirely - `ms` becomes `undefined`, `setTimeout` fires immediately, and the
   * first fails again.
   */
  it('вікно за замовчуванням — рівно 8000 мс', async () => {
    vi.useFakeTimers();

    const settled = vi.fn();

    void showUndo('Аркуш видалено.', vi.fn()).then(settled);

    await vi.advanceTimersByTimeAsync(7999);
    expect(settled).not.toHaveBeenCalled();

    await vi.advanceTimersByTimeAsync(1);
    expect(settled).toHaveBeenCalledWith(false);
  });

  it('обіцянка розв’язується один раз: тост, що збіг, уже не змінює відповіді', async () => {
    vi.useFakeTimers();

    const onUndo = vi.fn();
    const settled = vi.fn();

    void showUndo('Аркуш видалено.', onUndo, 1000).then(settled);

    await vi.advanceTimersByTimeAsync(5000);

    // ⚠ Five seconds is five firings if the timer were cyclic, and
    // at least two close paths (its own timer plus Mantine's `autoClose`).
    // The answer must remain ONE.
    expect(settled).toHaveBeenCalledTimes(1);
    expect(onUndo).not.toHaveBeenCalled();
  });
});
