import {
  keepPreviousData,
  useInfiniteQuery,
  type InfiniteData,
  type UseInfiniteQueryResult,
} from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { nextCursorOf } from '@/features/common/infiniteList/mergePages';

/*
 * ✎ campaign-attention (mockup ★ `docs/design/hybrid/campaign`): the campaign BY DOCUMENTS — `GET /api/v1/campaign/documents`.
 *
 * ⛔ The list is NOT narrowed by the projects on which the user has a grant (`Q15-07`): access is given by the separate right
 * `Report.ViewCampaign`. `projectId` here is only the person's choice in the screen header, not a narrowing to "own".
 *
 * ⚠ Types come from the GENERATED schema, not handwritten (`A7-34`/`A7-35`/`A7-36`). The old per-project summary
 * (`GET /api/v1/campaign/summary`) was removed together with the server as soon as the screen moved to this URL.
 *
 * ⛔ Totals (`totals`), classes (`attention`, `progress`), deadlines and "who must act" are computed by the server.
 */

/** Response: totals over the scope's documents (period ∩ project ∩ search, F-6), all projects of the period, a page of rows. */
export type CampaignDocuments = components['schemas']['CampaignDocumentsResponse'];

/**
 * Totals over the SCOPE's documents — period ∩ selected project ∩ search (F-6); the class filter (chip) does not narrow the scope, so
 * the chip counter is what a click on it will show. `null` in state-dependent ones — R-1.
 */
export type CampaignDocumentTotals = components['schemas']['CampaignDocumentTotals'];

/** A row: one document. */
export type CampaignDocumentRow = components['schemas']['CampaignDocumentRow'];

/** A campaign project (section header). */
export type CampaignProjectRow = components['schemas']['CampaignProjectRow'];

/** Document attention class (server). */
export type CampaignAttention = NonNullable<components['schemas']['CampaignAttention']>;

/** A chip / flow band stage — a server filter. */
export type CampaignDocumentFilter = NonNullable<components['schemas']['CampaignDocumentFilter']>;

/** Who must act next. */
export type CampaignActor = components['schemas']['CampaignActor'];

/** What is applied to the list (without the cursor). */
export interface CampaignDocumentsFilter {
  readonly periodKey: number;
  readonly filter: CampaignDocumentFilter;
  readonly projectId: number | null;
  readonly search: string;
}

/** Query string; empty parts are not passed. */
export function campaignDocumentsQuery(filter: CampaignDocumentsFilter, cursor: string | null = null): string {
  const params = new URLSearchParams();
  params.set('periodKey', String(filter.periodKey));
  params.set('filter', filter.filter);
  if (filter.projectId !== null) params.set('projectId', String(filter.projectId));
  const search = filter.search.trim();
  if (search.length > 0) params.set('search', search);
  if (cursor !== null) params.set('cursor', cursor);

  return params.toString();
}

/**
 * One campaign page.
 *
 * ⛔ The URL is a literal next to `apiFetch` (guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі`).
 */
export function campaignDocuments(filter: CampaignDocumentsFilter, cursor: string | null = null): Promise<CampaignDocuments> {
  return apiFetch<CampaignDocuments>(`/api/v1/campaign/documents?${campaignDocumentsQuery(filter, cursor)}`);
}

/**
 * Campaign pages ("Load more" — the next cursor).
 *
 * ⚠ Without a period the request does not go (`D-93`: the document state outside a period is undefined).
 * ⚠ `keepPreviousData`: a chip change does not reset the screen to a skeleton — the verdict header stays in place.
 */
export function useCampaignDocuments(
  filter: CampaignDocumentsFilter | null,
): UseInfiniteQueryResult<InfiniteData<CampaignDocuments, string | null>> {
  return useInfiniteQuery({
    queryKey: ['campaign', 'documents', filter],
    queryFn: ({ pageParam }) => campaignDocuments(filter ?? EmptyFilter, pageParam),
    initialPageParam: null as string | null,
    getNextPageParam: (last, _pages, lastParam) => nextCursorOf(last, lastParam),
    enabled: filter !== null,
    placeholderData: keepPreviousData,
    refetchOnWindowFocus: false,
  });
}

const EmptyFilter: CampaignDocumentsFilter = { periodKey: 0, filter: 'Attention', projectId: null, search: '' };

/**
 * Pages → one response: the header (totals, projects) — from the FIRST page, rows — of all, the cursor — of the last.
 *
 * ⚠ A row that has already arrived is not duplicated (the key is the document), even if its class changed between pages.
 */
export function mergeCampaignPages(pages: readonly CampaignDocuments[] | undefined): CampaignDocuments | undefined {
  const first = pages?.[0];
  const last = pages?.at(-1);
  if (pages === undefined || first === undefined || last === undefined) return undefined;

  const seen = new Set<number>();
  const items = pages
    .flatMap((page) => page.items)
    .filter((item) => {
      if (seen.has(item.documentId)) return false;
      seen.add(item.documentId);
      return true;
    });

  return { ...first, items, nextCursor: last.nextCursor };
}
