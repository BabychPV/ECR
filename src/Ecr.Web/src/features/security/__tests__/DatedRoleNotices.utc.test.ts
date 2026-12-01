import { describe, expect, it } from 'vitest';
import { isExpired, todayOf, utcTodayDateOnly } from '../DatedRoleNotices';

/** Без поясу у відповіді — UTC (резерв). */
describe('utcTodayDateOnly', () => {
  it('бере день за UTC, а не локальний', () => {
    // 23:30 UTC 30.09 — локально в UTC+3 це вже 1.10, але сервер ще бачить 30.09.
    expect(utcTodayDateOnly(new Date(Date.UTC(2026, 8, 30, 23, 30)))).toBe('2026-09-30');
    expect(utcTodayDateOnly(new Date(Date.UTC(2026, 9, 1, 0, 5)))).toBe('2026-10-01');
  });

  it('роль із останнім днем 30.09 чинна весь день 30.09 за UTC', () => {
    const row = { validTo: '2026-09-30' };
    expect(isExpired(row, utcTodayDateOnly(new Date(Date.UTC(2026, 8, 30, 23, 59))))).toBe(false);
    expect(isExpired(row, utcTodayDateOnly(new Date(Date.UTC(2026, 9, 1, 0, 0))))).toBe(true);
  });
});

/** P-1201-LIMITS: «сьогодні» строку ролі — місцева доба поясу, який назвав сервер. Мутація: `todayOf` → UTC — червоніє. */
describe('todayOf', () => {
  const at = (hour: number, minute = 0) => new Date(Date.UTC(2026, 11, 5, hour, minute));

  it('«до 05.12» за Казахстаном закінчується о 19:00 UTC 05.12', () => {
    const row = { validTo: '2026-12-05', validityZones: ['Asia/Atyrau'] };
    expect(isExpired(row, todayOf(row, at(18, 59)))).toBe(false);
    expect(isExpired(row, todayOf(row, at(19)))).toBe(true);
  });

  it('два пояси — сплила, лише коли доба минула в обох', () => {
    const row = { validTo: '2026-12-05', validityZones: ['Asia/Atyrau', 'Europe/Kyiv'] };
    expect(isExpired(row, todayOf(row, at(21, 59)))).toBe(false);
    expect(isExpired(row, todayOf(row, at(22)))).toBe(true);
  });

  it('літній час: північ Києва влітку — 21:00 UTC', () => {
    const row = { validTo: '2026-07-10', validityZones: ['Europe/Kyiv'] };
    expect(isExpired(row, todayOf(row, new Date(Date.UTC(2026, 6, 10, 20, 59))))).toBe(false);
    expect(isExpired(row, todayOf(row, new Date(Date.UTC(2026, 6, 10, 21))))).toBe(true);
  });

  it('поясів немає чи невідомий — UTC', () => {
    expect(todayOf({ validityZones: [] }, at(19))).toBe('2026-12-05');
    expect(todayOf({ validityZones: ['Not/AZone'] }, at(19))).toBe('2026-12-05');
  });
});
