import { useInfiniteQuery, type InfiniteData, type UseInfiniteQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { CellChangePage } from '@/api/types';
import { nextCursorOf } from '@/features/common/infiniteList/mergePages';
import {
  cellChangesQuery,
  securityEventsQuery,
  structureChangesQuery,
  workflowEventsQuery,
  type SecurityEventPage,
  type StructureChangePage,
  type WorkflowEventPage,
} from './api';

/*
 * ✎ W-3 (PO decision 11.11): audit journals — infinite scroll. A separate module, not `api.ts`: `api.ts` is statically
 * in the `DocumentPage` graph (`DocumentInspector` → `useCellChanges`), and `useInfiniteQuery` would weigh on the D-132 budget
 * of a page that does not need the journal (the same approach as the extracted `shared/download/fileName.ts`).
 * ⛔ The address is a literal next to `apiFetch` (guard `EndpointCoverageTests`, `api.ts:8-13`).
 * ⚠ Keys — `[…, 'pages', request]`: `DocumentInspector` reads `['audit-cells', request]` with a plain `useQuery`, and a shared
 * key would produce a cache entry of two shapes.
 * ⚠ `refetchOnWindowFocus: false`: the journal is history; returning to the tab would re-read ALL loaded pages in a row.
 * ⛔ `retry: false` (audit-filters-live AC-6): a journal request that failed by timeout (`503 ECR-SYS-0503`) is NOT retried by itself —
 *   on live every retry held a SQL session ~30 s, and the screen showed a skeleton for ~100 s. The failure is visible at once, with a «Retry» button.
 */

type CellChangeFilter = Omit<Parameters<typeof cellChangesQuery>[0], 'cursor'>;

/** Cell change journal in pages (W-3b). */
export function useCellChangePages(
  filter: CellChangeFilter,
  enabled = true,
): UseInfiniteQueryResult<InfiniteData<CellChangePage, string | null>> {
  const query = cellChangesQuery(filter);

  return useInfiniteQuery({
    enabled,
    queryKey: ['audit-cells', 'pages', query],
    queryFn: ({ pageParam }) => {
      const params = cellChangesQuery({ ...filter, cursor: pageParam });
      return apiFetch<CellChangePage>(`/api/v1/audit/cells?${params}`);
    },
    initialPageParam: null as string | null,
    getNextPageParam: (last, _pages, lastParam) => nextCursorOf(last, lastParam),
    refetchOnWindowFocus: false,
    retry: false,
  });
}

type SecurityEventFilter = Omit<Parameters<typeof securityEventsQuery>[0], 'cursor'>;

/** Security events journal in pages (W-3d). */
export function useSecurityEventPages(
  filter: SecurityEventFilter,
): UseInfiniteQueryResult<InfiniteData<SecurityEventPage, string | null>> {
  const query = securityEventsQuery(filter);

  return useInfiniteQuery({
    queryKey: ['audit-security', 'pages', query],
    queryFn: ({ pageParam }) => {
      const params = securityEventsQuery({ ...filter, cursor: pageParam });
      return apiFetch<SecurityEventPage>(`/api/v1/audit/security?${params}`);
    },
    initialPageParam: null as string | null,
    getNextPageParam: (last, _pages, lastParam) => nextCursorOf(last, lastParam),
    refetchOnWindowFocus: false,
    retry: false,
  });
}

type StructureChangeFilter = Omit<Parameters<typeof structureChangesQuery>[0], 'cursor'>;

/** Structure changes journal in pages (W-3e). */
export function useStructureChangePages(
  filter: StructureChangeFilter,
): UseInfiniteQueryResult<InfiniteData<StructureChangePage, string | null>> {
  const query = structureChangesQuery(filter);

  return useInfiniteQuery({
    queryKey: ['audit-structure', 'pages', query],
    queryFn: ({ pageParam }) => {
      const params = structureChangesQuery({ ...filter, cursor: pageParam });
      return apiFetch<StructureChangePage>(`/api/v1/audit/structure?${params}`);
    },
    initialPageParam: null as string | null,
    getNextPageParam: (last, _pages, lastParam) => nextCursorOf(last, lastParam),
    refetchOnWindowFocus: false,
    retry: false,
  });
}

type WorkflowEventFilter = Omit<Parameters<typeof workflowEventsQuery>[0], 'cursor'>;

/** Approval events journal in pages (W-3f). */
export function useWorkflowEventPages(
  filter: WorkflowEventFilter,
): UseInfiniteQueryResult<InfiniteData<WorkflowEventPage, string | null>> {
  const query = workflowEventsQuery(filter);

  return useInfiniteQuery({
    queryKey: ['audit-workflow', 'pages', query],
    queryFn: ({ pageParam }) => {
      const params = workflowEventsQuery({ ...filter, cursor: pageParam });
      return apiFetch<WorkflowEventPage>(`/api/v1/audit/workflow?${params}`);
    },
    initialPageParam: null as string | null,
    getNextPageParam: (last, _pages, lastParam) => nextCursorOf(last, lastParam),
    refetchOnWindowFocus: false,
    retry: false,
  });
}
