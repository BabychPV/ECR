import type { PeriodCalendarDto, PeriodPolicyDto } from '@/api/types';
import {
  addDays,
  policyDates,
  siteDateOf,
  utcMidnight,
  type PolicyOffsets,
  type PreviewDates,
  type PreviewPeriod,
} from './policyPreviewDates';

/*
 * ✎ policy-calendar (12.12, макет погоджено власником): календар політики з доріжкою на кожен шаблон проєкту.
 *
 * Тут — лише чиста арифметика дат (`yyyy-MM-dd`, як у `policyPreviewDates.ts`): відрізки смуг, стан «сьогодні», підсумки
 * доріжок і перелік місяців, чий стан зміниться при збереженні. Компоненти лише малюють те, що порахувано тут, —
 * так кожне правило перевіряється модульним тестом, а не очима на знімку.
 *
 * ⛔ Правило станів — рівно серверне:
 *   - межі місяця — `Period.RecomputeBoundaries` (див. `policyDates`);
 *   - стан на дату — `PeriodStateCalculator.Calculate`: до відкриття — Scheduled, до пізніх — Open, до блокування — Grace,
 *     далі Closed; після кінця року й до кінця річного зміщення місяці року тримає `YearGraceWindow.HoldsInGrace`;
 *   - збереження політики — `PeriodStateCatchUp.ApplyAsync`: незаблокований і неперевідкритий місяць отримує стан нових меж
 *     В ОБИДВА БОКИ, а `Closed` і перевідкритий — ні (назад веде лише Reopen на вкладці Periods); неактивний проєкт —
 *     нічого не змінює;
 *   - вікно року шаблону (`YearEditWindowRule`): відкрито до кінця року, пізні правки — до кінця року + зміщення включно,
 *     далі закрито. Діє лише в місячному проєкті (`YearEditWindowFacts.Decide`).
 */

/** Фаза смуги — людська назва стану періоду. */
export type Phase = 'notOpen' | 'onTime' | 'late' | 'locked';

/** Порядок фаз — як у легенді й на смузі. */
export const Phases: readonly Phase[] = ['notOpen', 'onTime', 'late', 'locked'];

type PeriodState = PeriodCalendarDto['periods'][number]['state'];
type PeriodKind = PeriodCalendarDto['periodKind'];

/** Збережений стан сервера → фаза. */
export function phaseOfState(state: PeriodState): Phase {
  switch (state) {
    case 'Scheduled':
      return 'notOpen';
    case 'Open':
      return 'onTime';
    case 'Grace':
      return 'late';
    default:
      return 'locked';
  }
}

/** Чернетка чотирьох зсувів: порожнє поле — `null` (тіло запиту шле `0`, як і раніше). */
export interface PolicyDraft {
  readonly openOffsetDays: number | null;
  readonly graceOffsetDays: number | null;
  readonly hardCloseOffsetDays: number | null;
  readonly yearGraceOffsetDays: number | null;
}

/** Зсуви чернетки для розрахунку й тіла запиту: порожнє — `0`. */
export function draftOffsets(draft: PolicyDraft): PolicyOffsets {
  return {
    openOffsetDays: draft.openOffsetDays ?? 0,
    graceOffsetDays: draft.graceOffsetDays ?? 0,
    hardCloseOffsetDays: draft.hardCloseOffsetDays ?? 0,
    yearGraceOffsetDays: draft.yearGraceOffsetDays ?? 0,
  };
}

/** Збережена політика як чернетка. */
export function draftOf(policy: PeriodPolicyDto): PolicyDraft {
  return {
    openOffsetDays: policy.openOffsetDays,
    graceOffsetDays: policy.graceOffsetDays,
    hardCloseOffsetDays: policy.hardCloseOffsetDays,
    yearGraceOffsetDays: policy.yearGraceOffsetDays,
  };
}

