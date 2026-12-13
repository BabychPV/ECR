import { describe, expect, it } from 'vitest';
import type { PeriodCalendarDto } from '@/api/types';
import {
  axisFor,
  lockedSegments,
  calendarPeriods,
  currentIndex,
  derivedPhase,
  draftOffsets,
  laneSummary,
  laneSegments,
  monthSegments,
  projectBasis,
  projectedPhase,
  sameOffsets,
  sampleBasis,
  saveImpact,
  visibleRange,
  windowOffsetOf,
  yearHoldOf,
  yearWindowRows,
  type CalendarBasis,
  type LaneRule,
} from '../policyCalendarModel';
import { policyDates, type PolicyOffsets } from '../policyPreviewDates';

/**
 * ✎ policy-calendar (12.12): чиста арифметика календаря політики — відрізки смуг, стан «сьогодні», підсумки доріжок і
 * вплив збереження. Правило — серверне (`Period.RecomputeBoundaries`, `PeriodStateCalculator`, `PeriodStateCatchUp`,
 * `YearEditWindowRule`); коди проєктів і політик — нейтральні зразки.
 */

type State = PeriodCalendarDto['periods'][number]['state'];

const Std: PolicyOffsets = { openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 };

function iso(y: number, m: number, d: number): string {
  return `${String(y)}-${String(m).padStart(2, '0')}-${String(d).padStart(2, '0')}`;
}

function lastDay(y: number, m: number): number {
  return new Date(Date.UTC(y, m, 0)).getUTCDate();
}

/** Місячний календар 2026 року; стан кожного місяця — `states[місяць]`, решта — Closed. */
function monthly(
  states: Record<number, State>,
  options: {
    readonly policy?: PolicyOffsets;
    readonly projectYearGrace?: number;
    /** ✎ project-window: чинне зміщення вікна проєкту (`effectiveWindowOffsetDays`); без нього — давнє поле. */
    readonly windowOffset?: number;
    readonly current?: number;
    readonly reopened?: readonly number[];
  } = {},
): PeriodCalendarDto {
  const policy = options.policy ?? Std;
  return {
    projectId: 5,
    periodKind: 'Monthly',
    currentPeriodMode: 'Auto',
    timeZoneId: 'Asia/Atyrau',
    policy: { id: 7, code: 'STD', ...policy },
    projectYearGraceOffsetDays: options.projectYearGrace ?? policy.yearGraceOffsetDays,
    ...(options.windowOffset === undefined ? {} : { effectiveWindowOffsetDays: options.windowOffset }),
    periods: Array.from({ length: 12 }, (_, index) => {
      const month = index + 1;
      return {
        id: month,
        periodKey: 202600 + month,
        year: 2026,
        sequence: month,
        state: states[month] ?? 'Closed',
        isCurrent: options.current === month,
        periodEnd: iso(2026, month, lastDay(2026, month)),
        startsAt: `${iso(2026, month, 1)}T00:00:00+05:00`,
        graceEndsAt: null,
        endsAt: `${iso(2026, month, 1)}T00:00:00+05:00`,
        reopenedUntil: options.reopened?.includes(month) === true ? '2026-12-31T00:00:00+05:00' : null,
      };
    }),
  } as unknown as PeriodCalendarDto;
}

/** Стани 12.12.2026 за 0/15/45: січень–вересень закриті, жовтень пізні, листопад і грудень відкриті. */
const December = { 10: 'Grace', 11: 'Open', 12: 'Open' } as const satisfies Record<number, State>;

function basisOf(calendar: PeriodCalendarDto, today: string, rederives = true): CalendarBasis {
  const basis = projectBasis(calendar, today, { rederives });
  if (basis === null) throw new Error('порожній календар');
  return basis;
}

