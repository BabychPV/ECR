import type { components } from '@/api/schema';
import type { DrawnTable } from '@/features/grid/drawnTables';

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

const yearOf = (key: number): number => Math.floor(key / 100);

/**
 * integ-recalc-atomic-visibility (human decision 21.12): a recalculation publishes each month in ONE switch, so while a
 * run still has a month ahead, the screen shows that month's previous calculated state. The months of the page (a year-layout document
 * shows the whole year) that a run calculates now or has ahead, from the contract's fields (no plan list in it): the job's current month and -
 * a run with more than one step left - the later months of the same year (a skipped unchanged month also keeps its previous state, so the note
 * is true for it as well).
 *
 * A job that waits in the queue has not begun and changes nothing yet, except a year run between two of its months (`stepDone > 0`):
 * over its step budget it goes back to the queue, and the words in the chip must not come and go with that.
 */
function monthsAhead(server: DocumentCalcStatus, periodKey: number): ReadonlyMap<number, string> {
  // Month - the job that has it ahead.
  const ahead = new Map<number, string>();
  for (const job of server.activeJobs) {
    const current = job.currentPeriodKey;
    if (!hasBegun(job) || current === null || job.kind === FormulasKind) continue;
    const last = (job.stepTotal ?? 1) - (job.stepDone ?? 0) > 1 ? yearOf(current) * 100 + 12 : current;
    if (server.year === null) {
      if (current <= periodKey && periodKey <= last) ahead.set(periodKey, job.jobId);
    } else if (yearOf(current) === server.year) {
      for (let month = current; month <= last; month += 1) ahead.set(month, job.jobId);
    }
  }
  return ahead;
}

function hasBegun(job: CalcActiveJob): boolean {
  return job.state === 'Running' || (job.stepDone ?? 0) > 0;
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

/** Whether a run still has a month of the page ahead (`monthsAhead`). */
export function showsPreviousState(server: DocumentCalcStatus | undefined, periodKey: number): boolean {
  return server !== undefined && monthsAhead(server, periodKey).size > 0;
}

/**
 * The months of the page that a run has begun or has ahead, seen while the page is open. `passedAt` - the moment by which the run had surely
 * left the month (the answer of `calc-status` where it was no longer ahead: calculated, skipped, failed or cancelled); `null` - not yet.
 * `jobId` - the run that has the month ahead or ended with it ahead; `null` - the run left the month and went on, so the month is ready.
 * At most the months of one year; a page of another document or month starts anew.
 */
export interface PreviousMonths {
  readonly documentId: number;
  readonly periodKey: number;
  readonly months: readonly { readonly periodKey: number; readonly passedAt: number | null; readonly jobId: string | null }[];
  /** The run of the last failure in the answer of `calc-status`. */
  readonly failedJobId: string | null;
}

export const NoPreviousMonths: PreviousMonths = { documentId: 0, periodKey: 0, months: [], failedJobId: null };

/** The state after an answer of `calc-status` received at `receivedAt`; the same object if nothing changed. */
export function previousMonthsAfter(
  state: PreviousMonths,
  documentId: number,
  periodKey: number,
  server: DocumentCalcStatus | undefined,
  receivedAt: number,
): PreviousMonths {
  const known = state.documentId === documentId && state.periodKey === periodKey ? state.months : [];
  if (server === undefined) return known === state.months ? state : { documentId, periodKey, months: [], failedJobId: null };
  const ahead = monthsAhead(server, periodKey);
  // A begun job that does not say its month: not known whether it has left one.
  const unclear = server.activeJobs.some((job) => hasBegun(job) && job.currentPeriodKey === null && job.kind !== FormulasKind);
  const goesOn = (jobId: string | null): boolean => server.activeJobs.some((job) => job.jobId === jobId);
  const months = [
    ...known
      .filter((month) => !ahead.has(month.periodKey))
      .map((month) => (month.passedAt === null && !unclear ? { ...month, passedAt: receivedAt, jobId: goesOn(month.jobId) ? null : month.jobId } : month)),
    ...[...ahead].map(
      ([key, jobId]) => known.find((month) => month.periodKey === key && month.passedAt === null && month.jobId === jobId) ?? { periodKey: key, passedAt: null, jobId },
    ),
  ].sort((a, b) => a.periodKey - b.periodKey);
  const failedJobId = server.lastFailure?.jobId ?? null;
  const same = known === state.months && failedJobId === state.failedJobId && months.length === known.length && months.every((month, index) => month === known[index]);

  return same ? state : { documentId, periodKey, months, failedJobId };
}

/** What the page shows of the previous results; `null` - nothing. */
export interface PreviousShown {
  readonly months: readonly number[];
  /** A run still has one of them ahead. */
  readonly ahead: boolean;
  /** The run failed with one of them ahead: no new results of it are on the way. */
  readonly failed: boolean;
  /** Why the rows of a month the run calculated are not on the screen (`DrawnTable.problem`). */
  readonly problem: DrawnTable['problem'];
}

/**
 * A month a run has left is still old while any visible table shows rows whose read began before that moment. Derived, not remembered: another
 * sheet may bring old rows from the cache, and a later read takes the words away whoever asked for it.
 */
export function previousShown(state: PreviousMonths, tables: readonly DrawnTable[]): PreviousShown | null {
  const own = tables.filter((table) => table.documentId === state.documentId && table.periodKey === state.periodKey);
  const old = state.months.filter((month) => month.passedAt === null || own.some((table) => table.readAt < (month.passedAt ?? 0)));
  if (old.length === 0) return null;
  const failed = old.filter((month) => month.passedAt !== null && month.jobId !== null && month.jobId === state.failedJobId);
  const waiting = own.filter((table) => old.some((month) => month.passedAt !== null && !failed.includes(month) && table.readAt < month.passedAt));

  return {
    months: old.map((month) => month.periodKey),
    ahead: old.some((month) => month.passedAt === null),
    failed: failed.length > 0,
    problem: waiting.find((table) => table.problem === 'notRead')?.problem ?? waiting.find((table) => table.problem !== null)?.problem ?? null,
  };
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
