// A pure deadline date for the document header. It used to live in campaign/campaignView.ts (#1282); the campaign (#1287) removed it.

/**
 * An ISO-8601 moment with an EXPLICIT offset. The components are the clock of the zone in which the
 * moment was recorded.
 */
const Moment = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})(?::(\d{2})(?:\.\d+)?)?(?:Z|[+-]\d{2}:\d{2})$/;

const DayMs = 24 * 60 * 60 * 1000;

/**
 * The last submission day — a calendar date `YYYY-MM-DD` in the PROJECT zone.
 *
 * `submissionDeadline` — the moment FROM WHICH the project is already overdue (an exclusive
 * bound, midnight `PeriodEnd + GraceOffsetDays`). So the last day is the day
 * BEFORE it: `2026-06-16T00:00:00+05:00` → `2026-06-15`.
 *
 * ⛔ The date is computed by the OFFSET clock of the string, not the browser zone. Through
 * `new Date(...)` the same string in Kyiv or UTC is still 15 June 19:00/22:00,
 * and "minus a day" would give 14 June: a user west of the site would
 * see the deadline a day earlier than it is.
 *
 * `null` — the bound is not yet computed (or the string did not parse); the screen says
 * "deadline not defined" and does not invent a date.
 */
export function lastSubmissionDay(deadline: string | null): string | null {
  if (deadline === null) return null;

  const parts = Moment.exec(deadline);
  if (parts === null) return null;

  // The project zone clock recorded "as UTC": only to subtract a day and
  // read the calendar components without shifting them by the browser zone.
  const wall = Date.UTC(
    Number(parts[1]),
    Number(parts[2]) - 1,
    Number(parts[3]),
    Number(parts[4]),
    Number(parts[5]),
    Number(parts[6] ?? '0'),
  );

  const day = new Date(wall - DayMs);
  if (Number.isNaN(day.getTime())) return null;

  const pad = (value: number): string => String(value).padStart(2, '0');

  return `${String(day.getUTCFullYear())}-${pad(day.getUTCMonth() + 1)}-${pad(day.getUTCDate())}`;
}
