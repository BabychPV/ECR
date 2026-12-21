import { useEffect, useRef } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { JobSummary } from '@/api/types';
import { markSlicesStale } from '@/features/grid/sliceCache';
import { UnchangedPollSteps, unchangedBackoffMs } from '@/shared/polling/pollBackoff';
import { isProjectRecalculation, isRecalcActive, progressOf, type RecalcProgress } from './recalcProgress';

/** Polling while a recalculation is running. */
export const RecalcPollMs = 3_000;

/** How many latest project recalculations the banner reads without a selected project (the "All projects" document list). */
export const AnyProjectLimit = 5;

/**
 * URL of the latest OWN recalculations of a project (or of any project).
 *
 * ⚠ `mine=true` — the coordinator's decision 08.11: the banner is seen by the initiator (scenario a1–a6 checks exactly them), and this does not
 * require `System.ViewHealth`. `kind=projectRecalculation` — only schedule parents, without 92 document children.
 */
export function projectRecalcUrl(projectId: number | null): string {
  return projectId === null
    ? `/api/v1/jobs?mine=true&kind=projectRecalculation&limit=${String(AnyProjectLimit)}`
    : `/api/v1/jobs?mine=true&kind=projectRecalculation&projectId=${String(projectId)}&limit=1`;
}

/**
 * List rows; anything but an array (an old server, a stub response, a proxy page) — empty.
 * ⚠ The banner must not take down the page it is mounted on (document, list, Periods).
 */
export function rowsOf(data: unknown): JobSummary[] {
  return Array.isArray(data) ? (data as JobSummary[]) : [];
}

/** Query key; the `['jobs']` prefix — job list invalidations (retry, cancel) affect it too. */
export function projectRecalcKey(projectId: number | null): readonly unknown[] {
  return ['jobs', 'project-recalc', projectId];
}

/**
 * ✎ a1 (acceptance 08.11, P3): how many documents are queued — known to the client BEFORE fan-out.
 *
 * ⚠ A year recalculation (`periodKey: null`) fans out ALL documents of the project (`RecalculationJob.ProjectDocumentIdsAsync`),
 * i.e. exactly `ProjectSummary.documentCount` (`ProjectStore`: `COUNT(*) FROM doc.Document WHERE ProjectId`). While
 * the parent is still queued, there are no fan-out counters (`fanOut`), and the banner said "Queued recalculation of X…" without N. Now
 * it takes the N remembered at queuing; as soon as the server gives `fanOut.total`, that takes effect.
 */
const expectedTotals = new Map<string, number>();

/**
 * ✎ debt-1109 x5: a reload BEFORE fan-out lost N (the map lived only in memory) — the banner again said "Queued
 * recalculation of X…". Now N is also in the tab's `sessionStorage`; every access in try/catch, without storage — as before.
 */
const StoragePrefix = 'ecr.recalcTotal.';

/** Remember the expected N for a project recalculation job (the `POST /projects/{id}/recalculate` response). */
export function rememberRecalcTotal(jobId: string, total: number): void {
  expectedTotals.set(jobId, total);
  try {
    globalThis.sessionStorage?.setItem(`${StoragePrefix}${jobId}`, String(total));
  } catch {
    // Storage is unavailable — N lives until reload.
  }
}

function storedTotal(jobId: string): number | undefined {
  try {
    const raw = globalThis.sessionStorage?.getItem(`${StoragePrefix}${jobId}`);
    const value = raw === null || raw === undefined ? Number.NaN : Number(raw);
    return Number.isInteger(value) && value >= 0 ? value : undefined;
  } catch {
    return undefined;
  }
}

/** State with N: the server's `fanOut.total`, and before fan-out — the one remembered at queuing (and after a reload). */
export function withExpectedTotal(progress: RecalcProgress): RecalcProgress {
  if (progress.total !== null) return progress;
  const expected = expectedTotals.get(progress.jobId) ?? storedTotal(progress.jobId);
  return expected === undefined ? progress : { ...progress, total: expected };
}

/** State with N from the project list (`documentCount`), when neither the server nor the tab knows N. */
export function withProjectTotal(
  progress: RecalcProgress,
  projects: readonly { readonly id: number; readonly documentCount?: number | null | undefined }[] | undefined,
): RecalcProgress {
  if (progress.total !== null || progress.projectId === null) return progress;
  const count = projects?.find((project) => project.id === progress.projectId)?.documentCount;

  return count === undefined || count === null ? progress : { ...progress, total: count };
}

/**
 * Project recalculations from the SERVER — so that the page returned to (document list, Periods, document) sees
 * the progress, not only "My tasks" (human 08.11: "if I leave the page with documents and come back I do not see
 * the progress").
 *
 * ⚠ Self-sufficient: no page state, only `projectId` (`null` — any own). So the banner can
 * be moved to the Periods tab of a future project page without changes.
 *
 * ⛔ The grids cache and the document list are reset on the "running → finished" TRANSITION seen by this hook, not on
 * queuing: until the children finish the numbers are still old.
 */
export function useProjectRecalcProgress(projectId: number | null, enabled = true): {
  readonly items: readonly RecalcProgress[];
  readonly isPending: boolean;
} {
  const queryClient = useQueryClient();

  const query = useQuery({
    queryKey: projectRecalcKey(projectId),
    queryFn: () => apiFetch<JobSummary[]>(projectRecalcUrl(projectId)),
    enabled,
    refetchInterval: (q) => {
      const active = rowsOf(q.state.data).filter(isProjectRecalculation).map(progressOf).filter(isRecalcActive);
      if (active.length === 0) return false;

      // PERF-08: RecalcPollMs (3 s) while the counters move; unchanged counters back off to ~15 s (+-20 %).
      return unchangedBackoffMs(q, q.state.dataUpdatedAt, JSON.stringify(active), [RecalcPollMs, ...UnchangedPollSteps.slice(1)]);
    },
    // ⚠ Without the right to the list (another session, anonymous) there is simply no banner — not red.
    retry: false,
  });

  const known = rowsOf(query.data).filter(isProjectRecalculation).map(progressOf).map(withExpectedTotal);

  // ✎ debt-1109 x5: a reload even BEFORE the response to queuing (the tab storage is empty) — we take N from the project
  // list (`documentCount`, the same N the year fans out), as soon as it arrives. A request — only when N is really missing;
  // `fetchAllProjects` — a lazy `import()`: a static import would add ~1 KB gzip to the document page (D-132).
  const needsTotal = known.some((item) => item.total === null && item.projectId !== null && isRecalcActive(item));
  const projects = useQuery({
    queryKey: queryKeys.projects.all(),
    queryFn: async () => (await import('@/features/projects/allProjects')).fetchAllProjects(),
    enabled: enabled && needsTotal,
  });
  const items = needsTotal ? known.map((item) => withProjectTotal(item, projects.data?.items)) : known;

  // "Running → finished" transition for each job.
  const seenActive = useRef(new Set<string>());
  const stamp = items.map((item) => `${item.jobId}:${item.phase}`).join(',');

  useEffect(() => {
    let finished = false;

    for (const item of items) {
      if (isRecalcActive(item)) {
        seenActive.current.add(item.jobId);
      } else if (seenActive.current.delete(item.jobId)) {
        finished = true;
      }
    }

    if (finished) {
      void markSlicesStale(queryClient);
      void queryClient.invalidateQueries({ queryKey: ['document'] });
      void queryClient.invalidateQueries({ queryKey: ['documents'] });
    }
    // ⚠ Only `stamp`: it fully describes `items` (the array is new on every render).
  }, [stamp]);

  return { items, isPending: enabled && query.isPending };
}
