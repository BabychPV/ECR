import { QueuedPollSteps, jittered, stepOf, streakOf } from '@/shared/polling/pollBackoff';

/**
 * How often to ask for the background task's state.
 *
 * ⚠ The same number as in `ExportButton.tsx`: both tasks are of the same
 * nature — background, with progress that the same screen watches.
 */
export const PollMs = 1500;


/**
 * What to show the operator when following has finished.
 *
 * `partial` — a schedule task (P4 FR-9.8): all children finished, but some with
 * errors (`effectiveState = SucceededWithErrors`). This is not "done".
 */
export type JobOutcome = 'running' | 'succeeded' | 'partial' | 'failed' | 'unknown';

/** Outcome of a task without a schedule: `partial` cannot occur in it. */
export type PlainJobOutcome = Exclude<JobOutcome, 'partial'>;

/**
 * Derived state of a schedule parent: children are still being calculated (`FanOutStatus.StateFannedOut`).
 *
 * ⛔ The stored state of such a parent is already `Succeeded`: it only FANNED OUT the document
 * tasks. Anyone looking only at `state` writes "recalculation finished" when not
 * a single document has been calculated yet.
 */
export const FannedOut = 'FannedOut';

/** Derived state: all children finished, some with errors. */
export const SucceededWithErrors = 'SucceededWithErrors';

/**
 * ✎ AC-5: derived state of a recalculation — finished, but some rows were not calculated (inputs missing, no rule,
 * the category rule rejected; server: `JobCompletionWarning.SucceededWithIssues`). The following outcome is `succeeded`:
 * the remaining rows are calculated, and the causes are shown by the document's Issues.
 */
export const SucceededWithIssues = 'SucceededWithIssues';

/**
 * Whether to keep polling the task and how soon.
 *
 * ⛔ The rule is extracted from the component because it was exactly what was missing: "Recalculate"
 * showed a single toast "queued as `4f2c…`" and forgot about the task
 * forever (directive №09 `W8` item 7). The operator got a GUID and did not learn
 * either when the numbers were updated or that the task failed. Export has already gone through this
 * same defect (`ExportButton.tsx`), and the approach here is the same.
 *
 * ⚠ Polling STOPS at a final state: endless polling of a finished
 * result is a request per second from every open tab.
 *
 * @param state Task state; `undefined` — no response yet.
 * @param effectiveState Derived state of the schedule (`JobStatus.effectiveState`): while it is
 *   `FannedOut`, polling continues even though `state` is already `Succeeded`.
 * @returns Interval in milliseconds or `false` — do not ask any more.
 */
export function pollInterval(state: string | undefined, effectiveState?: string | null): number | false {
  return state === 'Queued' || state === 'Running' || effectiveState === FannedOut ? PollMs : false;
}

/**
 * Outcome of following the task.
 *
 * @param state Task state; `undefined` — no response yet.
 * @param unreadable The state could not be read.
 * @param effectiveState Derived state of the schedule (`JobStatus.effectiveState`);
 *   `null`/`undefined` — a task without children, `state` decides.
 *
 * @remarks
 * ⛔ "The state could not be read" is NOT "still running".
 * `GET /jobs/{id}` requires a separate permission (`System.ViewHealth`, `Q-156`), and
 * without it the button would spin forever: the operator would see "recalculating" on
 * a task whose state is simply not shown to them.
 */
export function outcomeOf(state: string | undefined, unreadable: boolean): PlainJobOutcome;
export function outcomeOf(
  state: string | undefined,
  unreadable: boolean,
  effectiveState: string | null | undefined,
): JobOutcome;
export function outcomeOf(
  state: string | undefined,
  unreadable: boolean,
  effectiveState?: string | null,
): JobOutcome {
  if (unreadable) {
    return 'unknown';
  }

  if (state === undefined || state === 'Queued' || state === 'Running') {
    return 'running';
  }

  if (state !== 'Succeeded') {
    return 'failed';
  }

  // ⛔ "Completed" — only when M = N are done and errors K = 0.
  if (effectiveState === FannedOut) {
    return 'running';
  }

  return effectiveState === SucceededWithErrors ? 'partial' : 'succeeded';
}

/**
 * State for the task badge: the derived schedule state, when there is one.
 *
 * ⛔ A schedule parent (P4) keeps `Succeeded` right after fan-out; a badge by
 * `state` would write "successful" over documents that have not yet been calculated.
 */
export function badgeStateOf(status: { readonly state: string; readonly effectiveState?: string | null }): string {
  return status.effectiveState ?? status.state;
}

/** The part of a TanStack query the job pollers read (keeps this module free of the library). */
interface JobPollQuery {
  readonly state: {
    readonly data: { readonly state?: string; readonly effectiveState?: string | null } | undefined;
    readonly dataUpdatedAt: number;
  };
}

/**
 * `refetchInterval` for a job status query (PERF-08).
 *
 * - `Running` (or a fanned-out parent): `runningMs` (default 1.5 s, +-20 %) - progress stays live;
 * - `Queued`: back-off 2 -> 4 -> 8 -> 15 s (+-20 %) while the answer stays `Queued`; the first `Running` answer
 *   returns to the fast rate at once (the streak resets), and a job queued again later starts the schedule over;
 * - terminal / no answer: `false`, as `pollInterval`.
 *
 * ⚠ A hidden tab does not poll at all (`refetchIntervalInBackground` is off by default) and asks once on return.
 */
export function jobRefetchInterval(query: JobPollQuery, runningMs: number = PollMs): number | false {
  const { data, dataUpdatedAt } = query.state;
  if (pollInterval(data?.state, data?.effectiveState) === false) return false;

  const streak = streakOf(query, dataUpdatedAt, data?.state === 'Queued' ? 'queued' : null);
  if (streak === 0) return jittered(runningMs, dataUpdatedAt);

  return jittered(stepOf(QueuedPollSteps, streak), dataUpdatedAt);
}
