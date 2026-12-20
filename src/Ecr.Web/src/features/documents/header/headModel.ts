import { lastSubmissionDay } from '@/features/documents/header/deadline';
import type { HeadActions } from './monthStatus';

/**
 * ✎ doc-head-a2 (mockup A″, human 16.12: "yes, implement A″"): pure rules of the document header. No new process rules
 * here — only WHAT to show from what the server already gave (period calendar, month states, `useSheetActions` model actions).
 */

/** Project calendar period — what the header needs for "Due …" and the month mark in the strip. */
export interface HeadPeriod {
  readonly periodKey: number;
  readonly state: string | null;
  /** Moment of the Open → Grace transition (exclusive bound of on-time submission; the field name is historical, `PeriodDto`). */
  readonly graceEndsAt: string | null;
  /** Hard close (exclusive bound). */
  readonly endsAt: string | null;
}

/** "Due 20 Dec": the last day of on-time submission (`yyyy-MM-dd`) and how many days remain; `urgent` — ≤ 2 days or overdue. */
export interface HeadDue {
  readonly day: string;
  readonly daysLeft: number;
  readonly urgent: boolean;
}

const DayMs = 24 * 60 * 60 * 1000;

function dayIndex(isoDay: string): number | null {
  const parts = /^(\d{4})-(\d{2})-(\d{2})$/.exec(isoDay);
  if (parts === null) return null;
  return Date.UTC(Number(parts[1]), Number(parts[2]) - 1, Number(parts[3])) / DayMs;
}

/**
 * Month deadline for someone who still has to submit it (draft, returned). The bound is `graceEndsAt` (from it edits are already "late"),
 * without it — `endsAt`; both are exclusive, so the last day is the day before them in the site's time zone (`lastSubmissionDay`).
 * ⛔ We invent nothing: no period, bound or date parse — `null` (no deadline shown). A closed month or one open
 * for the document (its own deadline — in the strip mark) — also `null`.
 */
export function dueOf(period: HeadPeriod | undefined, status: string | null, now: Date, reopened = false): HeadDue | null {
  if (period === undefined || reopened) return null;
  if (status !== 'Draft' && status !== 'Rejected' && status !== null) return null;
  if (period.state === 'Closed' || period.state === 'Scheduled') return null;

  const day = lastSubmissionDay(period.graceEndsAt ?? period.endsAt);
  if (day === null) return null;
  const due = dayIndex(day);
  if (due === null) return null;

  const today = Date.UTC(now.getFullYear(), now.getMonth(), now.getDate()) / DayMs;
  const daysLeft = Math.round(due - today);

  return { day, daysLeft, urgent: daysLeft <= 2 };
}

/**
 * Role line next to the state (defect 7 A′: "Read-only", although the role may act):
 * - an approver on an approved month with the right to return — "You can return this month";
 * - no actions on the month: approved — "View only — approved"; submitted — "View only — waiting for approver";
 * - otherwise (draft, returned, there is an action) — nothing: the state and the buttons speak for themselves.
 */
export type RoleLine = 'canReturn' | 'viewApproved' | 'viewSubmitted';

export function roleLineOf(status: string | null, actions: HeadActions, workflowOff = false): RoleLine | null {
  if (workflowOff) return null;
  if (status === 'Approved') return actions.reopen ? 'canReturn' : actions.decide || actions.submit ? null : 'viewApproved';
  if (status === 'Submitted' && !actions.decide && !actions.submit && !actions.reopen) return 'viewSubmitted';
  return null;
}

/** "Next waiting ›": the month after the selected one that awaits this person's decision (cyclic); no other — `null`. */
export function nextWaitingOf(waiting: readonly number[], selected: number | null): number | null {
  const sorted = [...new Set(waiting)].sort((a, b) => a - b);
  const others = sorted.filter((key) => key !== selected);
  if (others.length === 0) return null;
  if (selected === null) return others[0] ?? null;
  return others.find((key) => key > selected) ?? others[0] ?? null;
}

/** After "Approve": the month to open next — the next one waiting (excluding the one just approved); none — `null`. */
export function afterApproveOf(waiting: readonly number[], approved: number): number | null {
  return nextWaitingOf(
    waiting.filter((key) => key !== approved),
    approved,
  );
}

/** Strip cell mark (state not by colour alone, WCAG 1.4.1): the same set as in mockup A″. */
export function stripGlyphOf(cell: string): string {
  switch (cell) {
    case 'approved':
      return '✓';
    case 'submitted':
      return '●';
    case 'returned':
      return '↩';
    case 'late':
      return '!';
    case 'locked':
      return '🔒';
    case 'reopened':
      return '↺';
    default:
      return '';
  }
}