/** Чи чернетка дає ті самі зсуви, що й збережена політика (тоді попередження про збереження не потрібне). */
export function sameOffsets(a: PolicyOffsets, b: PolicyOffsets): boolean {
  return (
    a.openOffsetDays === b.openOffsetDays &&
    a.graceOffsetDays === b.graceOffsetDays &&
    a.hardCloseOffsetDays === b.hardCloseOffsetDays &&
    a.yearGraceOffsetDays === b.yearGraceOffsetDays
  );
}

/** Період доріжки: календарні межі, збережений стан (зразок — `null`) і чи його перевідкрито. */
export interface LanePeriod extends PreviewPeriod {
  readonly state: PeriodState | null;
  readonly reopened: boolean;
  readonly isCurrent: boolean;
  /**
   * UAT 12.12: ФАКТИЧНІ межі місяця, збережені сервером (`startsAt`, `graceEndsAt`, `endsAt` календаря) — за ними
   * малюється смуга заблокованого місяця: його межі зсуви чернетки вже не рухають. Зразок — `null`.
   */
  readonly actual?: PreviewDates | null;
}

/** Основа календаря: періоди проєкту або зразковий рік. */
export interface CalendarBasis {
  readonly source: 'project' | 'sample';
  readonly kind: PeriodKind;
  readonly periods: readonly LanePeriod[];
  /** Останній день року проєкту (`Project.PeriodEnd`) — кінець останнього періоду; у зразку 31.12. */
  readonly projectEnd: string;
  /** Сьогодні за майданчиком проєкту (`yyyy-MM-dd`). */
  readonly today: string;
  /**
   * Річне зміщення, яке сервер ЗАСТОСОВУЄ до проєкту, — `Project.YearGraceOffsetDays` (`projectYearGraceOffsetDays`
   * календаря): знімок політики на мить створення, і зміна політики його не рухає. Вікно року шаблону, утримання місяців
   * року в пізніх правках і хвіст осі для проєкту малюються за ним, а не за чернеткою. Зразок — `null`: тоді діє
   * чернетка (проєкт, створений із цією політикою).
   */
  readonly enforcedYearGrace: number | null;
  /** Збереження перераховує стани (`PeriodStateCatchUp` — лише активний проєкт). */
  readonly rederives: boolean;
}

const IsoDate = /^\d{4}-\d{2}-\d{2}/u;

function isoOf(value: string): string {
  return IsoDate.exec(value)?.[0] ?? value;
}

function pad(part: number, width: number): string {
  return String(part).padStart(width, '0');
}

/** Перший день місяця дати. */
export function monthStart(isoDate: string): string {
  return `${isoDate.slice(0, 7)}-01`;
}

/** Перший день наступного місяця. */
export function nextMonthStart(isoDate: string): string {
  const at = utcMidnight(isoDate) ?? new Date(Date.UTC(2026, 0, 1));
  const next = new Date(Date.UTC(at.getUTCFullYear(), at.getUTCMonth() + 1, 1));
  return `${pad(next.getUTCFullYear(), 4)}-${pad(next.getUTCMonth() + 1, 2)}-01`;
}

/** Діб від `from` до `to` (може бути від'ємним). */
export function daysBetween(from: string, to: string): number {
  const a = utcMidnight(from);
  const b = utcMidnight(to);
  if (a === null || b === null) return 0;
  return Math.round((b.getTime() - a.getTime()) / 86_400_000);
}

/** Сьогодні за поясом майданчика (`yyyy-MM-dd`). */
export function siteToday(timeZoneId: string, now: Date = new Date()): string | null {
  return siteDateOf(now.toISOString(), timeZoneId);
}

/**
 * Усі періоди календаря проєкту з календарним початком.
 *
 * ⚠ `PeriodDto` не має `PeriodStart` — той самий вивід, що в `previewPeriods`: періоди суміжні, початок — день після кінця
 * попереднього; початок ПЕРШОГО — `startsAt` мінус зсув відкриття чинної політики проєкту.
 */
