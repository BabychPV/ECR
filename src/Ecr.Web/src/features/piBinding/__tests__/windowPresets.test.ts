import { describe, expect, it } from 'vitest';
import type { CellWindow } from '../bindingApi';
import {
  CalendarWindow,
  dayOfDaysBeforeEnd,
  MaxDaysBeforeEnd,
  monthEndWindow,
  MonthEndWindow,
  presetOf,
  shiftWindow,
  windowOfPreset,
  WindowPresets,
} from '../windowPresets';

/**
 * ✎ D-603 step 8: `WindowEditor` presets → window specification (`CellWindowDto`) and back.
 *
 * Mutation proof: `endDay: day` → `day - 1` in `shiftWindow` breaks «shift»; removing the `monthEnd` branch from `presetOf`
 * breaks «round trip».
 */
describe('features/piBinding/windowPresets', () => {
  it('календарний місяць — вид CalendarMonth', () => {
    expect(windowOfPreset('calendar', MonthEndWindow).kind).toBe('CalendarMonth');
    expect(windowOfPreset('calendar', MonthEndWindow)).toEqual(CalendarWindow);
  });

  it('зсув «з 26 попереднього по 25 поточного»: старт −1/26, кінець 0/26 виключно', () => {
    expect(windowOfPreset('shift', CalendarWindow)).toEqual({
      kind: 'Custom',
      startMonthOffset: -1,
      startDay: 26,
      startHour: 0,
      endMonthOffset: 0,
      endDay: 26,
      endHour: 0,
    });
    expect(windowOfPreset('shift', CalendarWindow, 21)).toMatchObject({ startDay: 21, endDay: 21 });
  });

  it('за замовчуванням N = 1 — закриття за день до кінця місяця: день 0 (останній) обох меж', () => {
    expect(windowOfPreset('monthEnd', CalendarWindow)).toEqual({
      kind: 'Custom',
      startMonthOffset: -1,
      startDay: 0,
      startHour: 0,
      endMonthOffset: 0,
      endDay: 0,
      endHour: 0,
    });
  });

  it('N днів до кінця місяця: межа — день 1 − N, окремо для початку й кінця', () => {
    expect(dayOfDaysBeforeEnd(1)).toBe(0);
    expect(Object.is(dayOfDaysBeforeEnd(1), 0)).toBe(true); // not −0: the server and sameWindow see the same 0
    expect(dayOfDaysBeforeEnd(3)).toBe(-2);
    expect(dayOfDaysBeforeEnd(MaxDaysBeforeEnd)).toBe(-27);

    expect(monthEndWindow()).toEqual(MonthEndWindow);
    expect(windowOfPreset('monthEnd', CalendarWindow, 26, { start: 5, end: 28 })).toEqual({
      kind: 'Custom',
      startMonthOffset: -1,
      startDay: -4,
      startHour: 0,
      endMonthOffset: 0,
      endDay: -27,
      endHour: 0,
    });
  });

  it('N днів до кінця місяця впізнається з будь-якими N 1..28, інакше — власне вікно', () => {
    expect(presetOf(monthEndWindow({ start: 3, end: 1 }))).toMatchObject({ preset: 'monthEnd', monthEnd: { start: 3, end: 1 } });
    expect(presetOf(monthEndWindow({ start: 28, end: 28 })).monthEnd).toEqual({ start: 28, end: 28 });
    // Day −28 (N = 29) is not accepted by the server; an end in the next month is not this preset.
    expect(presetOf({ ...monthEndWindow(), endDay: -28 }).preset).toBe('custom');
    expect(presetOf({ ...monthEndWindow(), endMonthOffset: 1 }).preset).toBe('custom');
    expect(presetOf({ ...monthEndWindow({ start: 2, end: 2 }), startHour: 6 }).preset).toBe('custom');
  });

  it('власне вікно бере поточні межі, лише вид — Custom', () => {
    const current: CellWindow = { ...shiftWindow(10), startHour: 6, endHour: 6 };
    expect(windowOfPreset('custom', current)).toEqual({ ...current, kind: 'Custom' });
    expect(windowOfPreset('custom', CalendarWindow)).toEqual({ ...CalendarWindow, kind: 'Custom' });
  });

  it('туди й назад: кожен пресет упізнається зі своєї специфікації', () => {
    for (const preset of WindowPresets.filter((p) => p !== 'custom')) {
      expect(presetOf(windowOfPreset(preset, CalendarWindow)).preset).toBe(preset);
    }
    expect(presetOf(shiftWindow(15))).toMatchObject({ preset: 'shift', shiftDay: 15 });
    expect(presetOf({ ...shiftWindow(26), endHour: 8 }).preset).toBe('custom');
  });
});
