import { useInfiniteQuery, type UseInfiniteQueryResult, type InfiniteData } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

export type ProjectTasks = components['schemas']['ProjectTasksDto'];
export type ProjectTaskItem = components['schemas']['ProjectTaskItemDto'];

/** Page size: the drawer shows the start of the list, the rest via the "Show more" button. */
export const ProjectTasksPageSize = 50;

/** Polling while the drawer is open. */
const OpenedPollMs = 60_000;

/**
 * Freshness while the drawer is closed (the button counter): project tasks change slowly (activation, end of window,
 * source record), and the server request is heavier than its neighbours - hence 5 min, not 60 s.
 */
const ClosedStaleMs = 300_000;

/**
 * ✎ project-window (stage 6, §9 item 5): "Project tasks" - activate next year's draft, submit/approve sheets
 * for archiving, assign a source for the year (`GET /api/v1/me/project-tasks`).
 *
 * ⛔ Whose task it is is decided by the server (the recipient of the year transition with the "My tasks" channel; the project lead); the client does not
 * filter. A task disappears on its own as soon as the condition is met (a live query).
 * ⚠ The key `['project-tasks', 'mine']` is shared by the drawer block and the button counter: one request for both.
 */
export function useProjectTasks(opened: boolean): UseInfiniteQueryResult<InfiniteData<ProjectTasks, string | null>> {
  return useInfiniteQuery({
    queryKey: ['project-tasks', 'mine'],
    initialPageParam: null as string | null,
    queryFn: ({ pageParam }) =>
      apiFetch<ProjectTasks>(
        `/api/v1/me/project-tasks?limit=${String(ProjectTasksPageSize)}${
          pageParam === null ? '' : `&cursor=${encodeURIComponent(pageParam)}`
        }`,
      ),
    // ⚠ The button is in the header of EVERY route: a corrupted response (not a page object) must not crash the header.
    getNextPageParam: (last: ProjectTasks | null) => last?.nextCursor ?? undefined,
    refetchOnWindowFocus: true,
    refetchInterval: opened ? OpenedPollMs : false,
    staleTime: opened ? 0 : ClosedStaleMs,
  });
}

/** All loaded rows in sequence (server order: kind by kind, within a kind - by project). */
export function projectTaskItems(data: InfiniteData<ProjectTasks, string | null> | undefined): readonly ProjectTaskItem[] {
  return data?.pages.flatMap((page: ProjectTasks | null) => (Array.isArray(page?.items) ? page.items : [])) ?? [];
}

/**
 * Where a task leads: activation and year readiness - the project's "Lifecycle" tab (the Activate button and the year
 * readiness panel); a source for the year and a source project without a successor (§7.7) - the stream drawer on "External calculations" (one stream) or the list itself (several).
 */
export function projectTaskHref(item: Pick<ProjectTaskItem, 'kind' | 'projectId' | 'calcSubjectId'>): string {
  if (item.kind === 'AssignYearSource' || item.kind === 'SourceProjectNoSuccessor') {
    return item.calcSubjectId === null || item.calcSubjectId === undefined
      ? '/admin/external-calculations'
      : `/admin/external-calculations?panel=subject-${String(item.calcSubjectId)}`;
  }

  return `/projects/${String(item.projectId)}/lifecycle`;
}
