/*
 * Position of the PAGE around a jump to a cell (`cellNavigation.revealGridCell`): a lazy chunk, the grid focus does not wait for it
 * except where the page must be held still.
 */

/** How long the page is held in place after navigation. */
const HoldPageMs = 1500;

/**
 * ✎ fx-live-b70-meds AC-2: `RevogrFocus.componentDidRender` calls `scrollIntoView({ block: 'nearest' })` on the focus frame —
 * natively shifting the PAGE (live: +251 px, the document header went off screen). The grid scrolls with its own viewport, so
 * for the duration of navigation we restore the page to the saved position. A person who scrolled themselves (wheel, touch, key, click) is
 * more important: the hold is released. Returns a release function.
 */
export function holdPageScroll(
  win: Pick<Window, 'scrollX' | 'scrollY' | 'scrollTo' | 'addEventListener' | 'removeEventListener'>,
  ms = HoldPageMs,
): () => void {
  const left = win.scrollX;
  const top = win.scrollY;
  const user = ['wheel', 'touchstart', 'keydown', 'mousedown'] as const;
  let timer = 0;
  const onScroll = (): void => {
    if (win.scrollX !== left || win.scrollY !== top) win.scrollTo({ left, top });
  };
  const release = (): void => {
    window.clearTimeout(timer);
    win.removeEventListener('scroll', onScroll);
    for (const type of user) win.removeEventListener(type, release);
  };
  win.addEventListener('scroll', onScroll, { passive: true });
  for (const type of user) win.addEventListener(type, release, { passive: true, once: true });
  timer = window.setTimeout(release, ms);

  return release;
}

/** First visible (non-zero rectangle) candidate for the "navigation row"; otherwise the grid itself. */
export function visibleTargetOf(grid: Element): Element {
  for (const selector of ['.ecr-cell-nav-target', 'revogr-focus .focused-cell', 'revogr-focus > *']) {
    const candidate = grid.querySelector(selector);
    if (candidate === null) continue;
    const rect = candidate.getBoundingClientRect();
    if (rect.width > 0 || rect.height > 0) return candidate;
  }

  return grid;
}

/**
 * Puts the element into the upper third of the window in the NEXT frame (the RevoGrid focus frame appears after a frame).
 *
 * ✎ debt-1109 x7: previously — a repeat of 40 frames in a row: table selection (`navigate(?table=, replace)`) produced a new
 * `location.key`, and `<ScrollRestoration/>` did `scrollTo(0, 0)` AFTER focus. Now the restoration key is the path
 * (`scrollRestorationKey`), a change of only the query does not reset scroll, and the hold is not needed. A person who managed to
 * scroll themselves (wheel, touch, key, click) is more important: the frame is cancelled.
 */
export function keepInUpperThird(target: () => Element): void {
  let frame = 0;
  const userScroll = ['wheel', 'touchstart', 'keydown', 'mousedown'] as const;
  const stop = (): void => {
    window.cancelAnimationFrame(frame);
    for (const type of userScroll) window.removeEventListener(type, stop);
  };
  for (const type of userScroll) window.addEventListener(type, stop, { passive: true, once: true });
  frame = window.requestAnimationFrame(() => {
    stop();
    scrollIntoUpperThird(target());
  });
}

/**
 * Scrolls the PAGE so the top of the element sits at a third of the window height — if it is currently not in the top 40 %
 * (or is above the edge). An element already visible at the top is not yanked.
 */
export function scrollIntoUpperThird(element: Element, win: Window = window): void {
  const height = win.innerHeight;
  if (height <= 0) return;

  const top = element.getBoundingClientRect().top;
  if (top >= 0 && top <= height * 0.4) return;

  win.scrollBy({ top: top - height / 3 });
}
