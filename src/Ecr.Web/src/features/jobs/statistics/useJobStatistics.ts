import { keepPreviousData, useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { GroupBy, JobStatistics, PeriodWindow } from './jobStatisticsModel';

/**
 * Job performance statistics for a period (`GET /jobs/statistics`).
 *
 * ⚠ The period bounds go to the server as MOMENTS (ISO, UTC), computed from the reader's local calendar: a "day" is their
 * day, not a UTC day.
 *
 * ⚠ `mine` — the same boundary as in the log: without the `System.ViewHealth` permission the server returns only own runs
 * (`?mine=true`), otherwise `403`.
 *
 * ⚠ The previous response stays on screen while the next one is in flight (`keepPreviousData`): switching the grouping or
 * the period must not flash an empty screen.
 */
export function useJobStatistics(window: PeriodWindow, groupBy: GroupBy, mine: boolean): UseQueryResult<JobStatistics> {
  const from = window.from.toISOString();
  const to = window.to.toISOString();
  const compareFrom = window.compareFrom.toISOString();

  return useQuery({
    queryKey: ['jobs-statistics', from, to, compareFrom, groupBy, mine],
    queryFn: () => {
      const params = new URLSearchParams({ from, to, compareFrom, groupBy });
      if (mine) params.set('mine', 'true');

      return apiFetch<JobStatistics>(`/api/v1/jobs/statistics?${params.toString()}`);
    },
    placeholderData: keepPreviousData,
    staleTime: 60_000,
  });
}
