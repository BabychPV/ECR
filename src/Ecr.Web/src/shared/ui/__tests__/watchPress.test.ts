import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { watchPress, type PressWatch } from '../watchPress';

/** F397: a tab pressed while the page around it still changes. jsdom gives no click of its own: a test sends the one a browser would. */
describe('watchPress', () => {
  let strip: HTMLElement;
  let tab: HTMLButtonElement;
  let other: HTMLButtonElement;
  let watch: PressWatch | undefined;
  const opened = vi.fn();
  const released = vi.fn();

  const pointer = (type: string, target: EventTarget, x = 10, y = 10, button = 0): void => {
    target.dispatchEvent(new MouseEvent(type, { bubbles: true, clientX: x, clientY: y, button }));
  };

  beforeEach(() => {
    vi.useFakeTimers();
    opened.mockClear();
    released.mockClear();
    document.body.innerHTML = '<div id="strip"><button id="tab"><span>Sheet</span></button><button id="other">Other</button></div><main>grid</main>';
    strip = document.getElementById('strip') as HTMLElement;
    tab = document.getElementById('tab') as HTMLButtonElement;
    other = document.getElementById('other') as HTMLButtonElement;
    tab.addEventListener('click', () => opened('tab'));
    other.addEventListener('click', () => opened('other'));
  });

  afterEach(() => {
    watch?.stop();
    vi.useRealTimers();
  });

  it.each(['main', '#other'])('the tab has slid away and the release falls on %s: the pressed tab opens, before what waits for the end', (under) => {
    watch = watchPress(strip, () => released(opened.mock.calls.length), true);
    pointer('pointerdown', tab.firstElementChild as Element);
    pointer('pointerup', document.querySelector(under) as Element, 12, 11);
    expect(watch.down()).toBe(true);
    vi.runAllTimers();

    expect(opened.mock.calls).toEqual([['tab']]);
    expect(released.mock.calls).toEqual([[1]]);
    expect(watch.down()).toBe(false);
  });

  it('the click has come by itself: no second one', () => {
    watch = watchPress(strip, released, true);
    pointer('pointerdown', tab);
    pointer('pointerup', tab);
    tab.click();
    vi.runAllTimers();

    expect(opened).toHaveBeenCalledTimes(1);
  });

  it.each([
    ['dragged away', 'pointerup', 60, 0],
    ['cancelled by a scroll of the finger', 'pointercancel', 10, 0],
    ['another button of the mouse', 'pointerup', 10, 2],
  ])('no click: %s', (_, end, x, button) => {
    watch = watchPress(strip, released, true);
    pointer('pointerdown', tab, 10, 10, button);
    pointer(end, document.querySelector('main') as Element, x, 10, button);
    vi.runAllTimers();

    expect(opened).not.toHaveBeenCalled();
    expect(released).toHaveBeenCalledTimes(1);
  });

  it('without `keepClick` it only tells the end', () => {
    watch = watchPress(strip, released);
    pointer('pointerdown', tab);
    pointer('pointerup', document.querySelector('main') as Element);
    vi.runAllTimers();

    expect(opened).not.toHaveBeenCalled();
    expect(released).toHaveBeenCalledTimes(1);
  });
});
