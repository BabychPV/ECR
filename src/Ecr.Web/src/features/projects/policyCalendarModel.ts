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
 * ✎ policy-calendar (12.12, layout approved by the owner): the policy calendar with a lane for each project template.
 *
 * Here — only pure date arithmetic (`yyyy-MM-dd`, as in `policyPreviewDates.ts`): band segments, the "today" state, lane
 * totals and the list of months whose state will change on save. Components only draw what is computed here —
 * so each rule is checked by a unit test, not by eye on a screenshot.
 *
 * ⛔ The state rule is exactly the server's:
 *   - month boundaries — `Period.RecomputeBoundaries` (see `policyDates`);
 *   - state on a date — `PeriodStateCalculator.Calculate`: before opening — Scheduled, before late edits — Open, before locking — Grace,
 *     then Closed; after year end and until the end of the annual offset the months of the year are held in Grace by `YearGraceWindow.HoldsInGrace`;
 *   - saving the policy — `PeriodStateCatchUp.ApplyAsync`: an unlocked and not-reopened month receives the state of the new boundaries
 *     IN BOTH DIRECTIONS, while `Closed` and reopened ones do not (going back is only via Reopen on the Periods tab); an inactive project —
 *     changes nothing;
 *   - a template rule in a project (`TemplatePeriodRule`, ✎ project-window stage 2): "as in the project" — the project's state; its own
 *     monthly rule — boundaries from its offset set, clipped by the template window, by dates only; "whole window" — open until the
 *     end of the project year, late edits — until the end of the template window inclusive, then closed.
 *
 * ✎ project-window (stage 2): project window = end of the project year + effective offset (`effectiveWindowOffsetDays` of the calendar).
 * The policy's "Year grace" number no longer affects the calendar: it stays in the draft only because the policy `PUT`
 * requires it, and goes back unchanged.
 */

/** Band phase — the human name of the period state. */
export type Phase = 'notOpen' | 'onTime' | 'late' | 'locked';

/** Phase order — as in the legend and on the band. */
export const Phases: readonly Phase[] = ['notOpen', 'onTime', 'late', 'locked'];

type PeriodState = PeriodCalendarDto['periods'][number]['state'];
type PeriodKind = PeriodCalendarDto['periodKind'];

/** Stored server state → phase. */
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

/** Draft of the four offsets: an empty field is `null` (the request body sends `0`, as before). */
export interface PolicyDraft {
  readonly openOffsetDays: number | null;
  readonly graceOffsetDays: number | null;
  readonly hardCloseOffsetDays: number | null;
  readonly yearGraceOffsetDays: number | null;
}

/** Draft offsets for calculation and the request body: empty means `0`. */
export function draftOffsets(draft: PolicyDraft): PolicyOffsets {
  return {
    openOffsetDays: draft.openOffsetDays ?? 0,
    graceOffsetDays: draft.graceOffsetDays ?? 0,
    hardCloseOffsetDays: draft.hardCloseOffsetDays ?? 0,
    yearGraceOffsetDays: draft.yearGraceOffsetDays ?? 0,
  };
}

/** A stored policy as a draft. */
export function draftOf(policy: PeriodPolicyDto): PolicyDraft {
  return {
    openOffsetDays: policy.openOffsetDays,
    graceOffsetDays: policy.graceOffsetDays,
    hardCloseOffsetDays: policy.hardCloseOffsetDays,
    yearGraceOffsetDays: policy.yearGraceOffsetDays,
  };
}

/** Whether the draft gives the same offsets as the stored policy (then no save warning is needed). */
export function sameOffsets(a: PolicyOffsets, b: PolicyOffsets): boolean {
  return (
    a.openOffsetDays === b.openOffsetDays &&
    a.graceOffsetDays === b.graceOffsetDays &&
    a.hardCloseOffsetDays === b.hardCloseOffsetDays &&
    a.yearGraceOffsetDays === b.yearGraceOffsetDays
  );
}

/** A lane period: calendar boundaries, stored state (sample — `null`) and whether it was reopened. */
export interface LanePeriod extends PreviewPeriod {
  readonly state: PeriodState | null;
  readonly reopened: boolean;
  readonly isCurrent: boolean;
  /**
   * UAT 12.12: the ACTUAL month boundaries stored by the server (`startsAt`, `graceEndsAt`, `endsAt` of the calendar) — the band
   * of a locked month is drawn from them: its boundaries are no longer moved by the draft offsets. Sample — `null`.
   */
  readonly actual?: PreviewDates | null;
}

