import { useEffect, useRef, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import type { JobStatus } from '@/api/types';
import { jobRefetchInterval, outcomeOf, type PlainJobOutcome } from '@/features/workflow/jobFollow';
import { problemText } from '@/shared/ui/problemText';
import { runConsistencyCheck } from './api';

/**
 * The right required by `POST /api/v1/consistency/run`
 * (`RunConsistencyCheckHandler.Permission`).
 *
 * ⚠ Not `System.ViewHealth`, which opens the screen itself: the log is read by
 * more people than may queue a full partition sweep.
 */
export const RunConsistencyPermission = 'System.RunJob';

/** Key of the findings list — what is re-read after a successful run. */
export const ConsistencyIssuesKey = ['consistency-issues'] as const;

/**
 * Failure code "the check is already queued or running"
 * (`RunConsistencyCheckHandler.AlreadyRunningErrorCode` = `ErrorCodes.JobStateConflict`).
 */
const AlreadyRunningCode = 'ECR-JOB-0409';

/**
 * The task the server named in the "the check is already running" failure; `null` — this is another
 * failure or the task is not named.
 *
 * ⛔ The branching is by CODE, not by the `409` status: the same status is given by
 * other conflicts, and they remain failures with `ErrorAlert`.
 *
 * ⚠ `jobId` lies flat at the top level of the body: `ExceptionHandlingMiddleware`
 * copies the handler's `Details` into `problem.Extensions`, and `problemOf` puts everything
 * non-standard into `extensions2`. A `409` without `jobId` remains a failure: there is
 * nothing to follow, and "running" without a task would be an untruth about the server state.
 */
function runningJobOf(error: unknown): string | null {
  if (!(error instanceof EcrApiError) || problemText(error).code !== AlreadyRunningCode) return null;

  const jobId = error.problem.extensions2?.['jobId'];

  return typeof jobId === 'string' && jobId.length > 0 ? jobId : null;
}

/** State of the manual consistency check run for the screen. */
export interface ConsistencyRun {
  /** Queue the check with a reason. */
  start: (reason: string) => void;

  /** The queueing request is still in flight. */
  isStarting: boolean;

  /** Failure of QUEUEING (not of the task); `null` — there was no failure. */
  startError: unknown;

  /** Tracking outcome; `null` — nothing was queued in this screen session. */
  outcome: PlainJobOutcome | null;

  /** Server text about the task failure, if there is one. */
  failure: string | null;

  /**
   * We follow the task queued by someone else or earlier: the server answered
   * `409 ECR-JOB-0409` and named its `jobId`.
   */
  joined: boolean;
}

/**
 * A consistency check run "now" and tracking of it.
 *
 * ⛔ The polling and outcome rule are shared (`jobFollow.ts`), there is none of its own
 * here. Likewise there is no own "we give up" timer: after a server fix
 * the task retries sleep 30 → 60 → 120 s, and up to `Failed` ~210 s may pass.
 * A client limit shorter than this would show "failed" on a task that is still
 * running — i.e. an untruth about the server state.
 *
 * ⛔ "The state could not be read" (`GET /jobs/{id}` requires a separate right) is
 * `unknown`, not "running": `retry: false` and `outcomeOf(…, isError)`.
 *
 * ⚠ The findings list is re-read ONCE per task, on the final
 * `Succeeded`, not on the `202` response: at the moment of queueing the check has not yet written
 * anything (the same defect that went through `SnapshotsPage`).
 */
export function useConsistencyRun(): ConsistencyRun {
  const queryClient = useQueryClient();
  const [jobId, setJobId] = useState<string | null>(null);
  const [joined, setJoined] = useState(false);

  const enqueue = useMutation({
    mutationFn: runConsistencyCheck,
    onSuccess: (job) => {
      setJoined(false);
      setJobId(job.jobId);
    },
    // ⚠ The check is already running — this is not a failure but the same task the person
    // wanted: we follow it the same way as our own (and likewise re-read
    // the list on its `Succeeded`).
    onError: (error) => {
      const running = runningJobOf(error);
      if (running === null) return;

      setJoined(true);
      setJobId(running);
    },
  });

  const job = useQuery({
    queryKey: ['job', jobId],
    queryFn: () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(jobId ?? '')}`),
    enabled: jobId !== null,
    refetchInterval: (query) => jobRefetchInterval(query),
    retry: false,
  });

  const outcome = jobId === null ? null : outcomeOf(job.data?.state, job.isError);

  // ⚠ A `ref`, not state: re-read the list exactly once per task, not on every render.
  const reported = useRef<string | null>(null);

  useEffect(() => {
    if (jobId === null || outcome !== 'succeeded' || reported.current === jobId) return;

    reported.current = jobId;
    void queryClient.invalidateQueries({ queryKey: ConsistencyIssuesKey });
  }, [jobId, outcome, queryClient]);

  return {
    start: (reason) => enqueue.mutate(reason),
    isStarting: enqueue.isPending,
    startError: runningJobOf(enqueue.error) === null ? enqueue.error : null,
    outcome,
    failure: outcome === 'failed' ? (job.data?.error ?? null) : null,
    joined,
  };
}
