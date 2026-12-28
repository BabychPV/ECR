import type { DrawnTable } from '@/features/grid/drawnTables';
import { FormulasKind, type CalcActiveJob, type DocumentCalcStatus } from './calcStatusModel';

// Only for the chip, which loads apart from the page: what the grid's own chunk imports is carried by each of its lazy pieces (185 KB).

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