describe('межі й відрізки смуги', () => {
  it('лютий звичайного й високосного року: межі від останнього дня місяця', () => {
    const offsets = { ...Std, graceOffsetDays: 0, hardCloseOffsetDays: 1 };
    const common = sampleBasis('2026-06-01').periods[1]!;
    const leap = sampleBasis('2024-06-01').periods[1]!;

    expect(common.periodEnd).toBe('2026-02-28');
    expect(leap.periodEnd).toBe('2024-02-29');
    expect(policyDates(common, offsets)).toMatchObject({ lateFrom: '2026-02-28', locksOn: '2026-03-01' });
    expect(policyDates(leap, offsets)).toMatchObject({ lateFrom: '2024-02-29', locksOn: '2024-03-01' });
  });

  it('межа року: грудень закривається в наступному році, вісь тягнеться до хвоста', () => {
    const basis = basisOf(monthly(December), '2026-12-12');
    const dates = policyDates(basis.periods[11]!, Std);

    expect(dates).toMatchObject({ opensOn: '2026-12-01', lateFrom: '2027-01-15', locksOn: '2027-02-14' });
    // Хвіст: 14.02.2027 (блокування грудня) і 31.12 + 45 + 1 = 15.02.2027 → лютий наступного року включно.
    const axis = axisFor(basis, Std);
    expect(axis.start).toBe('2026-01-01');
    expect(axis.end).toBe('2027-03-01');
    expect(axis.months).toHaveLength(14);
  });

  it('від\'ємний зсув відкриття: січень відкривається в грудні, вісь починається з попереднього місяця', () => {
    const offsets = { ...Std, openOffsetDays: -3 };
    const basis = sampleBasis('2026-06-15');

    expect(policyDates(basis.periods[0]!, offsets).opensOn).toBe('2025-12-29');
    expect(axisFor(basis, offsets).start).toBe('2025-12-01');
  });

  it('чотири відрізки по черзі: ще не відкрито → вчасно → пізні → заблоковано', () => {
    const basis = sampleBasis('2026-06-15');
    const axis = axisFor(basis, Std);
    const march = basis.periods[2]!;

    expect(monthSegments(march, Std, null, axis)).toEqual([
      { phase: 'notOpen', from: '2026-01-01', to: '2026-03-01' },
      { phase: 'onTime', from: '2026-03-01', to: '2026-04-15' },
      { phase: 'late', from: '2026-04-15', to: '2026-05-15' },
      { phase: 'locked', from: '2026-05-15', to: axis.end },
    ]);
  });

  it('пільговий строк довший за блокування: між блокуванням і «пізніми» місяць Open — як рахує сервер', () => {
    const offsets = { ...Std, graceOffsetDays: 30, hardCloseOffsetDays: 10 };
    const january = sampleBasis('2026-06-15').periods[0]!;
    const dates = policyDates(january, offsets);

    expect(dates).toMatchObject({ lateFrom: '2026-03-02', locksOn: '2026-02-10' });
    expect(derivedPhase(dates, '2026-02-15', null, january.periodEnd)).toBe('onTime');
    expect(derivedPhase(dates, '2026-03-02', null, january.periodEnd)).toBe('locked');
  });

  it('вікно року тримає заблокований місяць року в пізніх правках до кінця зміщення включно', () => {
    const basis = basisOf(monthly(December), '2027-01-20');
    const october = basis.periods[9]!;
    const dates = policyDates(october, Std);
    const hold = yearHoldOf(basis);

    expect(hold).toEqual({ projectEnd: '2026-12-31', from: '2027-01-01', until: '2027-02-14' });
    expect(derivedPhase(dates, '2026-12-20', hold, october.periodEnd)).toBe('locked');
    expect(derivedPhase(dates, '2027-01-20', hold, october.periodEnd)).toBe('late');
    expect(derivedPhase(dates, '2027-02-14', hold, october.periodEnd)).toBe('late');
    expect(derivedPhase(dates, '2027-02-15', hold, october.periodEnd)).toBe('locked');
  });
});

describe('квартальний і річний календарі', () => {
  it('квартал: початок — день після кінця попереднього, межі від кінця кварталу', () => {
    const calendar = {
      ...monthly({}),
      periodKind: 'Quarterly',
      periods: [3, 6, 9, 12].map((month, index) => ({
        ...monthly({}).periods[0]!,
        id: index + 1,
        periodKey: 202601 + index,
        sequence: index + 1,
        state: index === 3 ? 'Open' : 'Closed',
        periodEnd: iso(2026, month, lastDay(2026, month)),
        startsAt: `${iso(2026, month - 2, 1)}T00:00:00+05:00`,
      })),
    } as unknown as PeriodCalendarDto;

    const periods = calendarPeriods(calendar);
    expect(periods.map((p) => p.periodStart)).toEqual(['2026-01-01', '2026-04-01', '2026-07-01', '2026-10-01']);
    expect(policyDates(periods[1]!, Std)).toMatchObject({ opensOn: '2026-04-01', lateFrom: '2026-07-15', locksOn: '2026-08-14' });
    expect(projectBasis(calendar, '2026-12-12')?.kind).toBe('Quarterly');
  });

  it('рік: один період 01.01–31.12', () => {
    const calendar = {
      ...monthly({}),
      periodKind: 'Yearly',
      periods: [{ ...monthly({ 12: 'Open' }).periods[11]!, periodKey: 202601, sequence: 1, startsAt: '2026-01-01T00:00:00+05:00' }],
    } as unknown as PeriodCalendarDto;

    const periods = calendarPeriods(calendar);
    expect(periods).toHaveLength(1);
    expect(periods[0]).toMatchObject({ periodStart: '2026-01-01', periodEnd: '2026-12-31' });
  });

  it('проєкт без періодів — основи немає (діалог бере зразковий рік)', () => {
    expect(projectBasis({ ...monthly({}), periods: [] } as PeriodCalendarDto, '2026-12-12')).toBeNull();
    const sample = sampleBasis('2026-12-12');
    expect(sample.periods).toHaveLength(12);
    expect(sample.source).toBe('sample');
    expect(currentIndex(sample)).toBe(11);
  });
});

