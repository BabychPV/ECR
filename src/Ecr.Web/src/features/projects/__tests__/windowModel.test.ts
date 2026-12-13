import { describe, expect, it } from 'vitest';
import {
  projectYearRange,
  ruleDraftOf,
  ruleKindOf,
  ruleProblem,
  ruleRequest,
  sameRule,
  windowLastDay,
} from '@/features/projects/windowModel';

/**
 * ✎ project-window (етап 2, клієнт): чисті правила показу вікна й правила шаблону. Числа вікна рахує сервер — тут лише
 * переклад виключної межі в дату майданчика і тіло запиту правила.
 */
describe('windowLastDay', () => {
  it('виключна межа сервера — це останній день ВКЛЮЧНО датою майданчика', () => {
    // 15.02.2027 00:00 в Атирау (+05:00) = 14.02.2027 19:00Z; останній день вікна — 14 лютого.
    expect(windowLastDay('2027-02-14T19:00:00Z', 'Asia/Atyrau')).toBe('2027-02-14');
    // Мутація «без −1 мс» дала б 15 лютого.
    expect(windowLastDay('2027-02-15T00:00:00Z', 'UTC')).toBe('2027-02-14');
  });

  it('межі немає або вона не читається — null', () => {
    expect(windowLastDay(null, 'UTC')).toBeNull();
    expect(windowLastDay(undefined, 'UTC')).toBeNull();
    expect(windowLastDay('not a date', 'UTC')).toBeNull();
  });
});

describe('projectYearRange', () => {
  const period = (month: number, startsAt: string, periodEnd: string) => ({ periodKey: 202600 + month, startsAt, periodEnd });

  it('рік проєкту — від початку першого періоду до кінця останнього, хоч у якому порядку їх віддано', () => {
    const range = projectYearRange({
      timeZoneId: 'Asia/Atyrau',
      policy: { openOffsetDays: 0 },
      periods: [period(12, '2026-12-01T00:00:00+05:00', '2026-12-31'), period(1, '2026-01-01T00:00:00+05:00', '2026-01-31')],
    });
    expect(range).toEqual({ from: '2026-01-01', to: '2026-12-31' });
  });

  it('зсув відкриття політики знімається з дати відкриття першого періоду', () => {
    const range = projectYearRange({
      timeZoneId: 'UTC',
      policy: { openOffsetDays: 3 },
      periods: [period(1, '2026-01-04T00:00:00Z', '2026-01-31')],
    });
    expect(range?.from).toBe('2026-01-01');
  });

  it('календаря або періодів немає — null', () => {
    expect(projectYearRange(undefined)).toBeNull();
    expect(projectYearRange({ timeZoneId: 'UTC', policy: { openOffsetDays: 0 }, periods: [] })).toBeNull();
  });
});

describe('правило шаблону', () => {
  const inherit = { ruleKind: 'Inherit', periodPolicyId: null, windowOffsetDays: null, yearEndAutoReopen: null, yearEditWindow: false } as const;

  it('старіший сервер без ruleKind: діє прапорець шаблону, і лише в місячному проєкті', () => {
    expect(ruleKindOf({ yearEditWindow: true })).toBe('WholeWindowYearData');
    expect(ruleKindOf({ yearEditWindow: true }, false)).toBe('Inherit');
    expect(ruleKindOf({ ruleKind: 'Monthly', yearEditWindow: true })).toBe('Monthly');
  });

  it('чернетка зі збереженого: без власного зміщення в полі стоїть число проєкту', () => {
    expect(ruleDraftOf(inherit, 45)).toEqual({ kind: 'Inherit', periodPolicyId: null, ownWindow: false, windowOffsetDays: 45, yearEndAutoReopen: null });
    expect(ruleDraftOf({ ...inherit, windowOffsetDays: 10 }, 45)).toMatchObject({ ownWindow: true, windowOffsetDays: 10 });
  });

  it('помісячному правилу потрібна політика; власне вікно — від 0 до вікна проєкту', () => {
    const draft = ruleDraftOf(inherit, 45);
    expect(ruleProblem({ ...draft, kind: 'Monthly' }, 45)).toBe('policy');
    expect(ruleProblem({ ...draft, kind: 'Monthly', periodPolicyId: 7 }, 45)).toBeNull();
    expect(ruleProblem({ ...draft, ownWindow: true, windowOffsetDays: 46 }, 45)).toBe('window');
    expect(ruleProblem({ ...draft, ownWindow: true, windowOffsetDays: 45 }, 45)).toBeNull();
    expect(ruleProblem({ ...draft, ownWindow: true, windowOffsetDays: null }, 45)).toBe('window');
    expect(ruleProblem({ ...draft, ownWindow: true, windowOffsetDays: 1.5 }, 45)).toBe('window');
    // Число в полі не заважає, доки вікно «як у проєкті».
    expect(ruleProblem({ ...draft, ownWindow: false, windowOffsetDays: 999 }, 45)).toBeNull();
  });

  it('тіло запиту: політика й автоповернення — лише помісячному правилу; «як у проєкті» шле null замість числа', () => {
    const draft = { kind: 'Monthly', periodPolicyId: 7, ownWindow: true, windowOffsetDays: 10, yearEndAutoReopen: false } as const;
    expect(ruleRequest(draft)).toEqual({ ruleKind: 'Monthly', periodPolicyId: 7, windowOffsetDays: 10, yearEndAutoReopen: false });
    expect(ruleRequest({ ...draft, kind: 'WholeWindowAll' })).toEqual({
      ruleKind: 'WholeWindowAll', periodPolicyId: null, windowOffsetDays: 10, yearEndAutoReopen: null,
    });
    expect(ruleRequest({ ...draft, ownWindow: false })).toMatchObject({ windowOffsetDays: null });
  });

  it('те саме правило — нема чого зберігати', () => {
    const saved = ruleRequest(ruleDraftOf(inherit, 45));
    expect(sameRule(saved, ruleRequest(ruleDraftOf(inherit, 45)))).toBe(true);
    expect(sameRule(saved, { ...saved, windowOffsetDays: 10 })).toBe(false);
    expect(sameRule(saved, { ...saved, ruleKind: 'WholeWindowAll' })).toBe(false);
  });
});
