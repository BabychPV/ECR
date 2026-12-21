/**
 * Scroll position captured BEFORE switching the document's period.
 *
 * ⛔ What happened (PERIODNAV, live stand): during `isPending` of the new period the page replaces the WHOLE document with a skeleton
 * (`AsyncBoundary`), `scrollHeight` drops to the window height, the browser clamps the scroll to 0 — and capturing
 * `window.scrollY` in the render of the new period saw a different position. Here the position is taken in the handler that changes the
 * period, i.e. before any layout change.
 */
const ExpiryMs = 15_000;

let remembered: { documentId: number; y: number; at: number } | null = null;

/** Remembers the current scroll; does not overwrite a not-yet-consumed record (anchor/nearest-period redirects). */
export function rememberScrollBeforePeriodSwitch(documentId: number, y: number = window.scrollY, now: number = performance.now()): void {
  if (remembered !== null && remembered.documentId === documentId && now - remembered.at < ExpiryMs) return;
  remembered = { documentId, y, at: now };
}

/** The remembered document position (without consuming) or `null`. */
export function peekScrollBeforePeriodSwitch(documentId: number, now: number = performance.now()): number | null {
  if (remembered === null || remembered.documentId !== documentId || now - remembered.at >= ExpiryMs) return null;

  return remembered.y;
}

/** Consumes the record: the next switch will remember the current position again. */
export function clearScrollBeforePeriodSwitch(): void {
  remembered = null;
}
