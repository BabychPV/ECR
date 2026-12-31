import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { JobSummary } from '@/api/types';
import { myTasksUrl } from './api';
import { jittered, jitteredUp, stepOf, streakOf } from '@/shared/polling/pollBackoff';
import { pollingJobCount } from './myTasks';
import { MyTasksQueryKey } from './myTasksKey';

/*
 * ⛔ The address is NOT typed again here: it is taken from `myTasksUrl`
 * (`features/jobs/api.ts`), where the rest of the client `/api/v1/jobs` literals live.
 * A second copy of the string is a second place to remember to edit, and the first
 * reason for a divergence between the header and the queue screen.
 */

/** Polling while there are `Queued`/`Running` among the OWN jobs. */
export const MyTasksActivePollMs = 3_000;

/**
 * Polling when there are no active jobs.
 *
 * ⛔ Not `false`, and this is not wastefulness but exactly what the indicator
 * exists for. `useJobList` stops polling on an empty list — and is
 * right: the `#/admin/jobs` screen is opened to look at the queue NOW.
 * The header, however, must NOTICE the appearance of a job that did not exist a second ago —
 * including one queued from another tab or another device (`UX-09`: the source is
 * the server, so the indicator survives both the tab and a restart). Stopped polling
 * would mean the badge appears only after the next navigation.
 *
 * ⚠ 30 s is the same `staleTime` as the global query client
 * (`app/queryClient.ts:52`), i.e. when idle the header goes to the server no
 * more often than any other app query already considers its value
 * stale.
 */
export const MyTasksIdlePollMs = 30_000;

/** Header polling pace over the list of own jobs (P2-05: formula recalculation does not speed it up). */
export function myTasksPollMs(jobs: readonly JobSummary[] | undefined): number {
  return pollingJobCount(jobs) > 0 ? MyTasksActivePollMs : MyTasksIdlePollMs;
}

/**
 * PERF-08: while something among the own jobs is active but the response does NOT change (the job is queued or a step
 * is long) — the header slows down: 3 → 5 → 8 → 12 → 15 s. As soon as something changes (a new row, state, percent,
 * message) — 3 s again, so progress stays live.
 */
export const MyTasksBackoffSteps: readonly number[] = [
  MyTasksActivePollMs,
  5_000,
  8_000,
  12_000,
  15_000,
  15_000,
  15_000,
  15_000,
  // ✎ fx-live-b88-meds: an "active" job that stands unchanged for long is effectively idle — then the idle pace (≥ 30 s).
  MyTasksIdlePollMs,
];

/** Signature of the active rows: equality of two signatures means "nothing changed between two responses". */
function activeSignature(jobs: readonly JobSummary[] | undefined): string | null {
  const active = (jobs ?? []).filter((job) => pollingJobCount([job]) > 0);

  return active.length === 0 ? null : JSON.stringify(active);
}

/**
 * `refetchInterval` of the drawer: pace `myTasksPollMs` + backoff on an unchanged response + ±20 % jitter (when idle — upward only: 30–36 s, ≤ 2 requests per minute).
 *
 * ⚠ Jitter is needed when idle (30 s) too: otherwise a thousand tabs opened at 09:00 hit the server at one moment.
 */
export function myTasksRefetchInterval(query: {
  readonly state: { readonly data: readonly JobSummary[] | undefined; readonly dataUpdatedAt: number };
}): number {
  const { data, dataUpdatedAt } = query.state;
  const signature = activeSignature(data);
  const streak = streakOf(query, dataUpdatedAt, signature);
  if (signature === null) return jitteredUp(myTasksPollMs(data), dataUpdatedAt);

  const step = stepOf(MyTasksBackoffSteps, streak);

  return step >= MyTasksIdlePollMs ? jitteredUp(step, dataUpdatedAt) : jittered(step, dataUpdatedAt);
}

/**
 * Own background jobs for the "My tasks" drawer in the header (`UI-07`, `BE-08`).
 *
 * ⛔ `mine=true` is NOT a client filter. The server takes the owner from the session
 * (`JobsController.List`), and that is exactly why the list of own jobs is available WITHOUT
 * the `System.ViewHealth` right (`Q-156`). Filtering the already received array by
 * `createdByUserId` is not only redundant — it is impossible: without `mine` a user without
 * the right would get `403` before any filtering.
 *
 * ⚠ The query key is its OWN (`['jobs', 'my-tasks']`), not the queue screen's `['jobs', true]`:
 * since F4-01 the header asks the server for something DIFFERENT (`hideRoutine=true` — without successful formula
 * recalculations), and a shared key would show one response disguised as another. The prefix
 * `['jobs']` is the same, so invalidations of `['jobs']` (import, retry, cancel) affect both.
 */
export function useMyTasks(): UseQueryResult<JobSummary[]> {
  return useQuery({
    queryKey: MyTasksQueryKey,
    queryFn: () => apiFetch<JobSummary[]>(myTasksUrl()),
    refetchInterval: (query) => myTasksRefetchInterval(query),
  });
}

/** How many own jobs are running, by the answer that the header has already got: this hook itself asks nothing. */
export function useOwnActiveJobs(): number {
  return (
    useQuery({ queryKey: MyTasksQueryKey, queryFn: () => apiFetch<JobSummary[]>(myTasksUrl()), select: pollingJobCount, enabled: false }).data ?? 0
  );
}
