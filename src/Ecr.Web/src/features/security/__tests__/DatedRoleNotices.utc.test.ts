import { describe, expect, it } from 'vitest';
import { isExpired, utcTodayDateOnly } from '../DatedRoleNotices';

/** ✎ b25a: «сьогодні» строку ролі — UTC, як на сервері, а не локальний день людини. */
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
