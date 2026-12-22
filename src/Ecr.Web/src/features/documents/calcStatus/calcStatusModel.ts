import type { components } from '@/api/schema';

/**
 * ✎ DOCUX L4 (plan `docs/build/UX-REVIEW-document-screen.md` §3.2): document calculation state — ONE chip in the status row
 * instead of the "Calculation results are out of date" banner (no. 5), the Alert under the grid (no. 26) and the project recalculation strip (no. 7).
 *
 * The source is the server (contract doc-ux-server, L3): `GET /documents/{id}/calc-status` (`DocumentCalcStatusDto`): stale
 * months with "can recalculate" and the reason, queued / running tasks (own and foreign: auto, cascade, nightly), the time of the last
 * calculation and the last failure. While there is no response (loading, failure) — the fallback from the card (`resultsStale`) and the tab's own task
 * (`SheetActions`).
 */
export type DocumentCalcStatus = components['schemas']['DocumentCalcStatusDto'];
export type CalcActiveJob = components['schemas']['CalcActiveJobDto'];

/** Fallback from the document card (before the `calc-status` response). */
export interface CardStaleness {
  readonly resultsStale: boolean | null;
  readonly resultsStaleSince: string | null;
}

/** What the tab knows about its OWN task (instant feedback before the server response). */
export interface LocalRecalc {
  readonly running: boolean;
  readonly queued: boolean;
  readonly failed: { readonly errorCode: string | null; readonly correlationId: string | null } | null;
}

/** Whose task: own, foreign (with a name), automatic after an edit, cascade from a source, scheduled. */
export interface JobOrigin {
  readonly kind: 'manual' | 'auto' | 'cascade' | 'scheduled' | 'other';
  readonly own: boolean;
  readonly by: string | null;
}

export type CalcStatus =
  | { readonly kind: 'failed'; readonly errorCode: string | null; readonly correlationId: string | null; readonly origin: JobOrigin | null }
  | {
      readonly kind: 'running';
      readonly done: number | null;
      readonly total: number | null;
      readonly periodKey: number | null;
      readonly percent: number | null;
      readonly origin: JobOrigin | null;
    }
  | { readonly kind: 'queued'; readonly position: number | null; readonly estimatedStartAt: string | null; readonly origin: JobOrigin | null }
  | { readonly kind: 'stale'; readonly since: string | null }
  | { readonly kind: 'upToDate'; readonly at: string | null }
  | { readonly kind: 'unknown' };

export type LockedReason = 'closed' | 'notOpen' | 'approved' | 'archived';

export interface CalcStatusView {
  readonly status: CalcStatus;
  /** Stale months that cannot be recalculated — a GREY note (Q3), not a warning. */
  readonly lockedMonths: readonly { readonly periodKey: number; readonly reason: LockedReason }[];
  /** There is a task to watch (polling every 3 s). */
  readonly active: boolean;
}

function lockedReasonOf(reason: string | null): LockedReason {
  switch (reason) {
    case 'approved':
      return 'approved';
    case 'notOpen':
      return 'notOpen';
    case 'archived':
      return 'archived';
    default:
      return 'closed';
  }
}

function originOf(kind: string, own: boolean, by: string | null): JobOrigin {
  const known = kind === 'manual' || kind === 'auto' || kind === 'cascade' || kind === 'scheduled' ? kind : 'other';
  return { kind: known, own, by };
}

/**
 * integ-recalc-atomic-visibility (human decision 21.12): a recalculation publishes each month in ONE switch, so while a
 * run still has the shown month ahead, the screen shows that month's previous calculated state. "Ahead" from the contract's
 * fields (no plan list in it): the job's current month is the shown month, or - a run of several steps - a later month of the
 * same year (a skipped unchanged month also keeps its previous state, so the note is true for it as well). A year-layout
 * document shows the whole year: any running month of that year.
 *
 * A job that waits in the queue has not begun and changes nothing yet, except a year run between two of its months (`stepDone > 0`):
 * over its step budget it goes back to the queue, and the words in the chip must not come and go with that.
 */
export function showsPreviousState(server: DocumentCalcStatus | undefined, periodKey: number): boolean {
  if (server === undefined) return false;
  const yearOf = (key: number): number => Math.floor(key / 100);
  return server.activeJobs.some((job) => {
    const current = job.currentPeriodKey;
    const begun = job.state === 'Running' || (job.stepDone ?? 0) > 0;
    if (!begun || current === null) return false;
    if (server.year !== null) return yearOf(current) === server.year;
    if (current === periodKey) return true;
    return (job.stepTotal ?? 1) > 1 && yearOf(current) === yearOf(periodKey) && current < periodKey;
  });
}

/** Which task to show: the one being calculated is more important than the queue; own — over foreign. */
function pickJob(jobs: readonly CalcActiveJob[]): CalcActiveJob | undefined {
  const rank = (job: CalcActiveJob): number => (job.state === 'Running' ? 0 : 2) + (job.own ? 0 : 1);
  return [...jobs].sort((a, b) => rank(a) - rank(b))[0];
}

/**
 * Chip state. Priority: calculating → queued → failure (until recalculated) → stale → up to date → unknown.
 * ⚠ Q3: "stale" — only what CAN be recalculated (`staleMonths[].recalculable`); the rest is the `lockedMonths` note.
 * ⚠ ST-7: edits during a run — after the end the server says `resultsStale = true`, and the chip is at once "Out of date".
 */
export function calcStatusOf(server: DocumentCalcStatus | undefined, card: CardStaleness, local: LocalRecalc): CalcStatusView {
  const months = server?.staleMonths ?? [];
  const lockedMonths = months
    .filter((month) => !month.recalculable)
    .map((month) => ({ periodKey: month.periodKey, reason: lockedReasonOf(month.lockedReason) }));
  const job = pickJob(server?.activeJobs ?? []);
  const resultsStale = server === undefined ? card.resultsStale : server.resultsStale;

  const status: CalcStatus = (() => {
    if (job !== undefined) {
      const origin = originOf(job.kind, job.own, job.startedByDisplayName);
      return job.state === 'Queued'
        ? { kind: 'queued', position: job.queuePosition, estimatedStartAt: job.estimatedStartAt, origin }
        : { kind: 'running', done: job.stepDone, total: job.stepTotal, periodKey: job.currentPeriodKey, percent: job.percent, origin };
    }
    if (local.queued) return { kind: 'queued', position: null, estimatedStartAt: null, origin: null };
    if (local.running) return { kind: 'running', done: null, total: null, periodKey: null, percent: null, origin: null };
    if (local.failed !== null) return { kind: 'failed', ...local.failed, origin: null };
    const failure = server?.lastFailure ?? null;
    // ✎ Review B26: a failure of a closed-month task (it is "stale", but resultsStale stays false) is also shown as a failure.
    if (failure !== null && (resultsStale !== false || lockedMonths.some((month) => month.reason === 'closed'))) {
      return {
        kind: 'failed',
        errorCode: failure.errorCode,
        correlationId: failure.correlationId,
        origin: originOf(failure.kind, failure.own, null),
      };
    }
    const staleRecalculable = server === undefined ? card.resultsStale === true : months.some((month) => month.recalculable) || server.resultsStale === true;
    if (staleRecalculable) return { kind: 'stale', since: server?.resultsStaleSince ?? card.resultsStaleSince };
    if (resultsStale === false) return { kind: 'upToDate', at: server?.calculatedAt ?? null };
    return { kind: 'unknown' };
  })();

  return { status, lockedMonths, active: job !== undefined || local.queued || local.running };
}
