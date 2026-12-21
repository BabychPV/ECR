import type { QueryClient } from '@tanstack/react-query';
import type { CursorPage } from '@/api/fetchAllPages';
import { queryKeys } from '@/api/queryKeys';
import type { TemplateVersionSummary } from '@/api/types';
import { templateVersionsQuery } from './templateQueries';

/*
 * ⚠ A separate module from templateQueries.ts (review L10, M3): the pool is needed only by the project creation dialog, while
 * templateQueries statically pulls `TemplateVersionPage` at the edge of the D-132 budget — every byte there counts.
 */

/** How many templates are read at once in `versionsOfTemplatesQuery`. */
export const VersionsConcurrency = 4;

/**
 * Versions of SEVERAL templates — per template, but at most `VersionsConcurrency` requests at once (review L10, L5).
 *
 * ⛔ The project creation dialog put `useQueries` on EVERY template of the list — at once; with a list of all pages
 * (PSS-19c) that is hundreds of requests in one instant. The batch `GET /templates/versions?ids=` is not suitable here: the server returns in
 * it only the first 100 versions of a template (`PerTemplateVersionLimit`) from the oldest — the newest published ones, which are
 * chosen for a new project, would silently vanish on a long history. So — the same full version list per template
 * (`templateVersionsQuery`, its key and cache), only through a pool of four.
 *
 * ⚠ The response is an array in `templateIds` order. Each template is read via `fetchQuery` under its own key
 * `versionsOf(id)`: the template card and breadcrumbs take from the same place, without a second request.
 */
export function versionsOfTemplatesQuery(client: QueryClient, templateIds: readonly number[]) {
  return {
    queryKey: [...queryKeys.templates.allVersionsOf(), 'many', ...templateIds] as const,
    queryFn: async ({ signal }: { signal?: AbortSignal }): Promise<CursorPage<TemplateVersionSummary>[]> => {
      const results: CursorPage<TemplateVersionSummary>[] = new Array(templateIds.length);
      let next = 0;

      const worker = async (): Promise<void> => {
        while (next < templateIds.length) {
          signal?.throwIfAborted();
          const index = next;
          next += 1;
          results[index] = await client.fetchQuery(templateVersionsQuery(templateIds[index]));
        }
      };

      await Promise.all(Array.from({ length: Math.min(VersionsConcurrency, templateIds.length) }, worker));

      return results;
    },
  } as const;
}