/** Calendar basis: the project's periods or a sample year. */
export interface CalendarBasis {
  readonly source: 'project' | 'sample';
  readonly kind: PeriodKind;
  readonly periods: readonly LanePeriod[];
  /** Last day of the project year (`Project.PeriodEnd`) — the end of the last period; in the sample 31.12. */
  readonly projectEnd: string;
  /** Today at the project's site (`yyyy-MM-dd`). */
  readonly today: string;
  /**
   * ✎ project-window (stage 2): the effective project window offset, days (`effectiveWindowOffsetDays` of the calendar; older server —
   * `projectYearGraceOffsetDays`). Holding the year's months in late edits, the "whole window" rules and the axis tail are drawn
   * by it. Sample — `null`: then {@link IllustrativeSampleOffsetDays}.
   */
  readonly windowOffsetDays: number | null;
  /** Saving recalculates states (`PeriodStateCatchUp` — only an active project). */
  readonly rederives: boolean;
}

const IsoDate = /^\d{4}-\d{2}-\d{2}/u;

function isoOf(value: string): string {
  return IsoDate.exec(value)?.[0] ?? value;
}

function pad(part: number, width: number): string {
  return String(part).padStart(width, '0');
}

/** First day of the date's month. */
export function monthStart(isoDate: string): string {
  return `${isoDate.slice(0, 7)}-01`;
}

/** First day of the next month. */
export function nextMonthStart(isoDate: string): string {
  const at = utcMidnight(isoDate) ?? new Date(Date.UTC(2026, 0, 1));
  const next = new Date(Date.UTC(at.getUTCFullYear(), at.getUTCMonth() + 1, 1));
  return `${pad(next.getUTCFullYear(), 4)}-${pad(next.getUTCMonth() + 1, 2)}-01`;
}

/** Days from `from` to `to` (may be negative). */
export function daysBetween(from: string, to: string): number {
  const a = utcMidnight(from);
  const b = utcMidnight(to);
  if (a === null || b === null) return 0;
  return Math.round((b.getTime() - a.getTime()) / 86_400_000);
}

/** Today in the site's time zone (`yyyy-MM-dd`). */
export function siteToday(timeZoneId: string, now: Date = new Date()): string | null {
  return siteDateOf(now.toISOString(), timeZoneId);
}

/**
 * All periods of the project calendar with the calendar start.
 *
 * ⚠ `PeriodDto` has no `PeriodStart` — the same derivation as in `previewPeriods`: periods are adjacent, the start is the day after the end of
 * the previous one; the start of the FIRST is `startsAt` minus the opening offset of the project's effective policy.
 */
/** Period boundaries stored by the server in site dates; an unreadable date is `null` (the band stays solid). */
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

/** Basis from the project calendar; an empty calendar is `null` (then the sample). */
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
    windowOffsetDays: calendar.effectiveWindowOffsetDays ?? calendar.projectYearGraceOffsetDays,
    rederives: options.rederives ?? true,
  };
}

/** A sample year without a project: twelve months of the year containing `today`; the year ends 31.12. */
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
    windowOffsetDays: null,
    rederives: true,
  };
}

/** The year window that holds the year's months in late edits: from the day after the year end to the last day inclusive. */
export interface YearHold {
  readonly projectEnd: string;
  readonly from: string;
  readonly until: string;
}

/**
 * Only the illustrative offset of the sample policy calendar (without a project). ⚠ NOT the system default: that comes from the server
 * (`effectiveWindowOffsetDays`, `Projects.WindowOffsetDays`, default 90) and is never taken from here in the UI.
 */
export const IllustrativeSampleOffsetDays = 45;

/** Effective project window offset the calendar is drawn by; the sample is {@link IllustrativeSampleOffsetDays}. */
export function windowOffsetOf(basis: CalendarBasis): number {
  return Math.max(0, basis.windowOffsetDays ?? IllustrativeSampleOffsetDays);
}

