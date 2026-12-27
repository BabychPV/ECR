import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { addDays, siteDateOf, utcMidnight } from '../policyPreviewDates';
import { windowLastDay } from '../windowModel';

type Schemas = components['schemas'];

/**
 * ✎ project-window (stage 7, portion 2, P8b, §10.5): "Restore from archive" — `POST /api/v1/projects/{id}/unarchive`
 * (`Project.Unarchive` + `Project.Manage` with the Manage grant) and the state of the queued nightly restore (`GET` of the same path).
 *
 * ⚠ Types come straight from the schema. The server accepts the new window as an OFFSET from the year end (`windowOffsetDays`); the person chooses
 * a DATE — the last day of the window, and the offset is computed here with the same arithmetic as `YearGraceWindow.For`
 * (last day = year end + offset).
 */
export type UnarchiveStateView = Schemas['UnarchiveStateView'];
export type UnarchiveProjectRequest = Schemas['UnarchiveProjectRequest'];
export type UnarchiveProjectResult = Schemas['UnarchiveProjectResult'];
export type UnarchiveReturnView = Schemas['UnarchiveReturnView'];

/** How often the page asks for the state of a return that runs, ms. */
export const ReturnPollMs = 3000;

/** Whether the return is still on its way: only then the page asks again and the button is off. */
export function returnRuns(current: UnarchiveReturnView | null | undefined): boolean {
  return current?.state === 'Queued' || current?.state === 'Running';
}

/** Smallest window extension from today (owner decision П9) — the same limit as on the server. */
export const MinDaysAhead = 7;

/** Suggested date in the dialog (П9: "suggest +30 in the dialog"). */
export const SuggestedDaysAhead = 30;

/** Largest window offset (`ProjectWindowSettings.MaxOffsetDays`). */
export const MaxOffsetDays = 3660;

/**
 * ✎ restore-retry: how many nightly restore attempts the server makes before giving up (`ArchiveRestoreRetry.MaxAttempts`) —
 * for the "retry N of 3" label.
 */
export const MaxRestoreAttempts = 3;

/** State key — under the project prefix: re-reading the project list (`['projects']`) re-reads it too. */
export function unarchiveStateKey(projectId: number): readonly unknown[] {
  return ['projects', projectId, 'unarchive'];
}

/** `GET /api/v1/projects/{id}/unarchive`. */
export function fetchUnarchiveState(projectId: number): Promise<UnarchiveStateView> {
  return apiFetch<UnarchiveStateView>(`/api/v1/projects/${String(projectId)}/unarchive`);
}

/** `POST /api/v1/projects/{id}/unarchive`. */
export function unarchiveProject(projectId: number, request: UnarchiveProjectRequest): Promise<UnarchiveProjectResult> {
  return apiFetch<UnarchiveProjectResult>(`/api/v1/projects/${String(projectId)}/unarchive`, {
    method: 'POST',
    body: JSON.stringify(request),
  });
}

/**
 * ✎ archive-tails: `DELETE /api/v1/projects/{id}/unarchive` — cancel the queued nightly restore (204; rights — as in
 * `POST`; 409 `unarchiveNotPending` / `unarchiveCancelTooLate`).
 */
export function cancelUnarchive(projectId: number): Promise<void> {
  return apiFetch<void>(`/api/v1/projects/${String(projectId)}/unarchive`, { method: 'DELETE' });
}

/** Today as a site date (`yyyy-MM-dd`). */
export function siteToday(timeZoneId: string, now: Date = new Date()): string | null {
  return siteDateOf(now.toISOString(), timeZoneId);
}

/**
 * Last day of the project year (`yyyy-MM-dd`) from the server's effective window: the last day of the window minus the effective offset.
 * `null` — an older server without window fields.
 */
export function projectYearLastDay(project: {
  readonly windowEndsAtUtc?: string | undefined;
  readonly effectiveWindowOffsetDays?: number | undefined;
  readonly timeZoneId: string;
}): string | null {
  const last = windowLastDay(project.windowEndsAtUtc, project.timeZoneId);
  const offset = project.effectiveWindowOffsetDays;
  if (last === null || offset === undefined) return null;

  return addDays(last, -offset);
}

/** Days from `from` to `to` (both `yyyy-MM-dd`); `null` — not a date. */
export function daysBetween(from: string, to: string): number | null {
  const a = utcMidnight(from);
  const b = utcMidnight(to);
  if (a === null || b === null) return null;

  return Math.round((b.getTime() - a.getTime()) / 86_400_000);
}

/**
 * Earliest allowed last day of the window: today + 7 (П9), but not before the year end (there is no negative offset).
 * `null` — dates unknown.
 */
export function minWindowLastDay(today: string | null, yearLastDay: string | null): string | null {
  if (today === null || yearLastDay === null) return null;
  const min = addDays(today, MinDaysAhead);

  return min < yearLastDay ? yearLastDay : min;
}

/** What is wrong with the chosen last day — or `null`. */
export type WindowEndProblem = 'unknown' | 'missing' | 'tooEarly' | 'tooLate';

/** Check of the chosen day (the server checks the same limits): ≥ today + 7 and an offset from 0 to the limit. */
export function windowEndProblem(lastDay: string, today: string | null, yearLastDay: string | null): WindowEndProblem | null {
  const min = minWindowLastDay(today, yearLastDay);
  if (min === null || yearLastDay === null) return 'unknown';
  if (lastDay === '' || utcMidnight(lastDay) === null) return 'missing';
  if (lastDay < min) return 'tooEarly';
  const offset = daysBetween(yearLastDay, lastDay);
  if (offset === null || offset > MaxOffsetDays) return 'tooLate';

  return null;
}