/** Збережені сервером межі періоду в датах майданчика; нечитана дата — `null` (смуга лишиться суцільною). */
function actualDates(
  period: { readonly periodKey: number; readonly startsAt: string; readonly graceEndsAt: string | null; readonly endsAt: string },
  timeZoneId: string,
): PreviewDates | null {
  const opensOn = siteDateOf(period.startsAt, timeZoneId);
  const locksOn = siteDateOf(period.endsAt, timeZoneId);
  if (opensOn === null || locksOn === null) return null;

  const lateFrom = period.graceEndsAt === null ? locksOn : (siteDateOf(period.graceEndsAt, timeZoneId) ?? locksOn);
  return { periodKey: period.periodKey, opensOn, lateFrom, locksOn };
}

export function calendarPeriods(calendar: PeriodCalendarDto): LanePeriod[] {
  const sorted = [...calendar.periods].sort((a, b) => a.periodKey - b.periodKey);
  const result: LanePeriod[] = [];

  sorted.forEach((period, index) => {
    const previous = sorted[index - 1];
    let start: string | null;
    if (previous !== undefined) {
      start = addDays(isoOf(previous.periodEnd), 1);
    } else {
      const opened = siteDateOf(period.startsAt, calendar.timeZoneId);
      start = opened === null ? null : addDays(opened, -calendar.policy.openOffsetDays);
    }
    if (start === null) return;

    result.push({
      periodKey: period.periodKey,
      periodStart: start,
      periodEnd: isoOf(period.periodEnd),
      state: period.state,
      reopened: period.reopenedUntil !== null,
      isCurrent: period.isCurrent,
      actual: actualDates(period, calendar.timeZoneId),
    });
  });

  return result;
}

/** Основа з календаря проєкту; порожній календар — `null` (тоді зразок). */
export function projectBasis(
  calendar: PeriodCalendarDto,
  today: string,
  options: { readonly rederives?: boolean } = {},
): CalendarBasis | null {
  const periods = calendarPeriods(calendar);
  const last = periods.at(-1);
  if (last === undefined) return null;

  return {
    source: 'project',
    kind: calendar.periodKind,
    periods,
    projectEnd: last.periodEnd,
    today,
    enforcedYearGrace: calendar.projectYearGraceOffsetDays,
    rederives: options.rederives ?? true,
  };
}

/** Зразковий рік без проєкту: дванадцять місяців року, у якому `today`; кінець року — 31.12. */
export function sampleBasis(today: string): CalendarBasis {
  const at = utcMidnight(today) ?? new Date(Date.UTC(2026, 0, 1));
  const year = at.getUTCFullYear();
  const periods: LanePeriod[] = [];

  for (let month = 0; month < 12; month += 1) {
    const first = new Date(Date.UTC(year, month, 1));
    const last = new Date(Date.UTC(year, month + 1, 0));
    const periodStart = `${pad(year, 4)}-${pad(month + 1, 2)}-01`;
    const periodEnd = `${pad(year, 4)}-${pad(month + 1, 2)}-${pad(last.getUTCDate(), 2)}`;
    periods.push({
      periodKey: year * 100 + first.getUTCMonth() + 1,
      periodStart,
      periodEnd,
      state: null,
      reopened: false,
      isCurrent: periodStart <= today && today <= periodEnd,
    });
  }

  return {
    source: 'sample',
    kind: 'Monthly',
    periods,
    projectEnd: `${pad(year, 4)}-12-31`,
    today,
    enforcedYearGrace: null,
    rederives: true,
  };
}

/** Вікно року, що тримає місяці року в пізніх правках: від дня після кінця року до останнього дня включно. */
export interface YearHold {
  readonly projectEnd: string;
  readonly from: string;
  readonly until: string;
}

/** Річне зміщення, за яким рахується вікно року: проєкту — його власне, зразку — чернетки. */
export function yearGraceOf(basis: CalendarBasis, offsets: PolicyOffsets): number {
  return Math.max(0, basis.enforcedYearGrace ?? offsets.yearGraceOffsetDays);
}

/**
 * Чи проєкт тримає власне зміщення року, відмінне від збереженого або чернеткового значення політики: тоді поле
 * «Year grace» на нього не діє, і доріжка року каже це прямо.
 */
