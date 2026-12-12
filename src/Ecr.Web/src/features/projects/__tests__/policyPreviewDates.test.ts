import { describe, expect, it } from 'vitest';
import type { PeriodCalendarDto } from '@/api/types';
import { calendarPeriods, projectBasis, yearHoldOf } from '@/features/projects/policyCalendarModel';
import { addDays, policyDates, siteDateOf } from '@/features/projects/policyPreviewDates';

/**
 * Приймання 08.11, f5: прев'ю дат політики рахує РІВНО як сервер.
 *
 * ⛔ Дзеркало `Period.RecomputeBoundaries` (Ecr.Domain): відкриття — `PeriodStart + OpenOffsetDays`, пізні правки —
 * `PeriodEnd + GraceOffsetDays`, закриття — `PeriodEnd + HardCloseOffsetDays` (без прихованого «+1», Q-337);
 * вікно року — `YearGraceWindow.For`: `31.12.2026 + 45 → 14.02.2027 включно` (приклад із коментаря сервера).
 */
const std = { openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 };

const calendar = {
  projectId: 5,
  periodKind: 'Monthly',
  currentPeriodMode: 'Auto',
  timeZoneId: 'Asia/Atyrau',
  policy: { id: 7, code: 'STD', openOffsetDays: -2, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 },
  periods: [
    // Порядок навмисно змішаний: календар сортується за ключем.
    { id: 11, periodKey: 202611, year: 2026, sequence: 11, state: 'Scheduled', isCurrent: false, periodEnd: '2026-11-30', startsAt: '2026-10-30T00:00:00+05:00', graceEndsAt: null, endsAt: '2027-01-14T00:00:00+05:00', reopenedUntil: null },
    { id: 9, periodKey: 202609, year: 2026, sequence: 9, state: 'Closed', isCurrent: false, periodEnd: '2026-09-30', startsAt: '2026-08-30T00:00:00+05:00', graceEndsAt: null, endsAt: '2026-11-14T00:00:00+05:00', reopenedUntil: null },
    { id: 10, periodKey: 202610, year: 2026, sequence: 10, state: 'Open', isCurrent: true, periodEnd: '2026-10-31', startsAt: '2026-09-29T00:00:00+05:00', graceEndsAt: null, endsAt: '2026-12-15T00:00:00+05:00', reopenedUntil: null },
    { id: 12, periodKey: 202612, year: 2026, sequence: 12, state: 'Scheduled', isCurrent: false, periodEnd: '2026-12-31', startsAt: '2026-11-29T00:00:00+05:00', graceEndsAt: null, endsAt: '2027-02-14T00:00:00+05:00', reopenedUntil: null },
  ],
} as unknown as PeriodCalendarDto;

describe('прев\'ю дат політики — серверне правило', () => {
  it('жовтень 2026, 0/15/45: відкрито 01.10, пізні правки з 15.11, закрито з 15.12', () => {
    expect(policyDates({ periodKey: 202610, periodStart: '2026-10-01', periodEnd: '2026-10-31' }, std)).toEqual({
      periodKey: 202610,
      opensOn: '2026-10-01',
      lateFrom: '2026-11-15',
      locksOn: '2026-12-15',
    });
  });

  it('від\'ємний зсув відкриття і перехід року', () => {
    const dates = policyDates(
      { periodKey: 202612, periodStart: '2026-12-01', periodEnd: '2026-12-31' },
      { ...std, openOffsetDays: -5, hardCloseOffsetDays: 60 },
    );

    expect(dates.opensOn).toBe('2026-11-26');
    expect(dates.locksOn).toBe('2027-03-01');
  });

  it('вікно року: 31.12.2026 + 45 → 14.02.2027 включно; від\'ємне — без вікна', () => {
    // ✎ policy-calendar: вікно року — `yearHoldOf` моделі календаря (зразок: зміщення чернетки).
    const sample = { ...projectBasis(calendar, '2026-12-12')!, enforcedYearGrace: null };
    expect(yearHoldOf(sample, std).until).toBe('2027-02-14');
    expect(yearHoldOf(sample, { ...std, yearGraceOffsetDays: -3 }).until).toBe('2026-12-31');
  });

  it('addDays — календарні доби, лютий високосного року', () => {
    expect(addDays('2028-02-28', 1)).toBe('2028-02-29');
    expect(addDays('2027-02-28', 1)).toBe('2027-03-01');
  });

  // ✎ policy-calendar: `previewPeriods` (поточний і наступний) замінив `calendarPeriods` — усі періоди календаря.
  it('періоди календаря за ключем; початок — день після кінця попереднього', () => {
    expect(calendarPeriods(calendar).map(({ periodKey, periodStart, periodEnd }) => ({ periodKey, periodStart, periodEnd }))).toEqual([
      { periodKey: 202609, periodStart: '2026-09-01', periodEnd: '2026-09-30' },
      { periodKey: 202610, periodStart: '2026-10-01', periodEnd: '2026-10-31' },
      { periodKey: 202611, periodStart: '2026-11-01', periodEnd: '2026-11-30' },
      { periodKey: 202612, periodStart: '2026-12-01', periodEnd: '2026-12-31' },
    ]);
    expect(projectBasis(calendar, '2026-12-12')?.projectEnd).toBe('2026-12-31');
  });

  it('початок ПЕРШОГО періоду — дата startsAt за майданчиком мінус зсув відкриття чинної політики', () => {
    // 202609: startsAt 30.08 (зсув −2) → календарний початок 01.09.
    expect(calendarPeriods(calendar)[0]?.periodStart).toBe('2026-09-01');
  });

  it('startsAt у UTC (Z) читається поясом майданчика, а не браузера', () => {
    // 31.08 19:00 UTC = 01.09 00:00 у Asia/Atyrau (+05:00).
    expect(siteDateOf('2026-08-31T19:00:00Z', 'Asia/Atyrau')).toBe('2026-09-01');
  });
});
