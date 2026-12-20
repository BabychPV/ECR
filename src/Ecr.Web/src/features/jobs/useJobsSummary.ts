import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Queue counters for the `/admin/jobs` metrics strip (`GET /jobs/summary`). */
export type JobsSummary = components['schemas']['JobsSummary'];

/** How often to refresh the counters while the screen is open. */
const SummaryPollMs = 10_000;

/**
 * Queue counters (UI-28, LS-F).
 *
 * ⛔ The strip comes from the SERVER, not from the list: the list holds only the latest tasks, and counting
 * over it would pass itself off as the state of the whole queue, and "failed over the day" cannot
 * be counted from it at all.
 *
 * ⚠ `mine` — the same bound as in the list: without the `System.ViewHealth` right
 * the server returns only the user's own (`?mine=true`), otherwise `403`.
 *
 * ⚠ A separate module, not in `api.ts`: `api.ts` is in the chunk of every route
 * (the "My tasks" header), and this hook would grow the budget of all of them (`D-132`).
 */
export function useJobsSummary(mine: boolean): UseQueryResult<JobsSummary> {
  return useQuery({
    queryKey: ['jobs-summary', mine],
    queryFn: () => apiFetch<JobsSummary>(mine ? '/api/v1/jobs/summary?mine=true' : '/api/v1/jobs/summary'),
    refetchInterval: SummaryPollMs,
  });
}