export function ownYearGraceDiffers(basis: CalendarBasis, saved: PolicyOffsets | null, draft: PolicyOffsets): boolean {
  if (basis.enforcedYearGrace === null) return false;
  return basis.enforcedYearGrace !== draft.yearGraceOffsetDays || (saved !== null && basis.enforcedYearGrace !== saved.yearGraceOffsetDays);
}

export function yearHoldOf(basis: CalendarBasis, offsets: PolicyOffsets): YearHold {
  const grace = yearGraceOf(basis, offsets);
  return { projectEnd: basis.projectEnd, from: addDays(basis.projectEnd, 1), until: addDays(basis.projectEnd, grace) };
}

/** Стан місяця на дату за межами (`PeriodStateCalculator.Calculate`, без перевідкриття). */
export function derivedPhase(dates: PreviewDates, day: string, hold: YearHold | null, periodEnd: string): Phase {
  // ⚠ Порядок перевірок — серверний: якщо пізні правки «почалися б» після блокування (grace > hard close),
  // між блокуванням і пізніми місяць лишається Open — рівно так, як рахує сервер; збереження таке однаково відхилить.
  if (day < dates.opensOn) return 'notOpen';
  if (day < dates.lateFrom) return 'onTime';
  if (day < dates.locksOn) return 'late';

  if (hold !== null && periodEnd <= hold.projectEnd && hold.from <= day && day <= hold.until) return 'late';

  return 'locked';
}

/** Відрізок смуги: фаза на днях `[from, to)`. */
export interface Segment {
  readonly phase: Phase;
  readonly from: string;
  readonly to: string;
}

/** Ось календаря: `[start, end)`, з місячною сіткою. */
export interface Axis {
  readonly start: string;
  readonly end: string;
  readonly days: number;
  /** Перші дні місяців усередині осі (лінії сітки й підписи). */
  readonly months: readonly string[];
}

/** Найдовша вісь — три роки: величезні зсуви не мають розгортати сотні ліній сітки. */
const MaxAxisMonths = 36;

/** Вісь: рік проєкту плюс хвіст пізніх правок і блокувань (місяць початку … місяць останньої межі). */
export function axisFor(basis: CalendarBasis, offsets: PolicyOffsets): Axis {
  let first = basis.periods[0]?.periodStart ?? basis.today;
  let last = basis.projectEnd;

  for (const period of basis.periods) {
    const dates = policyDates(period, offsets);
    for (const day of [period.periodStart, dates.opensOn]) if (day < first) first = day;
    for (const day of [dates.lateFrom, dates.locksOn]) if (day > last) last = day;
  }

  const yearLast = addDays(basis.projectEnd, yearGraceOf(basis, offsets) + 1);
  if (yearLast > last) last = yearLast;

  const start = monthStart(first);
  const months: string[] = [];
  let cursor = start;
  while (cursor <= last && months.length < MaxAxisMonths) {
    months.push(cursor);
    cursor = nextMonthStart(cursor);
  }

  return { start, end: cursor, days: Math.max(1, daysBetween(start, cursor)), months };
}

/** Частка осі від її початку до дня (обрізана в `[0, 1]`). */
export function axisFraction(axis: Axis, day: string): number {
  return Math.min(1, Math.max(0, daysBetween(axis.start, day) / axis.days));
}

function clip(axis: Axis, day: string): string {
  if (day < axis.start) return axis.start;
  if (day > axis.end) return axis.end;
  return day;
}

/** Відрізки з точок зміни фази: на кожному відрізку фаза — та, що на його першому дні. */
function segmentsFrom(points: readonly string[], axis: Axis, phaseOn: (day: string) => Phase, from: string): Segment[] {
  const cuts = [...new Set([clip(axis, from), axis.end, ...points.map((p) => clip(axis, p))])]
    .filter((day) => day >= clip(axis, from))
    .sort();
  const result: Segment[] = [];

  for (let index = 0; index + 1 < cuts.length; index += 1) {
    const start = cuts[index]!;
    const end = cuts[index + 1]!;
    const phase = phaseOn(start);
    const previous = result.at(-1);
    if (previous !== undefined && previous.phase === phase) {
      result[result.length - 1] = { ...previous, to: end };
    } else {
      result.push({ phase, from: start, to: end });
    }
  }

  return result;
}

