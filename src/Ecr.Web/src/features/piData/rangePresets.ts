import type { RawWindow } from './api';

/**
 * Window presets of «PI data» (`D-463`).
 *
 * ⚠ The PI period is annual, so next to «last N days» there are calendar years (current and previous). Calendar
 * year bounds are in UTC: the collection entity does not belong to a project, and the project time zone is unknown here; period bounds in
 * the project time zone are shown by the cell-level entry («Where this value comes from»), where the project is known.
 *
 * ⛔ The window is no longer than 400 days — the server ceiling (`RawDataQuery.MaxRangeDays`); no preset exceeds it.
 */
export const RangePresets = ['24h', '7d', '30d', '90d', 'year', 'lastYear'] as const;
export type RangePreset = (typeof RangePresets)[number];

/** Default preset — like the mapping view window. */
export const DefaultPreset: RangePreset = '7d';

const Day = 24 * 60 * 60 * 1000;

/** Whether a string is a known preset. */
export function isRangePreset(value: string | null): value is RangePreset {
  return value !== null && (RangePresets as readonly string[]).includes(value);
}

/**
 * Preset window bounds relative to `now`.
 *
 * ⚠ «Last N» is rounded up to a whole minute: otherwise each render would give a new window, a new request key
 * and endless refetches.
 */
export function presetWindow(preset: RangePreset, now: Date): RawWindow {
  const minute = Math.ceil(now.getTime() / 60_000) * 60_000;
  const year = now.getUTCFullYear();

  switch (preset) {
    case '24h':
      return span(minute - Day, minute);
    case '7d':
      return span(minute - 7 * Day, minute);
    case '30d':
      return span(minute - 30 * Day, minute);
    case '90d':
      return span(minute - 90 * Day, minute);
    case 'year':
      return span(Date.UTC(year, 0, 1), Math.min(Date.UTC(year + 1, 0, 1), minute));
    case 'lastYear':
      return span(Date.UTC(year - 1, 0, 1), Date.UTC(year, 0, 1));
  }
}

function span(from: number, to: number): RawWindow {
  return { fromUtc: new Date(from).toISOString(), toUtc: new Date(Math.max(to, from + 60_000)).toISOString() };
}
