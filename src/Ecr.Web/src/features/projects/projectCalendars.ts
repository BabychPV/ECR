import { useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { PeriodCalendarDto } from '@/api/types';

/** How many calendars run at once — the same limit as in `useProjectCalendars` (N4-08). */
const Concurrency = 4;

/** Project calendars in batches of {@link Concurrency}; a failure of one — `undefined` for it, not a failure of all. */
export async function fetchCalendars(projectIds: readonly number[]): Promise<(PeriodCalendarDto | undefined)[]> {
  const result: (PeriodCalendarDto | undefined)[] = [];
  for (let start = 0; start < projectIds.length; start += Concurrency) {
    const batch = projectIds.slice(start, start + Concurrency);
    const answers = await Promise.allSettled(
      batch.map((id) => apiFetch<PeriodCalendarDto>(`/api/v1/projects/${String(id)}/periods`)),
    );
    result.push(...answers.map((answer) => (answer.status === 'fulfilled' ? answer.value : undefined)));
  }

  return result;
}

/**
 * ✎ g1/g3 (layout 08.11): calendars of ALL visible projects for the document list — the "Year" filter years and the
 * period state in the 12-month strip. One wrapper query instead of `useQueries`/`useProjectCalendars`: the DocumentsPage route
 * is near the `D-132` limit (250 KB gzip), and the `periodStates` module would pull in date formatting that is not needed here
 * (`useQueries` does not fit either: +1 KB, checked 09.11).
 *
 * ✎ g1 (acceptance 09.11, P3): the strip frame is the project's current period (`isCurrent`, D-77), the same as in the project
 * header. ⛔ Root of the discrepancy: the wrapper is cached under its OWN key with `staleTime` 60 s, while "Pin current
 * period…", Reopen, Activate update the calendar under the key `['periods', id]` (project header, Periods, Settings) —
 * and the document list still outlined the old current period for a minute. Now for each project the FRESHER of
 * the two is taken: the calendar `['periods', id]` if updated after the wrapper, otherwise the wrapper's.
 */
export function useCalendarsOf(projectIds: readonly number[]): readonly (PeriodCalendarDto | undefined)[] {
  const queryClient = useQueryClient();
  const key = projectIds.join(',');
  const query = useQuery({
    queryKey: ['periods', 'many', key],
    queryFn: () => fetchCalendars(projectIds),
    enabled: projectIds.length > 0,
    staleTime: 60_000,
  });

  const many = query.data;
  if (many === undefined) return [];

  return projectIds.map((id, index) => {
    const own = queryClient.getQueryState<PeriodCalendarDto>(['periods', id]);
    return own?.data !== undefined && own.dataUpdatedAt > query.dataUpdatedAt ? own.data : many[index];
  });
}