/** Точки, де місячна смуга може змінити фазу. */
function monthPoints(dates: PreviewDates, hold: YearHold | null): string[] {
  const points = [dates.opensOn, dates.lateFrom, dates.locksOn];
  if (hold !== null) points.push(hold.from, addDays(hold.until, 1));
  return points;
}

/** Відрізки місячної смуги на осі — від початку осі: «ще не відкрито» видно й до календарного початку місяця. */
export function monthSegments(period: PreviewPeriod, offsets: PolicyOffsets, hold: YearHold | null, axis: Axis): Segment[] {
  const dates = policyDates(period, offsets);
  return segmentsFrom(monthPoints(dates, hold), axis, (day) => derivedPhase(dates, day, hold, period.periodEnd), axis.start);
}

/** Відрізки ЗАБЛОКОВАНОГО місяця за фактичними межами: вчасно → пізно → заблоковано, без утримання року. */
export function lockedSegments(period: LanePeriod, axis: Axis): Segment[] {
  const dates = period.actual ?? null;
  if (dates === null) {
    return [{ phase: 'locked', from: period.periodStart < axis.start ? axis.start : period.periodStart, to: axis.end }];
  }

  const points = [dates.opensOn, dates.lateFrom, dates.locksOn];
  return segmentsFrom(points, axis, (day) => derivedPhase(dates, day, null, period.periodEnd), axis.start);
}

/**
 * Фаза місяця ПІСЛЯ збереження (`PeriodStateCatchUp`): заблокований і перевідкритий лишаються як є, неактивний проєкт —
 * теж; решта отримує стан нових меж в обидва боки. Зразок (без збереженого стану) — просто стан за межами.
 */
export function projectedPhase(basis: CalendarBasis, period: LanePeriod, offsets: PolicyOffsets): Phase {
  if (period.state !== null) {
    if (period.state === 'Closed' || period.reopened || !basis.rederives) return phaseOfState(period.state);
  }

  return derivedPhase(policyDates(period, offsets), basis.today, yearHoldOf(basis, offsets), period.periodEnd);
}

/** Чи смуга місяця не рухається від зсувів (заблокований, перевідкритий, неактивний проєкт). */
export function isFrozen(basis: CalendarBasis, period: LanePeriod): boolean {
  return period.state !== null && (period.state === 'Closed' || period.reopened || !basis.rederives);
}

/** Наступна зміна: період (або рік), фаза, у яку він перейде, і дата. */
export interface NextChange {
  readonly periodKey: number;
  readonly phase: Phase;
  readonly on: string;
}

function nextOf(points: readonly string[], today: string, phaseOn: (day: string) => Phase): { phase: Phase; on: string } | null {
  const now = phaseOn(today);
  for (const point of [...new Set(points)].filter((day) => day > today).sort()) {
    const phase = phaseOn(point);
    if (phase !== now) return { phase, on: point };
  }
  return null;
}

/** Підсумок доріжки місячного правила: що вчасно зараз, що в пізніх правках, найближча зміна. */
export interface LaneSummary {
  readonly onTime: readonly number[];
  readonly late: readonly number[];
  readonly next: NextChange | null;
}

export function laneSummary(basis: CalendarBasis, offsets: PolicyOffsets): LaneSummary {
  const hold = yearHoldOf(basis, offsets);
  const onTime: number[] = [];
  const late: number[] = [];
  let next: NextChange | null = null;

  for (const period of basis.periods) {
    const phase = projectedPhase(basis, period, offsets);
    if (phase === 'onTime') onTime.push(period.periodKey);
    if (phase === 'late') late.push(period.periodKey);

    if (isFrozen(basis, period)) continue;
    const dates = policyDates(period, offsets);
    const change = nextOf(monthPoints(dates, hold), basis.today, (day) => derivedPhase(dates, day, hold, period.periodEnd));
    if (change !== null && (next === null || change.on < next.on)) next = { periodKey: period.periodKey, ...change };
  }

  return { onTime, late, next };
}

