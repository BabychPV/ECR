import type { DatasetSpec } from './draftModel';

/** A single source bar on the shared month axis: fractions of the axis width (0..1). */
export interface TimelineBar {
  readonly ordinal: number;
  /** Bar left edge, fraction of the axis width. */
  readonly left: number;
  /** Bar width, fraction of the axis width. */
  readonly width: number;
  /** There is no «from» bound: the source acts from the beginning — the bar extends to the left axis edge. */
  readonly openStart: boolean;
  /** There is no «to» bound: the source acts onward — the bar extends to the right axis edge. */
  readonly openEnd: boolean;
}

/** Timeline layout: the axis in years and a bar for each source. */
export interface TimelineLayout {
  /** Years the axis ticks start from, and their position (fraction of the axis width). */
  readonly ticks: readonly { readonly year: number; readonly left: number }[];
  readonly bars: readonly TimelineBar[];
  /** The first axis month (a continuous number, see `monthIndex`) and its length in months: to convert a position on the axis into a month. */
  readonly first: number;
  readonly span: number;
}

/** The axis fixed for the duration of a bound drag: otherwise it would shrink under the cursor. */
export interface TimelineAxis {
  readonly first: number;
  readonly span: number;
}

/** Axis margin on the open side, months: without it an open bar would not differ from a closed one by the axis edge. */
const OPEN_PAD_MONTHS = 6;

/** Month number on the continuous axis: `202607` → `2026 * 12 + 6`. */
export function monthIndex(yearMonth: number): number {
  return Math.floor(yearMonth / 100) * 12 + (yearMonth % 100) - 1;
}

/** The inverse of {@link monthIndex}: the continuous month number → `yyyymm`. */
export function yearMonthAt(index: number): number {
  return Math.floor(index / 12) * 100 + (index % 12) + 1;
}

/** The month under an axis point (a width fraction 0..1), rounded to the month boundary. */
export function monthAtShare(axis: TimelineAxis, share: number): number {
  return axis.first + Math.round(Math.min(Math.max(share, 0), 1) * axis.span);
}

/**
 * Lays out the source bounds on a shared axis. The axis runs from the earliest to the latest named bound, with a margin on the side where
 * at least one source is open. If no bound is named — `null`: nothing to draw, all sources act always.
 */
export function timelineLayout(spec: DatasetSpec, axis?: TimelineAxis): TimelineLayout | null {
  const edges = spec.sources.flatMap((source) =>
    [source.fromYearMonth, source.toYearMonth].filter((value): value is number => value !== null && value !== undefined),
  );
  if (edges.length === 0) {
    return null;
  }

  const anyOpenStart = spec.sources.some((source) => source.fromYearMonth === null || source.fromYearMonth === undefined);
  const anyOpenEnd = spec.sources.some((source) => source.toYearMonth === null || source.toYearMonth === undefined);
  const first = axis?.first ?? Math.min(...edges.map(monthIndex)) - (anyOpenStart ? OPEN_PAD_MONTHS : 0);
  // The «to» month is inside the bound: the bar end is the start of the next month.
  const last = axis === undefined ? Math.max(...edges.map(monthIndex)) + 1 + (anyOpenEnd ? OPEN_PAD_MONTHS : 0) : axis.first + axis.span;
  const span = Math.max(last - first, 1);

  const bars = spec.sources.map((source, index): TimelineBar => {
    const from = source.fromYearMonth ?? null;
    const to = source.toYearMonth ?? null;
    const openStart = from === null;
    const openEnd = to === null;
    const start = from === null ? first : monthIndex(from);
    const end = to === null ? last : monthIndex(to) + 1;
    return {
      ordinal: index + 1,
      left: (start - first) / span,
      // Inverted bounds («from» later than «to») — no width; the description check says so, the bar is simply empty.
      width: Math.max(end - start, 0) / span,
      openStart,
      openEnd,
    };
  });

  const ticks: { year: number; left: number }[] = [];
  for (let year = Math.ceil(first / 12); year * 12 < last; year += 1) {
    ticks.push({ year, left: (year * 12 - first) / span });
  }

  return { ticks, bars, first, span };
}
