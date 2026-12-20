import { t } from '@/shared/i18n';
import type { CellWindow } from './bindingApi';

/**
 * ✎ D-603 step 8: cell window presets ↔ `CellWindowDto`.
 *
 * ⚠ The client only ASSEMBLES the specification: year bounds are computed by the server (`window-preview`) by the same rule as the sync
 * (`CellWindowRule`). There is no date here — only specification fields.
 *
 * ⚠ Day `0` in the specification is the last day of the month (`CellWindowSpec.Point`), `−k` — k days before the last
 * (k ≤ 27); the window end is exclusive.
 */

/** Window preset in the editor. */
export type WindowPreset = 'calendar' | 'shift' | 'monthEnd' | 'custom';

export const WindowPresets: readonly WindowPreset[] = ['calendar', 'shift', 'monthEnd', 'custom'];

/** Default boundary day of a shifted month: «from the 26th of the previous to the 25th of the current». */
export const DefaultShiftDay = 26;

/** Largest N in the «N days to month end» preset: the boundary is day `1 − N` ≥ −27 (in February of a common year — the 1st). */
export const MaxDaysBeforeEnd = 28;

/** Default N — «closes one day before month end» (day `0`). */
export const DefaultDaysBeforeEnd = 1;

/** Specification day for the «N days before month end» boundary (at midnight): `1 − N`; N = 1 — the last day (`0`). */
export function dayOfDaysBeforeEnd(n: number): number {
  return 1 - n;
}

/** Calendar month of the column; the server ignores the other fields for `CalendarMonth` — they are only «honest». */
export const CalendarWindow: CellWindow = {
  kind: 'CalendarMonth',
  startMonthOffset: 0,
  startDay: 1,
  startHour: 0,
  endMonthOffset: 1,
  endDay: 1,
  endHour: 0,
};

/** Shifted month: from day `day` of the previous month to day `day` of the current one (exclusive) — i.e. through `day − 1` inclusive. */
export function shiftWindow(day: number = DefaultShiftDay): CellWindow {
  return { kind: 'Custom', startMonthOffset: -1, startDay: day, startHour: 0, endMonthOffset: 0, endDay: day, endHour: 0 };
}

/** N of the «N days to month end» preset separately for the start (in the previous month) and the end (in the current one). */
export interface DaysBeforeEnd {
  readonly start: number;
  readonly end: number;
}

export const DefaultMonthEnd: DaysBeforeEnd = { start: DefaultDaysBeforeEnd, end: DefaultDaysBeforeEnd };

/**
 * «N days to month end» (✎ D-603): the start is midnight `start` days before the end of the previous month, the end
 * (exclusive) is midnight `end` days before the end of the current one. N = 1…28; N = 1 — the last day of the month.
 */
export function monthEndWindow({ start, end }: DaysBeforeEnd = DefaultMonthEnd): CellWindow {
  return {
    kind: 'Custom',
    startMonthOffset: -1,
    startDay: dayOfDaysBeforeEnd(start),
    startHour: 0,
    endMonthOffset: 0,
    endDay: dayOfDaysBeforeEnd(end),
    endHour: 0,
  };
}

/** Closing one day before month end (N = 1 on both sides): from the last day of the previous month to the last of the current. */
export const MonthEndWindow: CellWindow = monthEndWindow();

/** The window a preset gives; `custom` takes the current window as a base (only the kind — `Custom`). */
export function windowOfPreset(
  preset: WindowPreset,
  current: CellWindow,
  shiftDay: number = DefaultShiftDay,
  monthEnd: DaysBeforeEnd = DefaultMonthEnd,
): CellWindow {
  switch (preset) {
    case 'calendar':
      return CalendarWindow;
    case 'shift':
      return shiftWindow(shiftDay);
    case 'monthEnd':
      return monthEndWindow(monthEnd);
    case 'custom':
      return current.kind === 'CalendarMonth' ? { ...CalendarWindow, kind: 'Custom' } : { ...current, kind: 'Custom' };
  }
}

/** Window preset with preset parameters (for editing an existing binding). */
export interface PresetState {
  readonly preset: WindowPreset;
  readonly shiftDay: number;
  readonly monthEnd: DaysBeforeEnd;
}

/** N of the «N days before month end» boundary from a specification day; a day outside `−27…0` — `null`. */
function daysBeforeEndOf(day: number): number | null {
  const n = 1 - day;
  return n >= 1 && n <= MaxDaysBeforeEnd ? n : null;
}

/** The preset that can describe the window (for editing an existing binding); unrecognized — `custom`. */
export function presetOf(window: CellWindow): PresetState {
  const base = { shiftDay: DefaultShiftDay, monthEnd: DefaultMonthEnd };
  if (window.kind === 'CalendarMonth') return { ...base, preset: 'calendar' };

  const start = daysBeforeEndOf(window.startDay);
  const end = daysBeforeEndOf(window.endDay);
  if (start !== null && end !== null && sameWindow(window, monthEndWindow({ start, end }))) {
    return { ...base, preset: 'monthEnd', monthEnd: { start, end } };
  }

  const day = window.startDay;
  if (day >= 1 && day <= 28 && sameWindow(window, shiftWindow(day))) return { ...base, preset: 'shift', shiftDay: day };

  return { ...base, preset: 'custom' };
}

export function sameWindow(a: CellWindow, b: CellWindow): boolean {
  return (
    a.kind === b.kind &&
    a.startMonthOffset === b.startMonthOffset &&
    a.startDay === b.startDay &&
    a.startHour === b.startHour &&
    a.endMonthOffset === b.endMonthOffset &&
    a.endDay === b.endDay &&
    a.endHour === b.endHour
  );
}

/** Short window label for the binding list. */
export function windowSummary(window: CellWindow): string {
  const { preset, shiftDay, monthEnd } = presetOf(window);
  switch (preset) {
    case 'calendar':
      return t('piBinding.window.calendar');
    case 'shift':
      return t('piBinding.window.shift', { day: shiftDay, dayBefore: shiftDay - 1 });
    case 'monthEnd':
      return t('piBinding.window.monthEndSummary', { start: monthEnd.start, end: monthEnd.end });
    case 'custom':
      return t('piBinding.window.customSummary', {
        startMonth: window.startMonthOffset,
        startDay: window.startDay,
        startHour: window.startHour,
        endMonth: window.endMonthOffset,
        endDay: window.endDay,
        endHour: window.endHour,
      });
  }
}
