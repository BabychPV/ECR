import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/*
 * Document list summary (`BE-09`) — a separate module from `./api` (budget `D-132`): it is used by the shell menu badge
 * (`useStaleResultsNavCount`), i.e. the entry chunk of EVERY route, and the rest of the documents API is not needed by it.
 */

/** Counters above the document list (`BE-09`); type — from the generated schema. */
type DocumentListSummary = components['schemas']['DocumentListSummaryResponse'];

/**
 * Summary of the list for a period (and, if needed, a project).
 *
 * ⚠ The address goes through `URLSearchParams` in a template with a single literal `/api/v1/documents/summary?…`, as in
 * `listDocuments`: the consumer guard takes the whole content between quotes.
 */
function documentListSummary(
  periodKey: number | null,
  projectId: number | null,
  year: number | null,
): Promise<DocumentListSummary> {
  // ✎ Period clarity: the month takes precedence; without it — summary by year (`year`, the same rule as the state filter).
  const query = new URLSearchParams(
    periodKey !== null ? { periodKey: String(periodKey) } : { year: String(year ?? 0) },
  );
  if (projectId !== null) query.set('projectId', String(projectId));

  return apiFetch<DocumentListSummary>(`/api/v1/documents/summary?${query.toString()}`);
}

/**
 * Document list summary.
 *
 * ⚠ Without a period and without a year the request does NOT go: the document state outside a period is undefined
 * (`D-93`), and the server would answer `422`. ✎ Period clarity: with a year — summary by year.
 *
 * ⚠ The key starts with `'documents'` on purpose: everything that invalidates the list
 * (document creation) with the same prefix also refreshes the strip above it.
 *
 * ⛔ Y7-02: `projectId` — the same filter as in the list (`?projectId=`). The server can summarize by project
 * (`GET /documents/summary?projectId=`), but the client did not pass it: with a chosen project the strip above the table
 * counted ALL visible documents, i.e. the numbers diverged from the rows below it. Without a project the key stays
 * `['documents','summary',periodKey]` — invalidations (`refreshStaleness`) rely on it.
 */
export function useDocumentListSummary(
  periodKey: number | null,
  policy?: DocumentListSummaryPolicy,
  projectId: number | null = null,
  year: number | null = null,
): UseQueryResult<DocumentListSummary> {
  // ✎ Period clarity: without a month but with a year — summary by year (a separate key, the same `'documents'` prefix).
  const yearScope = periodKey === null && year !== null;
  const monthKey = projectId === null ? ['documents', 'summary', periodKey] : ['documents', 'summary', periodKey, projectId];

  return useQuery({
    queryKey: yearScope ? ['documents', 'summary', 'year', year, projectId] : monthKey,
    queryFn: () => documentListSummary(periodKey, projectId, year),
    enabled: periodKey !== null || year !== null,
    ...policy,
  });
}

/**
 * The summary observer's own freshness policy (AN-108 / P2-01).
 *
 * ⚠ The menu badge is a hint, not a state that must be kept accurate to the second: the summary is the most expensive list
 * query (an aggregate over all documents + staleness counters from the edit log).
 */
export interface DocumentListSummaryPolicy {
  readonly staleTime?: number;
  readonly refetchOnWindowFocus?: boolean;
}

