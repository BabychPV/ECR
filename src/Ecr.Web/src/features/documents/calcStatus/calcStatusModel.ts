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

/**
 * F199: `CalcJobKinds.Owed` of the server - a calculation the month waits for, without a job of the document to name. It can wait for hours
 * (the publish of a methodology that cannot be queued), so nothing here waits for its end as for the end of a run.
 */
export const OwedKind = 'owed';

/**
 * F199: `CalcJobKinds.Formulas` - the formulas of an edit. They write cells one by one and may reach other months than the edited one, so
 * nothing about «this month at once» or «only other months» is true of them.
 */
export const FormulasKind = 'formulas';

/** The jobs of the answer that can be followed. */
export const namedJobs = <T,>(jobs: readonly T[] | undefined): readonly T[] =>
  (jobs ?? []).filter((job) => (job as { readonly kind?: string } | null)?.kind !== OwedKind);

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
  | { readonly kind: 'owed' }
  | { readonly kind: 'upToDate'; readonly at: string | null }
  | { readonly kind: 'unknown' };

/** F12: what has changed since the approval of a month; absent — nothing is known, or the reader may not see methodologies. */
export type ApprovedCause = components['schemas']['ApprovedMonthCauseDto'];

export type LockedReason = 'closed' | 'notOpen' | 'approved' | 'archived';

export interface CalcStatusView {
  readonly status: CalcStatus;
  /** Stale months that cannot be recalculated — a GREY note (Q3), not a warning. */
  readonly lockedMonths: readonly { readonly periodKey: number; readonly reason: LockedReason; readonly cause: ApprovedCause | null }[];
  /** There is a task to watch (polling every 3 s). */
  readonly active: boolean;
  /** The month waits for a calculation that has no job yet (`OwedKind`), whatever `status` says first. */
  readonly owed: boolean;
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
  // An edit started the formulas too.
  if (kind === FormulasKind) return { kind: 'auto', own, by };
  const known = kind === 'manual' || kind === 'auto' || kind === 'cascade' || kind === 'scheduled' ? kind : 'other';
  return { kind: known, own, by };
}

/**
 * F80: whether every one of these jobs calculates another month than this one. A job that does not say its month, the formulas of an edit, or a
 * year run with more months to go (the answer has no list of them), may still come to this one.
 */
export function onlyOtherMonths(jobs: readonly CalcActiveJob[], periodKey: number): boolean {
  return (
    jobs.length > 0 &&
    jobs.every((job) => job.kind !== FormulasKind && job.currentPeriodKey != null && job.currentPeriodKey !== periodKey && (job.stepTotal ?? 1) - (job.stepDone ?? 0) <= 1)
  );
}

/** Which task to show: the one being calculated is more important than the queue; own — over foreign. */
function pickJob(jobs: readonly CalcActiveJob[]): CalcActiveJob | undefined {
  const rank = (job: CalcActiveJob): number => (job.state === 'Running' ? 0 : 2) + (job.own ? 0 : 1);
  return [...jobs].sort((a, b) => rank(a) - rank(b))[0];
}

/**
 * Chip state. Priority: calculating → queued → failure (until recalculated) → stale → owed → up to date → unknown.
 * ⚠ F199: a real job ends in minutes, an owed calculation may wait for hours: it doesn't hide what the person can act on (`owed` is said beside it).
 * ⚠ Q3: "stale" — only what CAN be recalculated (`staleMonths[].recalculable`); the rest is the `lockedMonths` note.
 * ⚠ ST-7: edits during a run — after the end the server says `resultsStale = true`, and the chip is at once "Out of date".
 */
export function calcStatusOf(server: DocumentCalcStatus | undefined, card: CardStaleness, local: LocalRecalc): CalcStatusView {
  const months = server?.staleMonths ?? [];
  const lockedMonths = months
    .filter((month) => !month.recalculable)
    .map((month) => ({ periodKey: month.periodKey, reason: lockedReasonOf(month.lockedReason), cause: month.cause ?? null }));
  const job = pickJob(namedJobs(server?.activeJobs));
  const owed = (server?.activeJobs ?? []).some((candidate) => candidate.kind === OwedKind);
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
    if (owed) return { kind: 'owed' };
    if (resultsStale === false) return { kind: 'upToDate', at: server?.calculatedAt ?? null };
    return { kind: 'unknown' };
  })();

  return { status, lockedMonths, active: job !== undefined || local.queued || local.running, owed };
}

/**
 * F80: what is true above a table when the formulas of its edit are ready. The jobs of the methodologies start only then, so «Recalculated» is
 * said by the same answer the header shows, not by the end of the formulas.
 *
 * - `calculating` / `otherMonths` - a job of the document waits or runs; the second - none of them is about the month on the screen;
 * - `failed` / `stale` - nothing runs, and the header says that the last run failed or that the results are out of date;
 * - `owed` - nothing runs, and a calculation of the month is still to come (F199);
 * - `checking` / `unread` - the answer does not know yet what the edit has left behind: it is on its way, or could not be read;
 * - `done` - nothing is left.
 */
export type AfterFormulas = 'calculating' | 'otherMonths' | 'failed' | 'stale' | 'owed' | 'checking' | 'unread' | 'done';

export function afterFormulasOf(
  server: DocumentCalcStatus | undefined,
  periodKey: number,
  /** The answer was read after the formulas had ended (`knowsJobsOfLastEdit`). */
  known: boolean,
  reading: boolean,
  /** F177: a recalculation of this month started here, as the header shows it (`useOwnRecalculation`): the answer may not know it yet or any more. */
  own = false,
): AfterFormulas {
  if (own) return 'calculating';
  const jobs = namedJobs(server?.activeJobs);
  // A page with the whole year shows every month of it.
  if (jobs.length > 0) return server?.year == null && onlyOtherMonths(jobs, periodKey) ? 'otherMonths' : 'calculating';
  if (server === undefined || !known) return reading ? 'checking' : 'unread';
  const { kind } = calcStatusOf(server, { resultsStale: null, resultsStaleSince: null }, { running: false, queued: false, failed: null }).status;

  return kind === 'failed' || kind === 'stale' || kind === 'owed' ? kind : 'done';
}
