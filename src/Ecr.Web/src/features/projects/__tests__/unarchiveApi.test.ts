import { describe, expect, it } from 'vitest';
import {
  daysBetween,
  minWindowLastDay,
  projectYearLastDay,
  siteToday,
  unarchiveStateKey,
  windowEndProblem,
} from '@/features/projects/archive/unarchiveApi';

/**
 * ✎ project-window (етап 7, порція 2, P8b): чисті правила діалогу «Повернути з архіву» — кінець року з вікна сервера,
 * найраніший останній день вікна (сьогодні + 7, П9; не раніше кінця року) і межі зміщення (0…3660).
 */
describe('unarchiveApi: межі нового вікна', () => {
  it('кінець року = останній день вікна мінус чинне зміщення; без полів вікна — невідомо', () => {
    expect(projectYearLastDay({ windowEndsAtUtc: '2026-02-14T19:00:00Z', effectiveWindowOffsetDays: 45, timeZoneId: 'Asia/Aqtau' })).toBe(
      '2025-12-31',
    );
    expect(projectYearLastDay({ timeZoneId: 'Asia/Aqtau' })).toBeNull();
  });

  it('найраніший день: сьогодні + 7, але не раніше кінця року', () => {
    expect(minWindowLastDay('2027-03-10', '2026-12-31')).toBe('2027-03-17');
    expect(minWindowLastDay('2026-12-16', '2026-12-31')).toBe('2026-12-31');
    expect(minWindowLastDay(null, '2026-12-31')).toBeNull();
  });

  it('перевірка дня: порожньо, раніше межі, рівно межа, задалеко, невідомі дати', () => {
    expect(windowEndProblem('', '2027-03-10', '2026-12-31')).toBe('missing');
    expect(windowEndProblem('2027-03-16', '2027-03-10', '2026-12-31')).toBe('tooEarly');
    expect(windowEndProblem('2027-03-17', '2027-03-10', '2026-12-31')).toBeNull();
    expect(windowEndProblem('2037-12-31', '2027-03-10', '2026-12-31')).toBe('tooLate');
    expect(windowEndProblem('2027-03-17', null, '2026-12-31')).toBe('unknown');
    expect(windowEndProblem('2027-03-17', '2027-03-10', null)).toBe('unknown');
  });

  it('зміщення — дні від кінця року; сьогодні — дата майданчика', () => {
    expect(daysBetween('2026-12-31', '2027-03-17')).toBe(76);
    expect(daysBetween('x', '2027-03-17')).toBeNull();
    // 20:00 UTC 16.12 — уже 17.12 у +05.
    expect(siteToday('Asia/Aqtau', new Date('2026-12-16T20:00:00Z'))).toBe('2026-12-17');
  });

  it('ключ стану — під префіксом проєкту (перечитування переліку перечитує й стан)', () => {
    expect(unarchiveStateKey(7)).toEqual(['projects', 7, 'unarchive']);
  });
});
