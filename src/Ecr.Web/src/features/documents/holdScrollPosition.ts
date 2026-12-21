/**
 * ✎ Debts 27.11 (item 8, flake `periodNavBounds.spec.ts:89` «scrollY 120 -> 0»): after a period switch the page holds
 * the saved scroll while the layout settles, — by TIME, not by the number of frames.
 *
 * ⛔ What it was: a `scrollTo` retry for 40 frames (~0.7 s) from the moment the card and the period's table list are there. The table slices
 * (grid) load AFTER that — and when they took longer than 40 frames (a stand under load), the grid skeleton, shorter than the
 * window, pressed the scroll to 0 after the retry had ended, and the person ended up at the top of the page. Now the retry lives
 * {@link HoldScrollBudgetMs}: the page grew again — the position is restored. A person's movement (wheel, touch, key, click)
 * stops the holding at once — their movement matters more.
 */
export const HoldScrollBudgetMs = 5_000;

const UserScroll = ['wheel', 'touchstart', 'keydown', 'mousedown'] as const;

export interface HoldScrollEnvironment {
  readonly scrollY: () => number;
  readonly scrollTo: (y: number) => void;
  /** Page height: a height change - layout (skeleton, slices), not somebody's scroll movement. */
  readonly pageHeight: () => number;
  readonly requestFrame: (callback: () => void) => number;
  readonly cancelFrame: (handle: number) => void;
  readonly now: () => number;
  readonly addEventListener: (type: string, listener: () => void) => void;
  readonly removeEventListener: (type: string, listener: () => void) => void;
}

const browser: HoldScrollEnvironment = {
  scrollY: () => window.scrollY,
  scrollTo: (y) => window.scrollTo({ top: y }),
  pageHeight: () => document.documentElement.scrollHeight,
  requestFrame: (callback) => window.requestAnimationFrame(callback),
  cancelFrame: (handle) => window.cancelAnimationFrame(handle),
  now: () => performance.now(),
  addEventListener: (type, listener) => window.addEventListener(type, listener, { passive: true, once: true }),
  removeEventListener: (type, listener) => window.removeEventListener(type, listener),
};

/** Holds the scroll at `y`; returns «stop» (unmount, a new switch). */
export function holdScrollPosition(
  y: number,
  budgetMs: number = HoldScrollBudgetMs,
  env: HoldScrollEnvironment = browser,
): () => void {
  const started = env.now();
  let frame = 0;
  let stopped = false;
  const stop = (): void => {
    if (stopped) return;
    stopped = true;
    env.cancelFrame(frame);
    for (const type of UserScroll) env.removeEventListener(type, stop);
  };
  for (const type of UserScroll) env.addEventListener(type, stop);

  // ✎ periodnav-scroll (30.11, e2e periodNavBounds:93; on main 14 of 20 repeats): holding from the previous switch
  // (5 s) pulled the scroll back even when it was moved not by the layout: scrollTo(120) (scrollbar, script) with an unchanged page
  // height was rolled back to the saved position, and the next switch remembered 0 already. The position changed and the height
  // did not - it is someone else's movement: holding is released, as with the wheel/key.
  let seenY = env.scrollY();
  let seenHeight = env.pageHeight();
  const retry = (): void => {
    if (stopped) return;
    const height = env.pageHeight();
    if (env.scrollY() !== seenY && height === seenHeight) {
      stop();
      return;
    }
    if (Math.abs(env.scrollY() - y) > 1) env.scrollTo(y);
    seenY = env.scrollY();
    seenHeight = height;
    if (env.now() - started < budgetMs) frame = env.requestFrame(retry);
    else stop();
  };
  env.scrollTo(y);
  seenY = env.scrollY();
  frame = env.requestFrame(retry);

  return stop;
}