/** Last day of the window inclusive: end of the project year + offset. */
export function windowLastDayOf(basis: CalendarBasis, offsetDays: number = windowOffsetOf(basis)): string {
  return addDays(basis.projectEnd, Math.max(0, offsetDays));
}

/** The window that holds the year's months in late edits after the year end: from the next day to the last day of the window. */
export function yearHoldOf(basis: CalendarBasis, offsetDays: number = windowOffsetOf(basis)): YearHold {
  return { projectEnd: basis.projectEnd, from: addDays(basis.projectEnd, 1), until: windowLastDayOf(basis, offsetDays) };
}

/**
 * ✎ project-window (stage 2): how a lane computes the month state.
 *   - `own: false` — the PROJECT state ("as in the project" rule): stored server state and the project policy offsets;
 *   - `own: true` — the template's own monthly rule (`TemplatePeriodRule.Monthly`): by dates only, boundaries clipped by the end of
 *     the template window; the stored project state does not apply to it.
 */
export interface LaneRule {
  readonly own: boolean;
  /** Effective window offset of a lane: the template's own (not more than the project's), otherwise the project's. */
  readonly windowOffsetDays: number;
  /** Whether the window holds the year's months in late edits after the year end (auto-return). */
  readonly hold: boolean;
}

/** The "as in the project" lane rule. */
export function projectRule(basis: CalendarBasis): LaneRule {
  return { own: false, windowOffsetDays: windowOffsetOf(basis), hold: true };
}

function holdOf(basis: CalendarBasis, rule: LaneRule): YearHold | null {
  return rule.hold ? yearHoldOf(basis, rule.windowOffsetDays) : null;
}

/** Month boundaries for a lane: its own rule clips "late" and locking by the end of the template window (exclusive). */
export function laneDates(basis: CalendarBasis, period: PreviewPeriod, offsets: PolicyOffsets, rule: LaneRule): PreviewDates {
  const dates = policyDates(period, offsets);
  if (!rule.own) return dates;

  const end = addDays(windowLastDayOf(basis, rule.windowOffsetDays), 1);
  return {
    ...dates,
    lateFrom: dates.lateFrom < end ? dates.lateFrom : end,
    locksOn: dates.locksOn < end ? dates.locksOn : end,
  };
}

/** Month state on a date by boundaries (`PeriodStateCalculator.Calculate`, without reopening). */
export function derivedPhase(dates: PreviewDates, day: string, hold: YearHold | null, periodEnd: string): Phase {
  // ⚠ The order of checks is the server's: if late edits "began" after locking (grace > hard close),
  // the month stays Open between locking and late edits — exactly as the server computes; saving will reject this the same way.
  if (day < dates.opensOn) return 'notOpen';
  if (day < dates.lateFrom) return 'onTime';
  if (day < dates.locksOn) return 'late';

  if (hold !== null && periodEnd <= hold.projectEnd && hold.from <= day && day <= hold.until) return 'late';

  return 'locked';
}

/** Band segment: the phase on days `[from, to)`. */
export interface Segment {
  readonly phase: Phase;
  readonly from: string;
  readonly to: string;
}

/** Calendar axis: `[start, end)`, with a monthly grid. */
export interface Axis {
  readonly start: string;
  readonly end: string;
  readonly days: number;
  /** First days of months inside the axis (grid lines and labels). */
  readonly months: readonly string[];
}

/** The longest axis is three years: huge offsets must not unfold hundreds of grid lines. */
const MaxAxisMonths = 36;

/** Axis: the project year plus the tail up to the end of the project window and the last boundary (start month … last boundary month). */
export function axisFor(basis: CalendarBasis, offsets: PolicyOffsets, laneOffsets: readonly PolicyOffsets[] = []): Axis {
  let first = basis.periods[0]?.periodStart ?? basis.today;
  let last = basis.projectEnd;

  // ✎ project-window: lanes with their own offset set (not the draft) must also fit on the axis.
  for (const each of [offsets, ...laneOffsets]) {
    for (const period of basis.periods) {
      const dates = policyDates(period, each);
      for (const day of [period.periodStart, dates.opensOn]) if (day < first) first = day;
      for (const day of [dates.lateFrom, dates.locksOn]) if (day > last) last = day;
    }
  }

  // The axis tail runs to the end of the project window (may be half a year or more).
  const windowEnd = addDays(windowLastDayOf(basis), 1);
  if (windowEnd > last) last = windowEnd;

  const start = monthStart(first);
  const months: string[] = [];
  let cursor = start;
  while (cursor <= last && months.length < MaxAxisMonths) {
    months.push(cursor);
    cursor = nextMonthStart(cursor);
  }

  return { start, end: cursor, days: Math.max(1, daysBetween(start, cursor)), months };
}