describe('стан після збереження і вплив', () => {
  it('вплив: лише місяці, чий стан зміниться сьогодні, від збереженого стану', () => {
    const basis = basisOf(monthly(December), '2026-12-12');
    const draft = { ...Std, graceOffsetDays: 10, hardCloseOffsetDays: 40 };

    expect(saveImpact(basis, draft)).toEqual([
      { periodKey: 202610, from: 'late', to: 'locked' },
      { periodKey: 202611, from: 'onTime', to: 'late' },
    ]);
  });

  it('заблокований місяць не «відкривається» ніколи, навіть коли нові межі його відпустили б', () => {
    const basis = basisOf(monthly(December), '2026-12-12');
    const draft = { ...Std, hardCloseOffsetDays: 200, graceOffsetDays: 150 };
    const september = basis.periods[8]!;

    expect(derivedPhase(policyDates(september, draft), basis.today, null, september.periodEnd)).toBe('onTime');
    expect(projectedPhase(basis, september, draft)).toBe('locked');
    expect(saveImpact(basis, draft).map((row) => row.periodKey)).not.toContain(202609);
    // Жовтень (Grace) за відпущеною політикою повертається у вчасні — в обидва боки, як `PeriodStateCatchUp`.
    expect(saveImpact(basis, draft)).toContainEqual({ periodKey: 202610, from: 'late', to: 'onTime' });
  });

  it('перевідкритий місяць і неактивний проєкт від зсувів не залежать', () => {
    const draft = { ...Std, hardCloseOffsetDays: 20, graceOffsetDays: 5 };

    const reopened = basisOf(monthly(December, { reopened: [10] }), '2026-12-12');
    expect(saveImpact(reopened, draft).map((row) => row.periodKey)).not.toContain(202610);

    const inactive = basisOf(monthly(December), '2026-12-12', false);
    expect(saveImpact(inactive, draft)).toEqual([]);
  });

  it('незмінна чернетка — нічого не міняється; зразок — впливу немає', () => {
    expect(saveImpact(basisOf(monthly(December), '2026-12-12'), Std)).toEqual([]);
    expect(saveImpact(sampleBasis('2026-12-12'), { ...Std, hardCloseOffsetDays: 1 })).toEqual([]);
    expect(sameOffsets(draftOffsets({ ...Std, openOffsetDays: null }), Std)).toBe(true);
    // Число «Year grace» політики лишається в тілі запиту: воно йде назад незмінним і теж порівнюється.
    expect(sameOffsets({ ...Std, yearGraceOffsetDays: 60 }, Std)).toBe(false);
  });
});

describe('підсумок доріжки й видимі рядки', () => {
  it('вчасно / пізні зараз і найближча зміна з датою', () => {
    const summary = laneSummary(basisOf(monthly(December), '2026-12-12'), Std);

    expect(summary.onTime).toEqual([202611, 202612]);
    expect(summary.late).toEqual([202610]);
    // 15.12: жовтень блокується, листопад стає пізнім — першим іде раніший місяць.
    expect(summary.next).toEqual({ periodKey: 202610, phase: 'locked', on: '2026-12-15' });
  });

  it('згорнута — поточний; розгорнута — поточний ±2; «усі» — усі', () => {
    const basis = basisOf(monthly(December, { current: 12 }), '2026-12-12');
    const current = currentIndex(basis);

    expect(current).toBe(11);
    expect(visibleRange(12, current, 'collapsed')).toEqual([11, 12]);
    expect(visibleRange(12, current, 'around')).toEqual([9, 12]);
    expect(visibleRange(12, 4, 'around')).toEqual([2, 7]);
    expect(visibleRange(12, current, 'all')).toEqual([0, 12]);
  });
});

