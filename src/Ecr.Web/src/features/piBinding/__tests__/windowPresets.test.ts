import { describe, expect, it } from 'vitest';
import type { CellWindow } from '../bindingApi';
import {
  CalendarWindow,
  MonthEndWindow,
  presetOf,
  shiftWindow,
  windowOfPreset,
  WindowPresets,
} from '../windowPresets';

/**
 * ✎ D-603 крок 8: пресети `WindowEditor` → специфікація вікна (`CellWindowDto`) і назад.
 *
 * Мутаційний доказ: `endDay: day` → `day - 1` у `shiftWindow` валить «зсув»; прибрати гілку `monthEnd` з `presetOf`
 * валить «туди й назад».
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

  it('закриття за день до кінця місяця: день 0 (останній) обох меж', () => {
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

  it('власне вікно бере поточні межі, лише вид — Custom', () => {
    const current: CellWindow = { ...shiftWindow(10), startHour: 6, endHour: 6 };
    expect(windowOfPreset('custom', current)).toEqual({ ...current, kind: 'Custom' });
    expect(windowOfPreset('custom', CalendarWindow)).toEqual({ ...CalendarWindow, kind: 'Custom' });
  });

  it('туди й назад: кожен пресет упізнається зі своєї специфікації', () => {
    for (const preset of WindowPresets.filter((p) => p !== 'custom')) {
      expect(presetOf(windowOfPreset(preset, CalendarWindow)).preset).toBe(preset);
    }
    expect(presetOf(shiftWindow(15))).toEqual({ preset: 'shift', shiftDay: 15 });
    expect(presetOf({ ...shiftWindow(26), endHour: 8 }).preset).toBe('custom');
  });
});
