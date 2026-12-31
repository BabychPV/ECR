/** After the end of a press, in ms: the click of a finger comes a little later than the release. */
const ClickComes = 100;

export interface PressWatch {
  /** A button or a finger is down on the element, or its click has not come yet. */
  readonly down: () => boolean;
  readonly stop: () => void;
}

/** Tells when a press on an element is over, click and all: what moves or scrolls under a press takes the click from it. */
export function watchPress(element: HTMLElement, released: () => void): PressWatch {
  let timer: number | undefined;
  let pressed = false;

  const down = (): void => {
    window.clearTimeout(timer);
    pressed = true;
  };
  const up = (): void => {
    if (!pressed) return;
    window.clearTimeout(timer);
    timer = window.setTimeout(() => {
      pressed = false;
      released();
    }, ClickComes);
  };

  element.addEventListener('pointerdown', down);
  window.addEventListener('pointerup', up);
  window.addEventListener('pointercancel', up);

  return {
    down: () => pressed,
    stop: () => {
      window.clearTimeout(timer);
      element.removeEventListener('pointerdown', down);
      window.removeEventListener('pointerup', up);
      window.removeEventListener('pointercancel', up);
    },
  };
}
