import type { PagedProjects, PeriodCalendarDto } from '@/api/types';
import { formatMonthName } from '@/shared/format';

/**
 * ✎ Projects (layout `projects-documents-1108.html`): pure rules "project = reporting year" for the project list,
 * the Lifecycle tab and the document list. Month state comes ONLY from the server calendar (`GET /projects/{id}/periods`),
 * the client does not derive it from dates: the state stored by the server is the truth (see `PeriodsPage`).
 */

type Period = PeriodCalendarDto['periods'][number];
export type ProjectSummary = PagedProjects['items'][number];

/** The month accepts data: `Open` or `Grace` (late edits are marked, `D-70`). */
export function acceptsData(period: Pick<Period, 'state'>): boolean {
  return period.state === 'Open' || period.state === 'Grace';
}

/** Years covered by the project calendar (ascending). */
export function calendarYears(calendar: Pick<PeriodCalendarDto, 'periods'> | undefined): number[] {
  return [...new Set((calendar?.periods ?? []).map((period) => period.year))].sort((a, b) => a - b);
}

/**
 * Years for the "Year" filter of the document list: ONLY years in which a project exists (row g1), newest first.
 * `selected` (the year from the address) stays in the options even if there is no project in it any more — otherwise the field would show
 * not the year the request was made for.
 */
export function yearsWithProjects(
  calendars: readonly (Pick<PeriodCalendarDto, 'periods'> | undefined)[],
  selected: number | null,
): number[] {
  const years = new Set(calendars.flatMap((calendar) => calendarYears(calendar)));
  if (selected !== null) years.add(selected);

  return [...years].sort((a, b) => b - a);
}

/** Short month label ("Oct") — for month lists in a row. */
export function shortMonth(sequence: number): string {
  return formatMonthName(sequence).slice(0, 3);
}

/**
 * "Oct, Nov 2026" — months of one year; empty — `''`.
 * ✎ AC-4: in a yearly project (`kind = 'Yearly'`) the period is a year, not a month: "2026" (unit `sequence = 1` is not January).
 */
export function monthList(periods: readonly Pick<Period, 'sequence' | 'year'>[], kind?: string): string {
  if (periods.length === 0) return '';
  const year = periods[periods.length - 1]!.year;
  if (kind === 'Yearly') return String(year);

  return `${periods.map((period) => shortMonth(period.sequence)).join(', ')} ${String(year)}`;
}

/** The moment from which a month is locked: reopened — by the reopen deadline (`D-68`), the rest — `endsAt`. */
export function lockMoment(period: Pick<Period, 'state' | 'endsAt' | 'reopenedUntil'>): string {
  const reopened = period.reopenedUntil ?? null;

  return reopened !== null && period.state !== 'Closed' ? reopened : period.endsAt;
}

/** Summary of the project's month states for a list row ("State" column). */
export type ProjectMonthsState =
  | { readonly kind: 'open'; readonly months: readonly Period[] }
  | { readonly kind: 'allLocked' }
  | { readonly kind: 'notStarted' }
  | { readonly kind: 'unknown' };

export function projectMonthsState(
  project: Pick<ProjectSummary, 'status'>,
  calendar: Pick<PeriodCalendarDto, 'periods'> | undefined,
): ProjectMonthsState {
  if (project.status === 'Draft') return { kind: 'notStarted' };
  if (calendar === undefined) return { kind: 'unknown' };

  const open = calendar.periods.filter(acceptsData);
  if (project.status === 'Active' && open.length > 0) return { kind: 'open', months: open };

  return calendar.periods.every((period) => period.state === 'Closed') && calendar.periods.length > 0
    ? { kind: 'allLocked' }
    : project.status === 'Active'
      ? { kind: 'open', months: [] }
      : { kind: 'allLocked' };
}

/** The next locking moment of an open month ("Closes" column): the earliest among months that accept data. */
export function nextLock(calendar: Pick<PeriodCalendarDto, 'periods'> | undefined): Period | null {
  const open = (calendar?.periods ?? []).filter(acceptsData);
  if (open.length === 0) return null;

  return [...open].sort((a, b) => Date.parse(lockMoment(a)) - Date.parse(lockMoment(b)))[0] ?? null;
}

/**
 * The reason archiving is not possible (row c3), or `null` — possible. The check order is as on the server
 * (`D-123`: only active, only when all periods are closed); an unknown calendar — a ban, not permission.
 */
export type ArchiveBlock =
  | { readonly kind: 'archived' }
  | { readonly kind: 'notActive'; readonly status: string }
  | { readonly kind: 'openMonths'; readonly months: readonly Period[] }
  | { readonly kind: 'unknown' };

export function archiveBlock(
  project: Pick<ProjectSummary, 'status'>,
  calendar: Pick<PeriodCalendarDto, 'periods'> | undefined,
): ArchiveBlock | null {
  if (project.status === 'Archived') return { kind: 'archived' };
  if (project.status !== 'Active') return { kind: 'notActive', status: project.status };
  if (calendar === undefined) return { kind: 'unknown' };

  const notLocked = calendar.periods.filter((period) => period.state !== 'Closed');
  if (notLocked.length === 0) return null;
  const open = notLocked.filter(acceptsData);

  return { kind: 'openMonths', months: open.length > 0 ? open : notLocked };
}

/** Only a draft without documents can be deleted (rows c1/c2); `documents` unknown — a ban. */
export function deleteAllowed(project: Pick<ProjectSummary, 'status'>, documents: number | null): boolean {
  return project.status === 'Draft' && documents === 0;
}
