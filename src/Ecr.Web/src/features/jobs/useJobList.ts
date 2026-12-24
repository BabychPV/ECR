import { useInfiniteQuery, type InfiniteData, type UseInfiniteQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import type { JobSummary } from '@/api/types';
import { JobListCeiling, jobCountUrl, recentJobsUrl, type JobsScope } from '@/features/jobs/api';
import { UnchangedPollSteps, unchangedBackoffMs } from '@/shared/polling/pollBackoff';

type JobListCount = components['schemas']['JobListCount'];

/** One page of the job list. */
export interface JobListPage {
  readonly items: readonly JobSummary[];
  /** Jobs under the filters, all pages together; read with the first page only (`mergePages` takes it from there). */
  readonly totalCount: number | null;
}

/** How often to poll the list while it contains an unfinished job. */
const ListPollMs = 3000;

/** How often to ask again for the jobs of one state: as often as their number above the list (`useJobsSummary`). */
const StateListPollMs = 10_000;

/** A page and, for the first one, the total: a page that is not full is the whole list, so there is nothing to ask. */
async function readPage(mine: boolean, scope: JobsScope, offset: number): Promise<JobListPage> {
  const items = (await apiFetch<JobSummary[] | null>(recentJobsUrl(mine, scope, offset))) ?? [];
  if (offset > 0) return { items, totalCount: null };
  if (items.length < JobListCeiling) return { items, totalCount: items.length };

  const count = await apiFetch<JobListCount | null>(jobCountUrl(mine, scope));

  return { items, totalCount: count?.total ?? null };
}

/**
 * The job list of `/admin/jobs` - own or all - in pages of 50, newest first.
 *
 * ⚠ Polling stops as soon as the list has no `Queued`/`Running` left: endless polling of finished jobs is a
 * three-second request from every open tab.
 *
 * ⚠ A module of its own, not in `api.ts`: that one is in the chunk of every route (the "My tasks" header).
 */
export function useJobList(
  mine: boolean,
  scope: JobsScope = {},
): UseInfiniteQueryResult<InfiniteData<JobListPage, number>> {
  const projectId = scope.projectId ?? null;
  const parentJobId = scope.parentJobId ?? null;
  const state = scope.state ?? null;

  return useInfiniteQuery({
    // ⚠ `mine` is part of the key: otherwise toggling the flag would show a cached answer to a DIFFERENT question -
    // own jobs posing as all.
    queryKey: ['jobs', 'list', mine, projectId, parentJobId, state],
    initialPageParam: 0,
    queryFn: ({ pageParam }) => readPage(mine, { projectId, parentJobId, state }, pageParam),
    getNextPageParam: (last, pages) => {
      const next = pages.length * JobListCeiling;
      const total = pages[0]?.totalCount ?? null;

      return last.items.length < JobListCeiling || (total !== null && next >= total) ? undefined : next;
    },
    refetchInterval: (query) => {
      const pages = query.state.data?.pages ?? [];
      const active = pages.flatMap((page) => page.items).filter((j) => j.state === 'Queued' || j.state === 'Running');
      // A list of one state does not show what is about to enter it: without this the number above would grow and the list would not.
      if (active.length === 0 && state === null) return false;
      // Every poll reads all loaded pages again: the more of them, the rarer, so that the load stays that of one page.
      if (pages.length > 1) return StateListPollMs * pages.length;
      if (active.length === 0) return StateListPollMs;

      // PERF-08: ListPollMs (3 s) while something moves; the same answer again and again (a long queue wait)
      // stretches the beat to ~15 s, and every interval carries a +-20 % spread.
      return unchangedBackoffMs(query, query.state.dataUpdatedAt, JSON.stringify(active), [
        ListPollMs,
        ...UnchangedPollSteps.slice(1),
      ]);
    },
  });
}
