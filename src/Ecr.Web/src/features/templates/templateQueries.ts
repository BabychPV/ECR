import type { CursorPage } from '@/api/fetchAllPages';
import { queryKeys } from '@/api/queryKeys';
import type { TemplateSummary, TemplateVersionSummary } from '@/api/types';

/*
 * ⛔ PSS-19c: a single description of the "all templates" and "all template versions" queries — the key + `queryFn` together (like `projectsQuery`,
 * AN-91 / L8-10). The keys `queryKeys.templates.list()` / `versionsOf(id)` were read by a dozen screens, each with its own
 * `queryFn` and `?limit=100`: the 101st template or version silently did not exist for the choice, and the shared key meant that
 * whoever read first determined what the others would see. The guard is `templateQueries.guard.test.ts`.
 *
 * ⚠ `fetchAllPages` — by a lazy `import()` (review L10, M3): the query description is statically pulled by routes at the budget edge
 * `D-132` (`TemplateVersionPage` — 249.6 KB with the 250 limit), while the page walk itself is needed only at the moment of reading,
 * which is asynchronous anyway. The chunk is shared and after the first read — in the browser cache.
 */

/** `GET /api/v1/templates` — all pages (`fetchAllPages`), under the key `queryKeys.templates.list()`. */
export const templatesListQuery = {
  queryKey: queryKeys.templates.list(),
  queryFn: async ({ signal }: { signal?: AbortSignal }): Promise<CursorPage<TemplateSummary>> =>
    (await import('@/api/fetchAllPages')).fetchAllPages<TemplateSummary>('/api/v1/templates', { signal }),
} as const;

/**
 * `GET /api/v1/templates/{id}/versions` — all template versions, under the key `queryKeys.templates.versionsOf(id)`.
 *
 * ⚠ `templateId` accepts `undefined` (no template chosen yet) — like the key itself; the request is then disabled by the caller
 * (`enabled`), not by this description.
 */
export function templateVersionsQuery(templateId: number | undefined) {
  return {
    queryKey: queryKeys.templates.versionsOf(templateId),
    queryFn: async ({ signal }: { signal?: AbortSignal }): Promise<CursorPage<TemplateVersionSummary>> =>
      (await import('@/api/fetchAllPages')).fetchAllPages<TemplateVersionSummary>(
        `/api/v1/templates/${String(templateId)}/versions`,
        { signal },
      ),
  } as const;
}