/** Fraction of the axis from its start to the day (clamped to `[0, 1]`). */
export function axisFraction(axis: Axis, day: string): number {
  return Math.min(1, Math.max(0, daysBetween(axis.start, day) / axis.days));
}

function clip(axis: Axis, day: string): string {
  if (day < axis.start) return axis.start;
  if (day > axis.end) return axis.end;
  return day;
}

/** Segments from phase change points: on each segment the phase is the one on its first day. */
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

/** Points where a monthly band may change phase. */
function monthPoints(dates: PreviewDates, hold: YearHold | null): string[] {
  const points = [dates.opensOn, dates.lateFrom, dates.locksOn];
  if (hold !== null) points.push(hold.from, addDays(hold.until, 1));
  return points;
}

/** Segments of the monthly band on the axis — from the axis start: "not yet open" is visible even before the calendar start of the month. */
export function monthSegments(
  period: PreviewPeriod,
  offsets: PolicyOffsets,
  hold: YearHold | null,
  axis: Axis,
  dates: PreviewDates = policyDates(period, offsets),
): Segment[] {
  return segmentsFrom(monthPoints(dates, hold), axis, (day) => derivedPhase(dates, day, hold, period.periodEnd), axis.start);
}

/** Segments of a LOCKED month by its actual boundaries: on time → late → locked, without holding the year. */
export function lockedSegments(period: LanePeriod, axis: Axis): Segment[] {
  const dates = period.actual ?? null;
  if (dates === null) {
    return [{ phase: 'locked', from: period.periodStart < axis.start ? axis.start : period.periodStart, to: axis.end }];
  }

  const points = [dates.opensOn, dates.lateFrom, dates.locksOn];
  return segmentsFrom(points, axis, (day) => derivedPhase(dates, day, null, period.periodEnd), axis.start);
}

/** Segments of a lane's monthly band by its rule (its own rule — clipped by the template window). */
export function laneSegments(basis: CalendarBasis, period: PreviewPeriod, offsets: PolicyOffsets, rule: LaneRule, axis: Axis): Segment[] {
  return monthSegments(period, offsets, holdOf(basis, rule), axis, laneDates(basis, period, offsets, rule));
}

/**
 * Month phase AFTER saving (`PeriodStateCatchUp`): locked and reopened stay as they are, an inactive project
 * too; the rest receive the state of the new boundaries in both directions. Sample (no stored state) — just the state by boundaries.
 *
 * ✎ project-window: the template's own monthly rule (`rule.own`) does not read the stored project state — only dates; a manual
 * reopening of a month raises "locked" to "late edits" (`TemplatePeriodRule.PeriodData`).
 */
export function projectedPhase(
  basis: CalendarBasis,
  period: LanePeriod,
  offsets: PolicyOffsets,
  rule: LaneRule = projectRule(basis),
): Phase {
  if (period.state !== null) {
    if (!basis.rederives) return phaseOfState(period.state);
    if (!rule.own && (period.state === 'Closed' || period.reopened)) return phaseOfState(period.state);
  }

  const phase = derivedPhase(laneDates(basis, period, offsets, rule), basis.today, holdOf(basis, rule), period.periodEnd);
  return rule.own && phase === 'locked' && period.reopened ? 'late' : phase;
}

/** Whether a month band does not move with offsets (locked, reopened, inactive project). */
export function isFrozen(basis: CalendarBasis, period: LanePeriod, rule: LaneRule = projectRule(basis)): boolean {
  if (period.state === null) return false;
  if (!basis.rederives) return true;
  return !rule.own && (period.state === 'Closed' || period.reopened);
}

/** Next change: the period (or year), the phase it will move into, and the date. */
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

/** Summary of a monthly rule lane: what is on time now, what is in late edits, the nearest change. */
export interface LaneSummary {
  readonly onTime: readonly number[];
  readonly late: readonly number[];
  readonly next: NextChange | null;
}

