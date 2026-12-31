/** After the end of a press, in ms: the click of a finger comes a little later than the release. */
const ClickComes = 100;
/** A pointer that has gone further than this between press and release, in px, was dragged: the person has changed their mind. */
const Still = 8;

export interface PressWatch {
  /** A button or a finger is down on the element, or its click has not come yet. */
  readonly down: () => boolean;
  readonly stop: () => void;
}

/**
 * Tells when a press on an element is over, click and all: what moves or scrolls under a press takes the click from it.
 *
 * `keepClick`: what lies around the element can push it away while the button is down (the grid appears above the tabs). The release falls on something
 * else then and the browser gives no click, although the person has not moved: the button that was pressed is clicked in its place.
 */
export function watchPress(element: HTMLElement, released: () => void, keepClick = false): PressWatch {
  let timer: number | undefined;
  let pressed = false;
  let owed: { readonly button: HTMLElement; readonly x: number; readonly y: number } | null = null;

  const down = (event: PointerEvent): void => {
    window.clearTimeout(timer);
    pressed = true;
    const button = keepClick && !(event.button > 0) && event.target instanceof Element ? event.target.closest<HTMLElement>('button') : null;
    owed = button === null ? null : { button, x: event.clientX, y: event.clientY };
  };
  const clicked = (event: MouseEvent): void => {
    if (owed !== null && event.target instanceof Node && owed.button.contains(event.target)) owed = null;
  };
  const up = (event: PointerEvent): void => {
    if (!pressed) return;
    // A cancelled press (the finger scrolls) has no click.
    if (owed !== null && (event.type === 'pointercancel' || Math.hypot(event.clientX - owed.x, event.clientY - owed.y) > Still)) owed = null;
    window.clearTimeout(timer);
    timer = window.setTimeout(() => {
      pressed = false;
      const button = owed?.button;
      owed = null;
      button?.click();
      released();
    }, ClickComes);
  };

  element.addEventListener('pointerdown', down);
  element.addEventListener('click', clicked, true);
  window.addEventListener('pointerup', up);
  window.addEventListener('pointercancel', up);

  return {
    down: () => pressed,
    stop: () => {
      window.clearTimeout(timer);
      element.removeEventListener('pointerdown', down);
      element.removeEventListener('click', clicked, true);
      window.removeEventListener('pointerup', up);
      window.removeEventListener('pointercancel', up);
    },
  };
}
