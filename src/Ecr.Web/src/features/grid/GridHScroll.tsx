import { useEffect, useRef, useState, type JSX, type PointerEvent as ReactPointerEvent, type WheelEvent as ReactWheelEvent } from 'react';
import { t } from '@/shared/i18n';

/** RevoGrid's own horizontal scroll that reports the position (`scrollLeft`) — the grid's standard "virtual" scroll. */
/** Smallest thumb width, px (so that with a very wide table there is something to grab). */
export const ThumbMinWidth = 24;

export const GridScrollSelector = 'revogr-scroll-virtual.horizontal';

/** Width of the native bar's inner block such that its thumb has the same proportion as the grid's. */
export function spacerWidth(trackClient: number, gridClient: number, gridScrollWidth: number): number {
  if (trackClient <= 0 || gridClient <= 0 || gridScrollWidth <= gridClient) return 0;
  return (trackClient * gridScrollWidth) / gridClient;
}

/** Converting a position from one bar to another by ranges (0 — nothing to scroll). */
export function mapScroll(position: number, fromRange: number, toRange: number): number {
  if (fromRange <= 0 || toRange <= 0) return 0;
  return Math.min(toRange, Math.max(0, (position * toRange) / fromRange));
}

export interface GridHScrollProps {
  /** The grid host whose scroll is currently driven by the bar (the selected table); `null` — not there yet. */
  readonly resolveHost: () => HTMLElement | null;
  /** The root in which the grid appears (for waiting for its creation). */
  readonly container: () => HTMLElement | null;
  /** A change of this value reconnects the bar to another host (selected table, sheet). */
  readonly watch: unknown;
}

/**
 * Horizontal scroll of the table in the bottom row (✎ ui-sheet-bottom): a native scrollbar container,
 * synchronised with RevoGrid's standard scroll (`revogr-scroll-virtual.horizontal`), which CSS takes out of
 * the flow and hides. Scrolling with the wheel/touchpad/Shift+wheel over the grid stays with RevoGrid; the bar only
 * mirrors its position and controls it.
 *
 * ⚠ Positions are converted PROPORTIONALLY to the ranges (the bar is narrower than the grid): echo events (the bar is already where it
 * belongs by the grid's position, to within 1 px of the bar) do nothing — otherwise rounding would give
 * grid "jitter".
 */