export function laneSummary(basis: CalendarBasis, offsets: PolicyOffsets, rule: LaneRule = projectRule(basis)): LaneSummary {
  const hold = holdOf(basis, rule);
  const onTime: number[] = [];
  const late: number[] = [];
  let next: NextChange | null = null;

  for (const period of basis.periods) {
    const phase = projectedPhase(basis, period, offsets, rule);
    if (phase === 'onTime') onTime.push(period.periodKey);
    if (phase === 'late') late.push(period.periodKey);

    if (isFrozen(basis, period, rule)) continue;
    const dates = laneDates(basis, period, offsets, rule);
    const change = nextOf(monthPoints(dates, hold), basis.today, (day) => derivedPhase(dates, day, hold, period.periodEnd));
    if (change !== null && (next === null || change.on < next.on)) next = { periodKey: period.periodKey, ...change };
  }

  return { onTime, late, next };
}

/** Save impact row: a month, its phase now and after saving. */
export interface ImpactRow {
  readonly periodKey: number;
  readonly from: Phase;
  readonly to: Phase;
}

/**
 * PROJECT months whose state will change today if the draft is saved. From the stored state (not from the old offsets):
 * that is what the server recalculates. A locked one is never "opened"; sample — empty.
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

/** Index of the current period: `isCurrent` (D-77), otherwise the first unlocked, otherwise the last. */
export function currentIndex(basis: CalendarBasis): number {
  const flagged = basis.periods.findIndex((period) => period.isCurrent);
  if (flagged >= 0) return flagged;

  const open =
    basis.source === 'project'
      ? basis.periods.findIndex((period) => period.state !== 'Closed')
      : basis.periods.findIndex((period) => period.periodEnd >= basis.today);
  return open >= 0 ? open : Math.max(0, basis.periods.length - 1);
}

/** How many rows a lane shows: collapsed — only the current; expanded — current ±2; or all. */
export type LaneView = 'collapsed' | 'around' | 'all';

export function visibleRange(count: number, current: number, view: LaneView): readonly [number, number] {
  if (view === 'all') return [0, count];
  if (view === 'collapsed') return [current, Math.min(count, current + 1)];
  return [Math.max(0, current - 2), Math.min(count, current + 3)];
}

/** Row of the "whole window" rule: the project year, boundaries and segments on the axis. */
export interface YearRow {
  readonly year: number;
  /** Last day of the project year (`Project.PeriodEnd`). */
  readonly yearEnd: string;
  /** Last day of late edits, inclusive — the last day of the template window. */
  readonly lateUntil: string;
  readonly segments: readonly Segment[];
  readonly phase: Phase;
  readonly next: { readonly phase: Phase; readonly on: string } | null;
}

/** Data phase under the "whole window" rule on a day (`YearEditWindowRule.State`): open until the year end — and before its start too. */
export function yearPhase(yearEnd: string, lateUntil: string, day: string): Phase {
  if (day <= yearEnd) return 'onTime';
  return day <= lateUntil ? 'late' : 'locked';
}

/**
 * The "whole window" lane row — one per project: open until the end of the project year (`Project.PeriodEnd`, not 31.12 of the calendar
 * year), late edits — until the end of the window (`offsetDays` — the template's effective offset; without it — the project's), then locked.
 */
export function yearWindowRows(basis: CalendarBasis, axis: Axis, offsetDays: number = windowOffsetOf(basis)): YearRow[] {
  const yearEnd = basis.projectEnd;
  const lateUntil = windowLastDayOf(basis, offsetDays);
  const phaseOn = (day: string): Phase => yearPhase(yearEnd, lateUntil, day);
  const points = [addDays(yearEnd, 1), addDays(lateUntil, 1)];
  const from = basis.periods[0]?.periodStart ?? `${yearEnd.slice(0, 4)}-01-01`;

  return [
    {
      year: Number(yearEnd.slice(0, 4)),
      yearEnd,
      lateUntil,
      segments: segmentsFrom(points, axis, phaseOn, from < axis.start ? axis.start : from),
      phase: phaseOn(basis.today),
      next: nextOf(points, basis.today, phaseOn),
    },
  ];
}