describe('вікно проєкту й правило «усе вікно»', () => {
  it('зразок: відкрито до кінця року, пізні — до кінця типового вікна (45 діб) включно, далі заблоковано', () => {
    const basis = sampleBasis('2026-12-12');
    const [row] = yearWindowRows(basis, axisFor(basis, Std));

    expect(windowOffsetOf(basis)).toBe(45);
    expect(row).toMatchObject({ year: 2026, yearEnd: '2026-12-31', lateUntil: '2027-02-14', phase: 'onTime' });
    expect(row?.next).toEqual({ phase: 'late', on: '2027-01-01' });
    expect(row?.segments.map((segment) => segment.phase)).toEqual(['onTime', 'late', 'locked']);
  });

  it('число «Year grace» політики на календар не діє: вікно й хвіст осі — за чинним зміщенням проєкту', () => {
    const calendar = monthly(December, { policy: { ...Std, yearGraceOffsetDays: 60 }, projectYearGrace: 45 });
    const basis = basisOf(calendar, '2027-01-20');
    const draft = { ...Std, yearGraceOffsetDays: 60 };
    const [row] = yearWindowRows(basis, axisFor(basis, draft));

    expect(basis.windowOffsetDays).toBe(45);
    expect(row).toMatchObject({ lateUntil: '2027-02-14', phase: 'late' });
    expect(row?.next).toEqual({ phase: 'locked', on: '2027-02-15' });
    expect(yearHoldOf(basis).until).toBe('2027-02-14');
    expect(axisFor(basis, draft).end).toBe('2027-03-01');
  });

  it('чинне зміщення вікна (`effectiveWindowOffsetDays`) важить більше за давнє поле; хвіст осі — до кінця вікна', () => {
    const basis = basisOf(monthly(December, { projectYearGrace: 45, windowOffset: 200 }), '2026-12-12');
    const axis = axisFor(basis, Std);

    expect(basis.windowOffsetDays).toBe(200);
    // 31.12.2026 + 200 діб = 19.07.2027: вісь закінчується першим днем місяця після кінця вікна.
    expect(yearHoldOf(basis).until).toBe('2027-07-19');
    expect(axis.end).toBe('2027-08-01');
    expect(axis.months).toHaveLength(19);
    expect(axis.months.at(-1)).toBe('2027-07-01');
  });

  it('шаблон із власним вужчим вікном: пізні правки правила «усе вікно» — до ЙОГО кінця, а не проєктного', () => {
    const basis = basisOf(monthly(December, { windowOffset: 200 }), '2027-02-01');
    const axis = axisFor(basis, Std);

    expect(yearWindowRows(basis, axis)[0]).toMatchObject({ lateUntil: '2027-07-19', phase: 'late' });
    expect(yearWindowRows(basis, axis, 30)[0]).toMatchObject({ lateUntil: '2027-01-30', phase: 'locked' });
  });

  it('зміна лише числа «Year grace» політики не потрапляє у вплив проєкту', () => {
    const basis = basisOf(monthly(December), '2027-01-20');
    const states = basis.periods.map((period) => projectedPhase(basis, period, Std));
    const calendar = monthly(
      Object.fromEntries(states.map((phase, index) => [index + 1, phase === 'late' ? 'Grace' : phase === 'onTime' ? 'Open' : 'Closed'])),
    );

    expect(saveImpact(basisOf(calendar, '2027-01-20'), { ...Std, yearGraceOffsetDays: 5 })).toEqual([]);
    expect(saveImpact(basisOf(calendar, '2027-01-20'), { ...Std, yearGraceOffsetDays: 200 })).toEqual([]);
  });
});

