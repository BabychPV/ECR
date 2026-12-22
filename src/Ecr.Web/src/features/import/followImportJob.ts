import type { QueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import type { JobStatus } from '@/api/types';
import { refreshAfterDataChange } from '@/features/grid/refreshAfterDataChange';
import { invalidateSlices } from '@/features/grid/sliceCache';
import { QueuedPollSteps, randomJittered, stepOf } from '@/shared/polling/pollBackoff';
import { untilTabVisible } from '@/shared/polling/tabVisibility';
import { outcomeOf, pollInterval, PollMs, type PlainJobOutcome } from '@/features/workflow/jobFollow';

/**
 * How long to follow a background import before giving up.
 *
 * ⚠ An import above `LargeImportThreshold` (2000 cells) runs as a job for minutes, not
 * hours; the limit is needed so the tab does not ask the server forever about a job that,
 * say, was deleted.
 */
const FollowMaxMs = 30 * 60_000;

/** How many polls in a row may fail with a transient refusal before tracking gives up (X2-04). */
const FollowMaxFailures = 5;

/**
 * Whether a polling refusal is transient: network drop, `408`/`429`, `5xx`. `401`/`403`/`404` and other `4xx` are
 * final (rights, no such job).
 */
function isTransientFailure(error: unknown): boolean {
  if (!(error instanceof EcrApiError)) return true;

  const status = error.problem.status;

  return status >= 500 || status === 408 || status === 429;
}

/** Parameters for tests: interval and time limit. */
export interface FollowImportOptions {
  readonly pollMs?: number;
  readonly maxMs?: number;
  readonly wait?: (ms: number) => Promise<void>;
}

const sleep = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

/**
 * Follows a background import (`202` + `jobId`) and after the final state
 * re-reads the document slices (`G1-07`).
 *
 * ⛔ Before that the `202` branch invalidated only `['jobs']`: when the job finished,
 * the grid of the open document showed data from BEFORE the import (slice `staleTime` —
 * 5 min, `refetchOnWindowFocus: false`), and edits to the imported rows went with an
 * old version and got `409` on a «foreign» change whose author was the person themselves.
 *
 * ⚠ Re-reading — on ANY final state, not only success: what exactly the
 * failed job managed to write, the client does not know, and an extra refetch is cheaper
 * than a falsehood on screen. Targeted (`invalidateSlices`), like the synchronous branch.
 *
 * @returns Tracking summary; `unknown` — the state could not be read (no
 * right `GET /jobs/{id}`, network) or time ran out: then slices are only marked
 * stale through the same targeted invalidation — it will not get worse.
 */
export async function followImportJob(
  queryClient: QueryClient,
  jobId: string,
  documentId: number,
  periodKey: number,
  options: FollowImportOptions = {},
): Promise<PlainJobOutcome> {
  const pollMs = options.pollMs ?? PollMs;
  const maxMs = options.maxMs ?? FollowMaxMs;
  const wait = options.wait ?? sleep;
  const startedAt = Date.now();

  let outcome: PlainJobOutcome = 'unknown';
  let failures = 0;
  let queuedStreak = 0;
  for (;;) {
    // PERF-16: a hidden tab does not ask (the loop is not a TanStack interval, so it must pause itself); the first
    // request after the tab returns tells the final state at once.
    await untilTabVisible();
    try {
      const job = await queryClient.fetchQuery({
        queryKey: ['job', jobId],
        queryFn: () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(jobId)}`),
        staleTime: 0,
        retry: false,
      });
      failures = 0;
      queuedStreak = job.state === 'Queued' ? queuedStreak + 1 : 0;

      if (pollInterval(job.state) === false) {
        outcome = outcomeOf(job.state, false);
        break;
      }
    } catch (error) {
      // ⛔ X2-04: one polling failure (network drop, 5xx, 429) ended tracking — slices
      // were marked stale BEFORE the end of the import, and the grid stayed with old data and
      // `409` on its own edits. We survive a transient refusal with several attempts in a row;
      // a final one (no right, no such job) — no: asking further makes no sense.
      failures += 1;
      if (!isTransientFailure(error) || failures >= FollowMaxFailures) break;
    }

    if (Date.now() - startedAt >= maxMs) break;
    // PERF-08: while the import waits in the queue the beat backs off 2 -> 4 -> 8 -> 15 s (+-20 %); a started job
    // is asked at `pollMs` again. An explicit `pollMs` (tests) keeps the fixed beat.
    await wait(queuedStreak > 0 && options.pollMs === undefined ? randomJittered(stepOf(QueuedPollSteps, queuedStreak)) : pollMs);
  }

  await invalidateSlices(queryClient, { documentId, periodKey });
  await refreshAfterDataChange(queryClient, documentId, { kind: 'period', periodKey });
  await queryClient.invalidateQueries({ queryKey: ['jobs'] });

  return outcome;
}