/** Рядок впливу збереження: місяць, його фаза зараз і після збереження. */
export interface ImpactRow {
  readonly periodKey: number;
  readonly from: Phase;
  readonly to: Phase;
}

/**
 * Місяці ПРОЄКТУ, чий стан зміниться сьогодні, якщо зберегти чернетку. Від збереженого стану (а не від старих зсувів):
 * саме його сервер і перераховує. Заблокований не «відкривається» ніколи; зразок — порожньо.
 */
export function saveImpact(basis: CalendarBasis, offsets: PolicyOffsets): ImpactRow[] {
  if (basis.source !== 'project') return [];

  const rows: ImpactRow[] = [];
  for (const period of basis.periods) {
    if (period.state === null) continue;
    const from = phaseOfState(period.state);
    const to = projectedPhase(basis, period, offsets);
    if (from !== to) rows.push({ periodKey: period.periodKey, from, to });
  }
  return rows;
}

/** Індекс поточного періоду: `isCurrent` (D-77), інакше перший незаблокований, інакше останній. */
export function currentIndex(basis: CalendarBasis): number {
  const flagged = basis.periods.findIndex((period) => period.isCurrent);
  if (flagged >= 0) return flagged;

  const open =
    basis.source === 'project'
      ? basis.periods.findIndex((period) => period.state !== 'Closed')
      : basis.periods.findIndex((period) => period.periodEnd >= basis.today);
  return open >= 0 ? open : Math.max(0, basis.periods.length - 1);
}

/** Скільки рядків показує доріжка: згорнута — лише поточний; розгорнута — поточний ±2; або всі. */
export type LaneView = 'collapsed' | 'around' | 'all';

export function visibleRange(count: number, current: number, view: LaneView): readonly [number, number] {
  if (view === 'all') return [0, count];
  if (view === 'collapsed') return [current, Math.min(count, current + 1)];
  return [Math.max(0, current - 2), Math.min(count, current + 3)];
}

/** Рядок вікна року: рік, межі й відрізки на осі. */
export interface YearRow {
  readonly year: number;
  /** Останній день року (31.12). */
  readonly yearEnd: string;
  /** Останній день пізніх правок, включно. */
  readonly lateUntil: string;
  readonly segments: readonly Segment[];
  readonly phase: Phase;
  readonly next: { readonly phase: Phase; readonly on: string } | null;
}

/** Фаза даних з вікном року на день (`YearEditWindowRule.State`): до кінця року відкрито — і до його початку теж. */
export function yearPhase(yearEnd: string, lateUntil: string, day: string): Phase {
  if (day <= yearEnd) return 'onTime';
  return day <= lateUntil ? 'late' : 'locked';
}

/**
 * Рядки доріжки «вікно року» — по одному на рік проєкту (зазвичай один). Зміщення — те, що сервер застосує
 * (`yearGraceOf`): проєкту — його власне, зразку — чернетки, живцем.
 */
export function yearWindowRows(basis: CalendarBasis, offsets: PolicyOffsets, axis: Axis): YearRow[] {
  const firstYear = Number((basis.periods[0]?.periodStart ?? basis.projectEnd).slice(0, 4));
  const lastYear = Number(basis.projectEnd.slice(0, 4));
  const rows: YearRow[] = [];

  for (let year = firstYear; year <= lastYear; year += 1) {
    const yearEnd = `${pad(year, 4)}-12-31`;
    const lateUntil = addDays(yearEnd, yearGraceOf(basis, offsets));
    const phaseOn = (day: string): Phase => yearPhase(yearEnd, lateUntil, day);
    const points = [addDays(yearEnd, 1), addDays(lateUntil, 1)];
    const from = `${pad(year, 4)}-01-01`;

    rows.push({
      year,
      yearEnd,
      lateUntil,
      segments: segmentsFrom(points, axis, phaseOn, from < axis.start ? axis.start : from),
      phase: phaseOn(basis.today),
      next: nextOf(points, basis.today, phaseOn),
    });
  }

  return rows;
}
