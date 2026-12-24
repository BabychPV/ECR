import { useMutation, useQuery, type UseMutationResult, type UseQueryResult } from '@tanstack/react-query';
import { apiEnqueue, apiFetch, type AcceptedJob } from '@/api/client';
import type { JobSummary } from '@/api/types';
import { UnchangedPollSteps, unchangedBackoffMs } from '@/shared/polling/pollBackoff';
import { showApiError } from '@/shared/ui/notify';

/*
 * ⛔ The URL is written out in full, not assembled from a helper - the same
 * approach as `features/registries/api.ts` and `features/units/api.ts`: the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks in the client code for the literal
 * `/api/v1/…` together with the method next to it, and an extracted prefix would make the action
 * "unreachable from the interface".
 */

/** The most jobs one answer holds (`ListJobsHandler.MaxLimit`): a list this long may have left older jobs out. */
export const JobListCeiling = 50;

/** How often to poll the list while it contains an unfinished job. */
const ListPollMs = 3000;

/**
 * URL of the job list.
 *
 * ⛔ `mine=true` is NOT a cosmetic filter but an access boundary: own jobs are visible
 * without the `System.ViewHealth` permission, others' are not (`Q-156`, `BE-08`). So a request without
 * it from someone without the permission gets `403`, not an empty list: "no jobs"
 * and "you are not shown them" are different answers.
 *
 * ⛔ The owner identifier is NOT passed in the URL and cannot be:
 * the server takes it from the session. A "whose jobs" parameter would turn an exemption
 * from the permission into a way to read someone else's queue.
 */
export function recentJobsUrl(mine: boolean, scope: JobsScope = {}): string {
  const query = new URLSearchParams();
  if (mine) query.set('mine', 'true');
    // ✎ UAT recalc-progress (a5): the project and the schedule parent are filtered by the SERVER - up to the 50-row ceiling, not after it.
  if (scope.projectId !== undefined && scope.projectId !== null) query.set('projectId', String(scope.projectId));
  if (scope.parentJobId !== undefined && scope.parentJobId !== null) query.set('parentJobId', scope.parentJobId);
  if (scope.state !== undefined && scope.state !== null) query.set('state', storedStateOf(scope.state));

  const text = query.toString();

  return text === '' ? '/api/v1/jobs' : `/api/v1/jobs?${text}`;
}

/** Narrowing of the job list by the server (UAT recalc-progress, 08.11). */
export interface JobsScope {
  readonly projectId?: number | null;
  readonly parentJobId?: string | null;
  /** State as the badge shows it. Asked of the server: a failure older than the 50 newest jobs was counted, but not in the list. */
  readonly state?: string | null;
}

/** The state the server keeps: these three are finer readings of `Succeeded`, made for the answer only, and unknown to its filter. */
export function storedStateOf(shown: string): string {
  return shown === 'SucceededWithErrors' || shown === 'SucceededWithIssues' || shown === 'FannedOut' ? 'Succeeded' : shown;
}

/** How often to ask again for the jobs of one state: as often as their number above the list (`useJobsSummary`). */
const StateListPollMs = 10_000;

/**
 * How many rows the header drawer requests (P2-05).
 *
 * ⛔ Without `limit` the server returned the 50-row ceiling every time (each with a correlated author subquery), although
 * the drawer shows fresh own jobs, while the `#/admin/jobs` screen stays on the full list. Polling
 * once per 30 s (3 s with an active job) from every tab multiplies the difference.
 */
export const MyTasksLimit = 20;

/**
 * URL of the "My tasks" drawer in the header: own jobs WITHOUT successful formula recalculations.
 *
 * ⛔ F4-01 (audit-9): the server returns no more than the 50 freshest rows, and every autosave
 * after the start of the previous run adds a new formula-recalculation row. The client-side
 * `isShownInMyTasks` hid them only AFTER the ceiling, so after a few minutes of input a finished export
 * or import dropped out of the response - although `ExportButton` promises that the link stays here.
 * `hideRoutine=true` cuts routine off on the server, BEFORE the ceiling. The `#/admin/jobs` screen (`recentJobsUrl`)
 * still sees everything.
 */
export function myTasksUrl(): string {
    // ✎ UAT recalc-progress (a4): `hideChildren=true` - a project recalculation as ONE record with counters, not 92
    // document rows that would push the remaining jobs out of the ceiling.
  return `/api/v1/jobs?mine=true&hideRoutine=true&hideChildren=true&limit=${String(MyTasksLimit)}`;
}

/**
 * List of recent jobs - own or all.
 *
 * ⚠ Polling stops as soon as the list has no `Queued`/`Running` left:
 * endless polling of finished jobs is a three-second request from every
 * open tab.
 */
export function useRecentJobs(mine: boolean, scope: JobsScope = {}): UseQueryResult<JobSummary[]> {
  const projectId = scope.projectId ?? null;
  const parentJobId = scope.parentJobId ?? null;
  const state = scope.state ?? null;

  return useQuery({
        // ⚠ `mine` is part of the key: otherwise toggling the flag would show
        // a cached answer to a DIFFERENT question - own jobs posing as all.
    queryKey: projectId === null && parentJobId === null && state === null
      ? ['jobs', mine]
      : ['jobs', mine, projectId, parentJobId, state],
    queryFn: () => apiFetch<JobSummary[]>(recentJobsUrl(mine, { projectId, parentJobId, state })),
    refetchInterval: (query) => {
      const list = query.state.data ?? [];
      const active = list.filter((j) => j.state === 'Queued' || j.state === 'Running');
      // A list of one state does not show what is about to enter it: without this the number above would grow and the list would not.
      if (active.length === 0) return state === null ? false : StateListPollMs;

      // PERF-08: ListPollMs (3 s) while something moves; the same answer again and again (a long queue wait)
      // stretches the beat to ~15 s, and every interval carries a +-20 % spread.
      return unchangedBackoffMs(query, query.state.dataUpdatedAt, JSON.stringify(active), [
        ListPollMs,
        ...UnchangedPollSteps.slice(1),
      ]);
    },
  });
}

