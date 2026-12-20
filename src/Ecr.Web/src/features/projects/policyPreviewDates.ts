import { zoneClock } from '@/shared/siteMoment';

/*
 * ✎ Acceptance 08.11, row f5 ("policy with a date preview"): the dates a policy will give — LIVE, while the administrator
 * changes offsets, without a server request.
 *
 * ⛔ The rule is exactly the server's, `Period.RecomputeBoundaries` (Ecr.Domain/Entities/Documents/Period.cs):
 *   ComputedOpenAt  = midnight (PeriodStart + OpenOffsetDays)      in the site time zone;
 *   ComputedGraceAt = midnight (PeriodEnd   + GraceOffsetDays)     — from this moment an edit is marked late;
 *   ComputedCloseAt = midnight (PeriodEnd   + HardCloseOffsetDays) — from this moment the month is closed.
 * The year window is `YearGraceWindow.For` (Ecr.Domain/Services/PeriodStateCalculator.cs): the last day of edits is
 * `Project.PeriodEnd + max(0, YearGraceOffsetDays)` inclusive.
 *
 * ⚠ Each boundary is MIDNIGHT OF A CALENDAR DATE in the site time zone, so on screen it is that very date. Therefore only
 * dates are computed here (`yyyy-MM-dd`, UTC arithmetic without time transitions), and the zone is needed once — to read the start date
 * of the first period from `startsAt`. Display — `formatDate` with `timeZone: 'UTC'` over the same date: the same
 * date as "Locked since …" on the Periods tab (`siteMomentText`, site time zone).
 */

/** The four policy offsets (a draft in the dialog or a stored policy). */
export interface PolicyOffsets {
  readonly openOffsetDays: number;
  readonly graceOffsetDays: number;
  readonly hardCloseOffsetDays: number;
  readonly yearGraceOffsetDays: number;
}

/** Period for the preview: key and calendar boundaries (`yyyy-MM-dd`, both inclusive). */
export interface PreviewPeriod {
  readonly periodKey: number;
  readonly periodStart: string;
  readonly periodEnd: string;
}

/** Dates of one policy for one period (`yyyy-MM-dd` by site). */
export interface PreviewDates {
  readonly periodKey: number;
  /** Opens (state Open) — `PeriodStart + OpenOffsetDays`. */
  readonly opensOn: string;
  /** Edits are marked late (state Grace) — `PeriodEnd + GraceOffsetDays`. */
  readonly lateFrom: string;
  /** Closes (state Closed) — `PeriodEnd + HardCloseOffsetDays`. */
  readonly locksOn: string;
}

const IsoDate = /^(\d{4})-(\d{2})-(\d{2})/u;

function pad(part: number, width: number): string {
  return String(part).padStart(width, '0');
}

function toIso(at: Date): string {
  return `${pad(at.getUTCFullYear(), 4)}-${pad(at.getUTCMonth() + 1, 2)}-${pad(at.getUTCDate(), 2)}`;
}

/** UTC midnight of a `yyyy-MM-dd` date; `null` — not a date. */
export function utcMidnight(isoDate: string): Date | null {
  const parts = IsoDate.exec(isoDate);
  if (parts === null) return null;

  return new Date(Date.UTC(Number(parts[1]), Number(parts[2]) - 1, Number(parts[3])));
}

/** `DateOnly.AddDays`: a calendar date plus `days` days; not a date — as is. */
export function addDays(isoDate: string, days: number): string {
  const at = utcMidnight(isoDate);
  if (at === null) return isoDate;

  at.setUTCDate(at.getUTCDate() + Math.trunc(days));

  return toIso(at);
}

/** A moment from the server → the site calendar date (`yyyy-MM-dd`); first the date from the string itself with its offset. */
export function siteDateOf(value: string, timeZoneId: string): string | null {
  // The offset in the string is the zone the server used to compute the boundary (as in `siteMomentText`): the date is its wall date.
  if (/T\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?[+-]\d{2}:\d{2}$/u.test(value)) return IsoDate.exec(value)?.[0] ?? null;

  const at = Date.parse(value);
  if (Number.isNaN(at)) return null;

  const parts = Object.fromEntries(zoneClock(timeZoneId).formatToParts(new Date(at)).map((p) => [p.type, p.value]));
  return `${parts.year ?? ''}-${parts.month ?? ''}-${parts.day ?? ''}`;
}

/** Policy dates for a period — `Period.RecomputeBoundaries`. */
export function policyDates(period: PreviewPeriod, offsets: PolicyOffsets): PreviewDates {
  return {
    periodKey: period.periodKey,
    opensOn: addDays(period.periodStart, offsets.openOffsetDays),
    lateFrom: addDays(period.periodEnd, offsets.graceOffsetDays),
    locksOn: addDays(period.periodEnd, offsets.hardCloseOffsetDays),
  };
}
