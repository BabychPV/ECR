import { useCallback } from 'react';
import { useQuery } from '@tanstack/react-query';
import type { PagedProjects } from '@/api/types';
import { periodNameOf } from '@/features/documents/documentPeriod';
import { projectsQuery } from './allProjects';

/** The project a period belongs to, as the row of a list names it: by number or by code. */
export type ProjectRef = { readonly projectId: number } | { readonly projectCode: string };

/** Name of a period in a project: 202602 is "Q2 2026" in a project of quarters, else "February 2026". */
export type ProjectPeriodName = (periodKey: number, project: ProjectRef | null) => string;

function kindOf(projects: PagedProjects | undefined, ref: ProjectRef): string | undefined {
  return projects?.items?.find((project) => ('projectId' in ref ? project.id === ref.projectId : project.code === ref.projectCode))?.periodKind;
}

/**
 * Names of periods for a list with rows of many projects. The kind of the periods comes from the list of projects the app reads once and shares; until
 * it is there, and for a project that is not in it, a period is named as a month.
 *
 * @param enabled `false` - nothing to name yet, the projects are not asked for.
 */
export function useProjectPeriodName(enabled = true): ProjectPeriodName {
  const { data } = useQuery({ ...projectsQuery, enabled, staleTime: 60_000 });

  return useCallback((periodKey, project) => periodNameOf(periodKey, project === null ? undefined : kindOf(data, project)), [data]);
}