/**
 * Asks the server to stop a background job.
 *
 * ⛔ Before this action a long job could NOT be stopped AT ALL: the yearly recalculation
 * runs for twenty minutes, and the only way to interrupt it was preemption
 * from inside the scheduler (`D2-64`) - "to stop it, start it again".
 *
 * ⚠ `jobId` is encoded with `encodeURIComponent`, and this is not cosmetic. The identifier
 * looks like `IRecalculationJob#42`, and `#` in a URL STARTS A FRAGMENT: unencoded
 * it truncates the path to `/api/v1/jobs/IRecalculationJob`, the server returns 404, and
 * it looks like "no such job", not like a broken URL. This is exactly what failed
 * step 17 of `smoke.ps1`, while the sixteen steps before it passed.
 *
 * ⚠ The response is `202`, not a result: the job sees the token and closes with the state
 * `Cancelled` at the nearest batch boundary. The state is read back by the same
 * `GET /api/v1/jobs/{jobId}` with which the screen already shows progress.
 */
export function cancelJob(jobId: string): Promise<AcceptedJob> {
  return apiEnqueue(`/api/v1/jobs/${encodeURIComponent(jobId)}/cancel`);
}

/**
 * Asks the server to run a consistency check now.
 *
 * ⛔ A consistency finding CANNOT be "acknowledged" - this is a direct decision
 * of the human (`Q15-03`): it disappears by itself when the next check passes. So
 * an on-demand run is the only way to remove from the list a finding whose cause has already been
 * eliminated; until then the check ran only on the nightly schedule, and what was fixed
 * in the morning stayed red until the next night.
 *
 * ⚠ A reason is required: the run goes under the `System.RunJob` permission and is written to the
 * security log. Empty - `422`; a check is already running - `409` (`ECR-JOB-0409`)
 * with the `jobId` of that job in the failure extensions.
 *
 * ⚠ The response is `202`: a full walk over partitions does not fit in the response. The state
 * is read back by the same `GET /api/v1/jobs/{jobId}`.
 */
export function runConsistencyCheck(reason: string): Promise<AcceptedJob> {
  return apiEnqueue('/api/v1/consistency/run', { reason });
}

/**
 * Job cancellation as a React Query mutation.
 *
 * ⚠ `onSuccess` does NOT invalidate the job state, leaving that to the caller: the screen already
 * polls `GET /jobs/{jobId}` at an interval while the state is `Queued`/`Running`, and
 * a second update source would give two requests per event.
 */
// ⚠ The error type is `unknown`, not `Error`: `showApiError` accepts exactly that,
// and `EcrApiError` arrives here across a boundary where nobody promised an exception class.
export function useCancelJob(
  onCancelled?: () => void,
): UseMutationResult<AcceptedJob, unknown, string> {
  return useMutation({
    mutationFn: cancelJob,
    onSuccess: () => onCancelled?.(),

        // ⛔ The reason is shown by code, not "something went wrong": `409`
        // (`ECR-JOB-0409`) means "the job has already finished" - so the button must be
        // hidden, not retried.
    onError: showApiError,
  });
}

/**
 * Asks the server to retry a failed job (UX-09).
 *
 * ⛔ Directive No. 11, T10 #40. Another user's or a system job - the `System.RunJob` permission
 * (S-2, `D-496`); one's own - the author (`JobsController.Restart`, `RestartJobHandler`). The client does not
 * duplicate the decision - but no longer because it cannot: in commit `a08ac58b` (22.09.2026)
 * `createdByUserId` was added to both `JobStatus` and `JobSummary`. The button is still
 * hidden by whoever shows it (`JobFacts.canRestartJob`/`JobRetry`) via the
 * `isOwnJob` flag, which the CALLER passes from its own context (see the
 * docstring of `JobRetry` in `JobFacts.tsx`), not by an automatic comparison of
 * `createdByUserId` with the session - this is a deliberate choice, not a gap. The server
 * re-checks the owner. The order of refusals is 404 → 403
 * (`err.ECR-AUTH-0403.jobNotYours`) → 409 (the job is not `Failed`).
 *
 * ⚠ The same `jobId`, not a new identifier: a caller that already polls
 * `GET /jobs/{jobId}` keeps following the same progress.
 *
 * ⚠ `encodeURIComponent` - the same reason as in `cancelJob`: `jobId` looks like
 * `IRecalculationJob#42`, and a raw `#` in a URL cuts the path at the fragment
 * (this is exactly what failed step 17 of `smoke.ps1`).
 */
function restartJob(jobId: string): Promise<AcceptedJob> {
  return apiEnqueue(`/api/v1/jobs/${encodeURIComponent(jobId)}/restart`);
}

/**
 * Retry of a failed job as a React Query mutation.
 *
 * ⚠ `onSuccess` does NOT invalidate anything itself: different callers (the "My tasks" drawer,
 * the `#/admin/jobs` card) maintain different lists with different query keys -
 * invalidating here at random would duplicate or miss the caller's key.
 */
export function useRestartJob(
  onRestarted?: () => void,
): UseMutationResult<AcceptedJob, unknown, string> {
  return useMutation({
    mutationFn: restartJob,
    onSuccess: () => onRestarted?.(),
    onError: showApiError,
  });
}
