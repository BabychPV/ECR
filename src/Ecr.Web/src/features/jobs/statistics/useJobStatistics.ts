import { keepPreviousData, useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { GroupBy, JobStatistics, PeriodWindow } from './jobStatisticsModel';

/**
 * Статистика продуктивності задач за період (`GET /jobs/statistics`).
 *
 * ⚠ Межі періоду йдуть на сервер МОМЕНТАМИ (ISO, UTC), порахованими з місцевого календаря читача: «доба» — це його
 * доба, а не доба UTC.
 *
 * ⚠ `mine` — та сама межа, що в журналі: без права `System.ViewHealth` сервер віддає лише власні запуски
 * (`?mine=true`), інакше `403`.
 *
 * ⚠ Попередня відповідь лишається на екрані, поки летить наступна (`keepPreviousData`): перемикання групування чи
 * періоду не має блимати порожнім екраном.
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
