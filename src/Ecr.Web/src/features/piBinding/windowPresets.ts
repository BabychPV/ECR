import { t } from '@/shared/i18n';
import type { CellWindow } from './bindingApi';

/**
 * ✎ D-603 крок 8: пресети вікна комірки ↔ `CellWindowDto`.
 *
 * ⚠ Клієнт лише ЗБИРАЄ специфікацію: межі на рік рахує сервер (`window-preview`) тим самим правилом, що й синк
 * (`CellWindowRule`). Тут немає жодної дати — тільки поля специфікації.
 *
 * ⚠ День `0` у специфікації — останній день місяця (`CellWindowSpec.Point`); кінець вікна — виключно.
 */

/** Пресет вікна в редакторі. */
export type WindowPreset = 'calendar' | 'shift' | 'monthEnd' | 'custom';

export const WindowPresets: readonly WindowPreset[] = ['calendar', 'shift', 'monthEnd', 'custom'];

/** День межі зсунутого місяця за замовчуванням: «з 26 попереднього по 25 поточного». */
export const DefaultShiftDay = 26;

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

/**
 * Закриття за день до кінця місяця: з останнього дня попереднього місяця до останнього дня поточного (виключно).
 *
 * ⚠ Лише N = 1: специфікація знає «останній день» (`0`), але не «останній мінус N» — довільне N у полях не
 * виражається (довжина місяця різна), тож ширшого пресета тут немає.
 */
export const MonthEndWindow: CellWindow = {
  kind: 'Custom',
  startMonthOffset: -1,
  startDay: 0,
  startHour: 0,
  endMonthOffset: 0,
  endDay: 0,
  endHour: 0,
};

/** Вікно, яке дає пресет; `custom` бере поточне вікно як основу (лише вид — `Custom`). */
export function windowOfPreset(preset: WindowPreset, current: CellWindow, shiftDay: number = DefaultShiftDay): CellWindow {
  switch (preset) {
    case 'calendar':
      return CalendarWindow;
    case 'shift':
      return shiftWindow(shiftDay);
    case 'monthEnd':
      return MonthEndWindow;
    case 'custom':
      return current.kind === 'CalendarMonth' ? { ...CalendarWindow, kind: 'Custom' } : { ...current, kind: 'Custom' };
  }
}

/** Пресет, яким можна описати вікно (для правки наявної прив'язки); не впізнане — `custom`. */
export function presetOf(window: CellWindow): { readonly preset: WindowPreset; readonly shiftDay: number } {
  if (window.kind === 'CalendarMonth') return { preset: 'calendar', shiftDay: DefaultShiftDay };

  if (sameWindow(window, MonthEndWindow)) return { preset: 'monthEnd', shiftDay: DefaultShiftDay };

  const day = window.startDay;
  if (day >= 1 && day <= 28 && sameWindow(window, shiftWindow(day))) return { preset: 'shift', shiftDay: day };

  return { preset: 'custom', shiftDay: DefaultShiftDay };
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
  const { preset, shiftDay } = presetOf(window);
  switch (preset) {
    case 'calendar':
      return t('piBinding.window.calendar');
    case 'shift':
      return t('piBinding.window.shift', { day: shiftDay, dayBefore: shiftDay - 1 });
    case 'monthEnd':
      return t('piBinding.window.monthEndOption');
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
