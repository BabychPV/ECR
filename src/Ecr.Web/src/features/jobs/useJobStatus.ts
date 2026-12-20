import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { JobStatus } from '@/api/types';
import { jobRefetchInterval } from '@/features/workflow/jobFollow';

/*
 * ⚠ A separate module, not in `api.ts`: `api.ts` is pulled in by the header ("My tasks") and
 * screens with background tasks, i.e. it is in the chunk of EVERY route, and an extra
 * hook there would grow the budget of all of them (`D-132`, PipelinePage is near the 250 KB limit).
 */
/** How often to poll the state of one task while it is running. */
const JobPollMs = 1500;

/**
 * State of one task (`GET /jobs/{id}`) — for the task drawer on `/admin/jobs`.
 *
 * ⚠ Polling stops as soon as the task has finished: endless polling
 * of a finished task is a request per second from every open tab. A schedule
 * parent (P4) is already `Succeeded`, but the children are still being calculated — then polling
 * continues.
 *
 * ⚠ The key `['job', id]` is the same one that cancel and restart invalidate.
 * The page (the drawer footer) and the lazy drawer content read ONE request.
 *
 * ⛔ `encodeURIComponent`: the identifier can contain `#` and `~` (`smoke.ps1`, step
 * 17), and without encoding `#` started the URL fragment — `404`.
 */
export function useJobStatus(jobId: string | null): UseQueryResult<JobStatus> {
  return useQuery({
    queryKey: ['job', jobId],
    queryFn: () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(jobId ?? '')}`),
    enabled: jobId !== null,
    // PERF-08: the same rule as every job poller (queue back-off, ±20 % spread, `FannedOut` keeps polling).
    refetchInterval: (query) => jobRefetchInterval(query, JobPollMs),
    retry: false,
  });
}
