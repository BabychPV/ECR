import { t } from '@/shared/i18n';
import type { CellWindow } from './bindingApi';

/**
 * ✎ D-603 крок 8: пресети вікна комірки ↔ `CellWindowDto`.
 *
 * ⚠ Клієнт лише ЗБИРАЄ специфікацію: межі на рік рахує сервер (`window-preview`) тим самим правилом, що й синк
 * (`CellWindowRule`). Тут немає жодної дати — тільки поля специфікації.
 *
 * ⚠ День `0` у специфікації — останній день місяця (`CellWindowSpec.Point`), `−k` — за k днів до останнього
 * (k ≤ 27); кінець вікна — виключно.
 */

/** Пресет вікна в редакторі. */
export type WindowPreset = 'calendar' | 'shift' | 'monthEnd' | 'custom';

export const WindowPresets: readonly WindowPreset[] = ['calendar', 'shift', 'monthEnd', 'custom'];

/** День межі зсунутого місяця за замовчуванням: «з 26 попереднього по 25 поточного». */
export const DefaultShiftDay = 26;

/** Найбільше N у пресеті «N днів до кінця місяця»: межа — день `1 − N` ≥ −27 (у лютому звичайного року — 1-ше). */
export const MaxDaysBeforeEnd = 28;

/** N за замовчуванням — «закривається за день до кінця місяця» (день `0`). */
export const DefaultDaysBeforeEnd = 1;

/** День специфікації для межі «за N днів до кінця місяця» (опівночі): `1 − N`; N = 1 — останній день (`0`). */
export function dayOfDaysBeforeEnd(n: number): number {
  return 1 - n;
}

/** Календарний місяць колонки; решту полів сервер для `CalendarMonth` ігнорує — вони лише «чесні». */
export const CalendarWindow: CellWindow = {
  kind: 'CalendarMonth',
  startMonthOffset: 0,
  startDay: 1,
  startHour: 0,
  endMonthOffset: 1,
  endDay: 1,
  endHour: 0,
};

/** Зсунутий місяць: з дня `day` попереднього місяця до дня `day` поточного (виключно) — тобто по `day − 1` включно. */
export function shiftWindow(day: number = DefaultShiftDay): CellWindow {
  return { kind: 'Custom', startMonthOffset: -1, startDay: day, startHour: 0, endMonthOffset: 0, endDay: day, endHour: 0 };
}

/** N пресета «N днів до кінця місяця» окремо для початку (у попередньому місяці) і кінця (у поточному). */
export interface DaysBeforeEnd {
  readonly start: number;
  readonly end: number;
}

export const DefaultMonthEnd: DaysBeforeEnd = { start: DefaultDaysBeforeEnd, end: DefaultDaysBeforeEnd };

/**
 * «N днів до кінця місяця» (✎ D-603): початок — опівночі за `start` днів до кінця попереднього місяця, кінець
 * (виключно) — опівночі за `end` днів до кінця поточного. N = 1…28; N = 1 — останній день місяця.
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

/** Закриття за день до кінця місяця (N = 1 з обох боків): з останнього дня попереднього місяця до останнього поточного. */
export const MonthEndWindow: CellWindow = monthEndWindow();

/** Вікно, яке дає пресет; `custom` бере поточне вікно як основу (лише вид — `Custom`). */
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

/** Пресет вікна з параметрами пресетів (для правки наявної прив'язки). */
export interface PresetState {
  readonly preset: WindowPreset;
  readonly shiftDay: number;
  readonly monthEnd: DaysBeforeEnd;
}

/** N межі «за N днів до кінця місяця» з дня специфікації; день поза `−27…0` — `null`. */
function daysBeforeEndOf(day: number): number | null {
  const n = 1 - day;
  return n >= 1 && n <= MaxDaysBeforeEnd ? n : null;
}

/** Пресет, яким можна описати вікно (для правки наявної прив'язки); не впізнане — `custom`. */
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

/** Короткий підпис вікна для переліку прив'язок. */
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