describe('власне помісячне правило шаблону (TemplatePeriodRule.Monthly)', () => {
  const Wide: PolicyOffsets = { openOffsetDays: 0, graceOffsetDays: 30, hardCloseOffsetDays: 90, yearGraceOffsetDays: 45 };
  const own = (windowOffsetDays: number, hold = true): LaneRule => ({ own: true, windowOffsetDays, hold });

  it('стан — лише за датами: збережений Closed проєкту на доріжку не діє', () => {
    // Проєкт закрив жовтень (0/15/45), а правило шаблону 0/30/90 тримає його в пізніх правках до 29.01.2027.
    const basis = basisOf(monthly({ 11: 'Grace', 12: 'Open' }), '2026-12-20');
    const october = basis.periods[9]!;

    expect(october.state).toBe('Closed');
    expect(projectedPhase(basis, october, Wide)).toBe('locked');
    expect(projectedPhase(basis, october, Wide, own(45))).toBe('late');
  });

  it('межі обрізані кінцем вікна шаблону: грудень блокується не 31.03, а наступного дня після вікна', () => {
    const basis = basisOf(monthly(December, { windowOffset: 45 }), '2026-12-12');
    const december = basis.periods[11]!;
    const axis = axisFor(basis, Std, [Wide]);

    const segments = laneSegments(basis, december, Wide, own(20), axis).filter((segment) => segment.from < segment.to);

    // Вікно шаблону: 31.12.2026 + 20 діб = 20.01.2027 включно; «пізні» з 30.01 обрізані до 21.01 — тобто їх немає.
    expect(segments.map((segment) => [segment.phase, segment.from, segment.to])).toEqual([
      ['notOpen', axis.start, '2026-12-01'],
      ['onTime', '2026-12-01', '2027-01-21'],
      ['locked', '2027-01-21', axis.end],
    ]);
  });

  it('вимкнене автоповернення: після блокування місяць року в пізні правки не повертається', () => {
    const basis = basisOf(monthly(December, { windowOffset: 45 }), '2027-01-20');
    const october = basis.periods[9]!;

    expect(projectedPhase(basis, october, Std, own(45, true))).toBe('late');
    expect(projectedPhase(basis, october, Std, own(45, false))).toBe('locked');
  });

  it('ручне перевідкриття місяця піднімає «заблоковано» до пізніх правок; неактивний проєкт — збережений стан', () => {
    const reopened = basisOf(monthly(December, { reopened: [3] }), '2026-12-12');
    expect(projectedPhase(reopened, reopened.periods[2]!, Std, own(45))).toBe('late');
    expect(projectedPhase(reopened, reopened.periods[1]!, Std, own(45))).toBe('locked');

    const inactive = basisOf(monthly(December), '2026-12-12', false);
    expect(projectedPhase(inactive, inactive.periods[10]!, Wide, own(45))).toBe('onTime');
    expect(projectedPhase(inactive, inactive.periods[9]!, Wide, own(45))).toBe('late');
    expect(projectedPhase(inactive, inactive.periods[0]!, Wide, own(45))).toBe('locked');
  });

  it('підсумок доріжки рахується за правилом шаблону', () => {
    const basis = basisOf(monthly(December), '2026-12-12');

    // 0/30/90 на 12.12: вересень (блокується 29.12) і жовтень — пізні; листопад і грудень — вчасно.
    expect(laneSummary(basis, Wide, own(45))).toMatchObject({ onTime: [202611, 202612], late: [202609, 202610] });
    expect(laneSummary(basis, Std).late).toEqual([202610]);
  });
});

describe('заблокований місяць — фактичні межі сервера (UAT 12.12)', () => {
  it('смуга: вчасно до graceEndsAt, пізно до endsAt, далі заблоковано — незалежно від чернетки', () => {
    const calendar = monthly(December);
    const march = calendar.periods[2]!;
    (march as { graceEndsAt: string | null }).graceEndsAt = '2026-04-06T00:00:00+05:00';
    (march as { endsAt: string }).endsAt = '2026-04-11T00:00:00+05:00';
    const basis = basisOf(calendar, '2026-12-12');
    const axis = axisFor(basis, Std);

    const segments = lockedSegments(basis.periods[2]!, axis).filter((segment) => segment.from < segment.to);

    expect(segments.map((segment) => [segment.phase, segment.from, segment.to])).toEqual([
      ['notOpen', axis.start, '2026-03-01'],
      ['onTime', '2026-03-01', '2026-04-06'],
      ['late', '2026-04-06', '2026-04-11'],
      ['locked', '2026-04-11', axis.end],
    ]);
  });

  it('без збережених меж (зразок) — суцільно заблоковано від початку місяця', () => {
    const basis = basisOf(monthly(December), '2026-12-12');
    const axis = axisFor(basis, Std);
    const bare = { ...basis.periods[2]!, actual: null };

    expect(lockedSegments(bare, axis)).toEqual([{ phase: 'locked', from: '2026-03-01', to: axis.end }]);
  });
});