export function GridHScroll({ resolveHost, container, watch }: GridHScrollProps): JSX.Element {
  const track = useRef<HTMLDivElement>(null);
  const inner = useRef<HTMLDivElement>(null);
  const rail = useRef<HTMLDivElement>(null);
  const thumb = useRef<HTMLDivElement>(null);
  const drag = useRef<{ startX: number; startLeft: number } | null>(null);
  const [scrollable, setScrollable] = useState(false);

  useEffect(() => {
    const trackEl = track.current;
    const innerEl = inner.current;
    const railEl = rail.current;
    const thumbEl = thumb.current;
    if (trackEl === null || innerEl === null || railEl === null || thumbEl === null) return;

    let detach: (() => void) | null = null;
    let waiting: MutationObserver | null = null;

    const attach = (source: HTMLElement): (() => void) => {
      let nudges: number[] = [];

      const ranges = (): { grid: number; track: number } => ({
        grid: source.scrollWidth - source.clientWidth,
        track: trackEl.scrollWidth - trackEl.clientWidth,
      });

      // ⚠ No "ignore echo" flags: they "got stuck" (the event did not come — the flag stayed and swallowed
      // a real one). Instead — a dead zone: the bar already stands where it "should" stand by the grid's position
      // (to within one bar pixel), — so the event is an echo and does nothing.
      const expectedTrack = (): number => {
        const { grid, track: own } = ranges();
        return mapScroll(source.scrollLeft, grid, own);
      };

      // Where the bar stood when it last agreed with the grid.
      let agreed = trackEl.scrollLeft;

      const fromSource = (): void => {
        const target = expectedTrack();
        if (Math.abs(trackEl.scrollLeft - target) >= 1) trackEl.scrollLeft = target;
        agreed = trackEl.scrollLeft;
      };

      // Own thumb (✎ ui-sheet-bottom): the native scrollbar on overlay systems (macOS, headless) is not drawn,
      // so the track and thumb are ordinary elements whose position is computed from the native container's metrics.
      const paint = (): void => {
        const range = trackEl.scrollWidth - trackEl.clientWidth;
        const railWidth = railEl.clientWidth;
        if (range <= 1 || railWidth <= 0 || trackEl.scrollWidth <= 0) {
          thumbEl.style.display = 'none';
          return;
        }
        const width = Math.max(ThumbMinWidth, (railWidth * trackEl.clientWidth) / trackEl.scrollWidth);
        const left = (trackEl.scrollLeft / range) * (railWidth - width);
        thumbEl.style.display = 'block';
        thumbEl.style.width = `${String(width)}px`;
        thumbEl.style.transform = `translateX(${String(Math.max(0, left))}px)`;
      };

      const layout = (): void => {
        // ⛔ F102: the browser reports a scroll with the next frame. A bar that has moved since is the person's: taken back here, the table
        // jumped to its start right after it was opened, and a double click hit another month.
        const moved = Math.abs(trackEl.scrollLeft - agreed) >= 1;
        const can = source.scrollWidth - source.clientWidth > 1 && source.clientWidth > 0;
        setScrollable(can);
        innerEl.style.width = `${String(can ? spacerWidth(trackEl.clientWidth, source.clientWidth, source.scrollWidth) : 0)}px`;
        if (moved) onTrack();
        else fromSource();
        paint();
      };

      const onSource = (): void => {
        fromSource();
      };

      const onTrack = (): void => {
        agreed = trackEl.scrollLeft;
        if (Math.abs(trackEl.scrollLeft - expectedTrack()) < 1) return;
        const { grid, track: own } = ranges();
        const target = mapScroll(trackEl.scrollLeft, own, grid);
        if (Math.abs(source.scrollLeft - target) < 0.5) return;
        source.scrollLeft = target;
        // ⚠ RevoGrid discards a native scroll event that arrives < 10 ms after its own wheel scroll and does not
        // repeat it (LocalScrollTimer.isReady) — then the grid would stand still although the bar has moved. We repeat the event
        // a little later: if the first one worked, the second is a duplicate (same coordinate) and is ignored.
        for (const timer of nudges) window.clearTimeout(timer);
        nudges = [40, 160].map((delay) => window.setTimeout(() => source.dispatchEvent(new Event('scroll')), delay));
      };
      source.addEventListener('scroll', onSource, { passive: true });
      trackEl.addEventListener('scroll', onTrack, { passive: true });
      trackEl.addEventListener('scroll', paint, { passive: true });
      const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(layout);
      observer?.observe(source);
      observer?.observe(trackEl);
      observer?.observe(railEl);
      if (source.firstElementChild !== null) observer?.observe(source.firstElementChild);
      layout();
      // RevoGrid recomputes the content width AFTER the first draw (columns arrive with the slice): while there is nothing
      // to scroll, we recompute every 250 ms, up to 40 times (ResizeObserver on the inner block does not always catch this).
      let retries = 0;
      const poll = window.setInterval(() => {
        retries += 1;
        if (source.scrollWidth - source.clientWidth > 1 || retries >= 40) window.clearInterval(poll);
        layout();
      }, 250);

      return () => {
        window.clearInterval(poll);
        source.removeEventListener('scroll', onSource);
        trackEl.removeEventListener('scroll', onTrack);
        trackEl.removeEventListener('scroll', paint);
        for (const timer of nudges) window.clearTimeout(timer);
        observer?.disconnect();
        setScrollable(false);
        innerEl.style.width = '0px';
        thumbEl.style.display = 'none';
      };
    };

    const tryBind = (): boolean => {
      const source = resolveHost()?.querySelector<HTMLElement>(GridScrollSelector) ?? null;
      if (source === null) return false;
      detach = attach(source);
      return true;
    };

    if (!tryBind()) {
      // The grid (a web component) appears after the chunk and the first slice are loaded.
      const root = container();
      if (root !== null) {
        waiting = new MutationObserver(() => {
          if (tryBind()) {
            waiting?.disconnect();
            waiting = null;
          }
        });
        waiting.observe(root, { childList: true, subtree: true });
      }
    }

    return () => {
      waiting?.disconnect();
      detach?.();
    };
    // `resolveHost` and `container` are closures of the parent that read refs; reconnecting is done by `watch`.
  }, [watch]);

  /** Thumb dragging: the cursor shift is converted into a native container shift by the ratio of the ranges. */
  const onThumbDown = (event: ReactPointerEvent<HTMLDivElement>): void => {
    const trackEl = track.current;
    if (trackEl === null) return;
    event.stopPropagation();
    drag.current = { startX: event.clientX, startLeft: trackEl.scrollLeft };
    event.currentTarget.setPointerCapture?.(event.pointerId);
  };

  const onThumbMove = (event: ReactPointerEvent<HTMLDivElement>): void => {
    const trackEl = track.current;
    const railEl = rail.current;
    const thumbEl = thumb.current;
    if (drag.current === null || trackEl === null || railEl === null || thumbEl === null) return;
    const free = railEl.clientWidth - thumbEl.offsetWidth;
    if (free <= 0) return;
    const range = trackEl.scrollWidth - trackEl.clientWidth;
    trackEl.scrollLeft = drag.current.startLeft + ((event.clientX - drag.current.startX) * range) / free;
  };

  const onThumbUp = (event: ReactPointerEvent<HTMLDivElement>): void => {
    drag.current = null;
    event.currentTarget.releasePointerCapture?.(event.pointerId);
  };

  /** A click on the free part of the track — a page (the width of the visible part) in that direction. */
  const onRailDown = (event: ReactPointerEvent<HTMLDivElement>): void => {
    const trackEl = track.current;
    const thumbEl = thumb.current;
    if (trackEl === null || thumbEl === null || event.target !== event.currentTarget) return;
    const thumbBox = thumbEl.getBoundingClientRect();
    trackEl.scrollLeft += (event.clientX < thumbBox.left ? -1 : 1) * trackEl.clientWidth;
  };

  /** The wheel over the track scrolls the same as over the grid. */
  const onRailWheel = (event: ReactWheelEvent<HTMLDivElement>): void => {
    const trackEl = track.current;
    if (trackEl === null) return;
    trackEl.scrollLeft += event.deltaX !== 0 ? event.deltaX : event.deltaY;
  };

  return (
    <div className="ecr-hscroll-wrap">
      <div
        ref={track}
        className="ecr-hscroll"
        role="group"
        aria-label={t('grid.hscroll.label')}
        tabIndex={scrollable ? 0 : -1}
        data-testid="grid-hscroll"
        data-scrollable={scrollable ? 'true' : 'false'}
      >
        <div ref={inner} className="ecr-hscroll-inner" />
      </div>
      <div
        ref={rail}
        className="ecr-hscroll-rail"
        aria-hidden="true"
        data-testid="grid-hscroll-rail"
        data-scrollable={scrollable ? 'true' : 'false'}
        onPointerDown={onRailDown}
        onWheel={onRailWheel}
      >
        <div
          ref={thumb}
          className="ecr-hscroll-thumb"
          data-testid="grid-hscroll-thumb"
          onPointerDown={onThumbDown}
          onPointerMove={onThumbMove}
          onPointerUp={onThumbUp}
          onPointerCancel={onThumbUp}
        />
      </div>
    </div>
  );
}