import type { QueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { PagedProjects } from '@/api/types';

/**
 * ALL visible projects — for project selection (`X-07`).
 *
 * ⛔ Screens asked for `?limit=200` and showed what came: the 201st project
 * simply did not exist for selection, and nothing on screen said the list
 * was truncated. The response is cursor-based, so here — page-by-page traversal to the end
 * (`fetchAllPages`: 500 per page, safety stop at 20 pages — PSS-19c made
 * this traversal shared by all lists).
 *
 * ⚠ The response shape is the same (`PagedProjects`), and the cache key is the same
 * (`['projects']`): neighbouring screens that read it get the same object.
 * `nextCursor` is not `null` only when the safety stop fired — i.e. the list
 * is truly incomplete, and the caller can say so.
 *
 * ⚠ `fetchAllPages` — via a lazy `import()` (review L10, M3): this module is in the app's entry chunk
 * (`breadcrumbResolvers`), and a static import would put the page traversal on the account of EVERY route (`D-132`).
 */
export async function fetchAllProjects(context: { signal?: AbortSignal } = {}): Promise<PagedProjects> {
  const { fetchAllPages } = await import('@/api/fetchAllPages');

  return fetchAllPages<PagedProjects['items'][number]>('/api/v1/projects', { signal: context.signal });
}

/**
 * The single description of the "all projects" query (AN-91 / L8-10): key + `queryFn` together, so that no screen puts under
 * `['projects']` its own shape (truncated `?limit=200` etc.). Use as `useQuery({ ...projectsQuery, enabled })`.
 *
 * ⚠ `DocumentPage` no longer reads the project list (PSS-19a: project state — from the document card); the guard
 * `projectsQueryKey.guard.test.ts` requires that everyone who takes the `['projects']` key also takes `fetchAllProjects`.
 */
export const projectsQuery = {
  queryKey: queryKeys.projects.all(),
  queryFn: fetchAllProjects,
} as const;

/**
 * F318: what the server has just answered about one project, put into the list that is already read (`null` - it is gone). The dialog closes on
 * the answer, not after the next reading, and the page must not offer the same action a second time until then.
 */
export function noteProject(client: QueryClient, projectId: number, change: Partial<PagedProjects['items'][number]> | null): void {
  client.setQueryData<PagedProjects>(projectsQuery.queryKey, (list) =>
    list === undefined
      ? undefined
      : {
          ...list,
          items: list.items.flatMap((item) => (item.id !== projectId ? [item] : change === null ? [] : [{ ...item, ...change }])),
        },
  );
}
