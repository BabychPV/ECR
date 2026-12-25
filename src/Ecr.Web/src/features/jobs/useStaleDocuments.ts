import { useQueries, useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { DocumentSummary, PeriodCalendarDto } from '@/api/types';
import { listDocuments } from '@/features/documents/documentListApi';
import { openPeriodKeys } from '@/features/documents/newDocumentPeriod';
import { projectsQuery } from '@/features/projects/allProjects';
import type { ListPart } from '@/shared/ui/listPart';

/** How many projects to poll for calendars: beyond that, dozens of requests for the "My tasks" block are not justified. */
const MaxProjects = 20;

/** How many of the LATEST open periods to check: a closed period can no longer be recalculated. */
const MaxPeriods = 3;

function partOf(shown: number, total: number): ListPart | null {
  return total > shown ? { shown, total } : null;
}

export interface StaleDocument {
  readonly document: DocumentSummary;
  readonly periodKey: number;
}

export interface StaleDocumentsState {
  readonly items: readonly StaleDocument[];
  /** Projects that were looked at, of all; `null` - every one. */
  readonly projectsPart: ListPart | null;
  /** Open months that were looked at, of all open months of those projects; `null` - every one. */
  readonly periodsPart: ListPart | null;
  /** The documents of a month did not fit into one page; `null` - all are here. */
  readonly documentsPart: ListPart | null;
  readonly isPending: boolean;
  readonly error: unknown;
  readonly refetch: () => void;
}

/**
 * The user's documents where methodology results became stale after THEIR edits (`resultsStale=true&staleBy=me`).
 *
 * ⛔ The server requires a period (`resultsStaleNeedsPeriod`: staleness belongs to a period), and there is no "current period
 * of the user" - so up to `MaxPeriods` of the latest OPEN periods are taken from the project calendars
 * (the keys are shared across all projects, as in `DocumentsPage`). Edits in a closed period are not recalculated.
 *
 * ⚠ `enabled` comes from outside (the drawer is open): in the closed state there is no request at all, and on opening — fresh data
 * (`staleTime: 0`), because the state changes through a recalculation in another tab.
 */
export function useStaleDocuments(enabled: boolean): StaleDocumentsState {
  const projects = useQuery({ ...projectsQuery, enabled });
  const allProjects = projects.data?.items ?? [];
  const projectList = allProjects.slice(0, MaxProjects);

  const calendars = useQueries({
    queries: projectList.map((project) => ({
      queryKey: ['periods', project.id],
      queryFn: () => apiFetch<PeriodCalendarDto>(`/api/v1/projects/${String(project.id)}/periods`),
      enabled,
    })),
  });
  const calendarsReady =
    projects.data !== undefined && calendars.every((calendar) => calendar.data !== undefined);

  const openKeys = calendarsReady
    ? [...new Set(calendars.flatMap((calendar) => openPeriodKeys(calendar.data?.periods)))].sort((a, b) => b - a)
    : [];
  const periodKeys = openKeys.slice(0, MaxPeriods);

  const lists = useQueries({
    queries: periodKeys.map((periodKey) => ({
      queryKey: ['documents-stale-mine', periodKey],
      queryFn: () => listDocuments({ periodKey, resultsStale: true, staleBy: 'me' }),
      enabled,
      staleTime: 0,
    })),
  });

  const error =
    projects.error ?? calendars.find((c) => c.error !== null)?.error ?? lists.find((l) => l.error !== null)?.error ?? null;
  const isPending = enabled && error === null && (!calendarsReady || lists.some((l) => l.data === undefined));

  const items: StaleDocument[] = lists.flatMap((list, index) =>
    (list.data?.items ?? []).map((document) => ({ document, periodKey: periodKeys[index] ?? 0 })),
  );

  return {
    items,
    projectsPart: calendarsReady ? partOf(projectList.length, allProjects.length) : null,
    periodsPart: partOf(periodKeys.length, openKeys.length),
    documentsPart: lists.some((list) => (list.data?.nextCursor ?? null) !== null) ? { shown: items.length, total: null } : null,
    isPending,
    error,
    refetch: () => {
      void projects.refetch();
      calendars.forEach((calendar) => void calendar.refetch());
      lists.forEach((list) => void list.refetch());
    },
  };
}
